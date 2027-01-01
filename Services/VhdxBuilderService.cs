using System.IO.Compression;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace LumeStationOSBuilder.Services;

public sealed class WimEditionDto
{
    public int Index { get; set; }
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string SizeText { get; set; } = "";
    public bool VhdxCompatible { get; set; }
}

public sealed class IsoInspectResultDto
{
    public bool Ok { get; set; }
    public string IsoPath { get; set; } = "";
    public string ImageFileType { get; set; } = ""; // WIM | ESD
    public List<WimEditionDto> Editions { get; set; } = new();
    public string Message { get; set; } = "";
}

public sealed class BuildProgressDto
{
    public bool Running { get; set; }
    public bool Done { get; set; }
    public bool Ok { get; set; }
    public int Percent { get; set; }
    public string Stage { get; set; } = "";
    public string Detail { get; set; } = "";
    public string OutputPath { get; set; } = "";
}

public sealed class VhdxBuilderService
{
    private readonly BcdManagerService _bcd;
    private static readonly HttpClient Http = CreateHttp();

    public event Action<BuildProgressDto>? OnProgress;
    public event Action<string>? OnLog;

    public VhdxBuilderService(BcdManagerService bcd)
    {
        _bcd = bcd;
    }

    private static HttpClient CreateHttp()
    {
        var h = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd("LumeStationOSBuilder/1.0 (https://github.com/Pegazuswarri0R/LumeStation)");
        h.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return h;
    }

    private void Log(string msg) => OnLog?.Invoke($"[{DateTime.Now:HH:mm:ss}] {msg}");

    private void Report(int pct, string stage, string detail = "", bool running = true, bool done = false, bool ok = false, string outPath = "")
    {
        OnProgress?.Invoke(new BuildProgressDto
        {
            Running = running,
            Done = done,
            Ok = ok,
            Percent = Math.Clamp(pct, 0, 100),
            Stage = stage,
            Detail = detail,
            OutputPath = outPath
        });
    }

    public async Task<IsoInspectResultDto> InspectIsoAsync(string isoPath, CancellationToken ct = default)
    {
        var res = new IsoInspectResultDto { IsoPath = isoPath };
        if (string.IsNullOrWhiteSpace(isoPath) || !File.Exists(isoPath))
        {
            res.Message = "Arquivo ISO não encontrado.";
            return res;
        }

        string mountedDrive = "";
        try
        {
            mountedDrive = await MountIsoAsync(isoPath, ct);
            if (string.IsNullOrWhiteSpace(mountedDrive))
            {
                res.Message = "Não foi possível montar a imagem ISO do Windows.";
                return res;
            }

            var wimPath = Path.Combine($"{mountedDrive}:\\", "sources", "install.wim");
            var esdPath = Path.Combine($"{mountedDrive}:\\", "sources", "install.esd");
            string imgFile = File.Exists(wimPath) ? wimPath : (File.Exists(esdPath) ? esdPath : "");
            if (string.IsNullOrWhiteSpace(imgFile))
            {
                res.Message = "ISO inválida: não contém sources\\install.wim nem sources\\install.esd.";
                return res;
            }

            res.ImageFileType = Path.GetExtension(imgFile).TrimStart('.').ToUpperInvariant();
            // Always pass /English so DISM outputs pure ASCII ("Index :", "Name :", "Description :", "Size :")
            // instead of OEM CP850 accented Portuguese ("Índice") that can break UTF-8 stdout decoding!
            var dism = await SystemProbeService.RunProcessAsync("dism.exe", $"/English /Get-WimInfo /WimFile:\"{imgFile}\"", null, ct);
            if (dism.ExitCode != 0)
            {
                res.Message = $"Erro ao ler edições da ISO via DISM: {dism.StdOut}";
                return res;
            }

            WimEditionDto? cur = null;
            foreach (var raw in dism.StdOut.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var line = raw.Trim();
                var mIdx = Regex.Match(line, @"^(?:Index|.{0,2}ndice)\s*:\s*(\d+)", RegexOptions.IgnoreCase);
                if (mIdx.Success)
                {
                    if (cur != null) res.Editions.Add(cur);
                    cur = new WimEditionDto { Index = int.Parse(mIdx.Groups[1].Value) };
                    continue;
                }
                if (cur == null) continue;

                var mName = Regex.Match(line, @"^(?:Name|Nome)\s*:\s*(.+)$", RegexOptions.IgnoreCase);
                if (mName.Success) cur.Name = mName.Groups[1].Value.Trim();

                var mDesc = Regex.Match(line, @"^(?:Description|Descri\S+)\s*:\s*(.+)$", RegexOptions.IgnoreCase);
                if (mDesc.Success) cur.Description = mDesc.Groups[1].Value.Trim();

                var mSize = Regex.Match(line, @"^(?:Size|Tamanho)\s*:\s*(.+)$", RegexOptions.IgnoreCase);
                if (mSize.Success) cur.SizeText = mSize.Groups[1].Value.Trim();
            }
            if (cur != null) res.Editions.Add(cur);

            foreach (var ed in res.Editions)
            {
                ed.VhdxCompatible =
                    ed.Name.Contains("Pro", StringComparison.OrdinalIgnoreCase) ||
                    ed.Name.Contains("Enterprise", StringComparison.OrdinalIgnoreCase) ||
                    ed.Name.Contains("Education", StringComparison.OrdinalIgnoreCase);
            }

            res.Ok = res.Editions.Count > 0;
            res.Message = res.Ok
                ? $"{res.Editions.Count} edição(ões) encontradas ({res.ImageFileType})."
                : "Nenhuma edição do Windows encontrada na ISO.";
            return res;
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(mountedDrive))
                await DismountIsoAsync(isoPath);
        }
    }

    public async Task<(bool Ok, string Message, string VhdxPath)> BuildDualBootVhdxAsync(LumeOsBuildOptions opt, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(opt.IsoPath) || !File.Exists(opt.IsoPath))
            return (false, "Selecione uma ISO oficial do Windows 10 ou 11 válida.", "");

        var drv = (opt.TargetDrive ?? "D").Trim().Substring(0, 1).ToUpperInvariant();
        var vhdxDir = Path.Combine($"{drv}:\\", "LumeStationOS");
        var vhdxPath = Path.Combine(vhdxDir, "LumeStationOS.vhdx");
        int sizeGb = Math.Clamp(opt.VhdxSizeGb, 32, 250);

        // Verify disk free space
        try
        {
            var di = new DriveInfo(drv);
            if (!di.DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase))
                return (false, $"A unidade {drv}: precisa estar formatada em NTFS para hospedar o VHDX.", "");
            double freeGb = di.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0);
            if (freeGb < 22)
                return (false, $"Espaço livre insuficiente em {drv}: ({freeGb:F1} GB livres; mínimo recomendado 22 GB).", "");
        }
        catch (Exception ex)
        {
            return (false, $"Unidade {drv}: indisponível ({ex.Message}).", "");
        }

        string isoDrive = "";
        string vhdxDrive = "";
        string? tempLumeDir = null;
        string? tempDriversDir = null;

        try
        {
            Report(3, "Preparando segurança (Backup do BCD)", "Salvando backup automático do menu de boot atual...");
            Log("Criando backup de segurança do BCD atual...");
            var bkp = await _bcd.CreateBackupAsync("pre-lumeos");
            Log(bkp.Ok ? $"✅ {bkp.Message}" : $"⚠️ Aviso no backup do BCD: {bkp.Message}");

            var bcdBefore = await _bcd.GetStatusAsync();
            var idsBefore = new HashSet<string>(bcdBefore.Entries.Select(e => e.Identifier), StringComparer.OrdinalIgnoreCase);

            // Step 1: Prepare LumeStation payload (local folder or download latest from GitHub!)
            Report(8, "Preparando LumeStation", "Obtendo executável e interface do LumeStation...");
            string lumeDir = await ResolveLumeStationPayloadAsync(opt, ct);
            if (string.IsNullOrWhiteSpace(lumeDir) || !File.Exists(Path.Combine(lumeDir, "LumeStation.exe")))
                return (false, "Não foi possível localizar nem baixar o LumeStation.exe.", "");
            if (lumeDir.StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase))
                tempLumeDir = lumeDir;
            Log($"✅ LumeStation pronto em: {lumeDir}");

            // Step 2: Mount ISO
            Report(14, "Montando ISO do Windows", Path.GetFileName(opt.IsoPath));
            Log($"Montando ISO: {opt.IsoPath}");
            isoDrive = await MountIsoAsync(opt.IsoPath, ct);
            if (string.IsNullOrWhiteSpace(isoDrive))
                return (false, "Falha ao montar a ISO do Windows.", "");

            var wimPath = Path.Combine($"{isoDrive}:\\", "sources", "install.wim");
            var esdPath = Path.Combine($"{isoDrive}:\\", "sources", "install.esd");
            string imgFile = File.Exists(wimPath) ? wimPath : (File.Exists(esdPath) ? esdPath : "");
            if (string.IsNullOrWhiteSpace(imgFile))
                return (false, "Arquivo install.wim / install.esd não encontrado na ISO.", "");

            // Step 3: Create & format expandable VHDX via diskpart
            Report(20, "Criando disco virtual VHDX (Sem formatar seu SSD!)", $"{vhdxPath} ({sizeGb} GB dinâmico)");
            Directory.CreateDirectory(vhdxDir);
            if (File.Exists(vhdxPath))
            {
                await DetachVhdxAsync(vhdxPath);
                try { File.Delete(vhdxPath); }
                catch (Exception ex) { return (false, $"Já existe um LumeStationOS.vhdx em uso em {vhdxPath}: {ex.Message}", ""); }
            }

            vhdxDrive = FindFreeDriveLetter();
            if (string.IsNullOrWhiteSpace(vhdxDrive))
                return (false, "Nenhuma letra de unidade livre encontrada para montar o VHDX temporariamente.", "");

            Log($"Criando VHDX expansível ({sizeGb} GB) montado temporariamente em {vhdxDrive}:...");
            var dpScript = $@"create vdisk file=""{vhdxPath}"" maximum={sizeGb * 1024} type=expandable
select vdisk file=""{vhdxPath}""
attach vdisk
convert gpt
create partition primary
format quick fs=ntfs label=""LumeStationOS""
assign letter={vhdxDrive}
exit";
            var dpRes = await RunDiskpartScriptAsync(dpScript, ct);
            if (dpRes.ExitCode != 0 || !Directory.Exists($"{vhdxDrive}:\\"))
                return (false, $"Erro ao criar/formatar VHDX via DiskPart:\n{dpRes.StdOut}", "");
            Log($"✅ VHDX criado e montado em {vhdxDrive}:");

            // Step 4: DISM Apply-Image with live % parsing!
            Report(25, "Aplicando Windows no LumeStation OS", $"DISM /Apply-Image (Índice {opt.ImageIndex}) — pode levar 3 a 8 minutos...");
            Log($"Aplicando imagem Índice {opt.ImageIndex} de {imgFile} em {vhdxDrive}:\\ ...");
            var dismArgs = $"/English /Apply-Image /ImageFile:\"{imgFile}\" /Index:{Math.Max(1, opt.ImageIndex)} /ApplyDir:{vhdxDrive}:\\";
            var applyRes = await SystemProbeService.RunProcessAsync("dism.exe", dismArgs, line =>
            {
                var m = Regex.Match(line, @"(\d{1,3})[.,]\d%");
                if (m.Success && int.TryParse(m.Groups[1].Value, out var dpct))
                {
                    int mapped = 25 + (int)Math.Round(dpct * 0.43); // 25% -> 68%
                    Report(mapped, "Aplicando Windows no LumeStation OS", $"Progresso DISM: {dpct}%");
                }
                else if (!string.IsNullOrWhiteSpace(line) && !line.Contains("[="))
                {
                    Log(line.Trim());
                }
            }, ct);
            if (applyRes.ExitCode != 0)
                return (false, $"DISM falhou ao aplicar o Windows (código {applyRes.ExitCode}):\n{applyRes.StdOut}", "");
            Log("✅ Imagem do Windows aplicada com sucesso no VHDX!");

            // Step 5: Automatic Safe Physical-GPU-Only Driver Injection + Official Gaming Runtimes (VC++ / DirectX / Vulkan)
            // Reads ONLY verified physical GPU package(s) (NVIDIA/AMD/Intel on PCI\VEN_) directly from DriverStore —
            // ZERO network/NDIS/VPN/virtual drivers are ever touched!
            if (opt.InjectHostDrivers)
            {
                Report(69, "Localizando driver físico da GPU (NVIDIA / AMD / Intel)", "Apenas vídeo físico — zero drivers de rede/NDIS/VPN!");
                tempDriversDir = Path.Combine(Path.GetTempPath(), $"LumeOS_GPU_{Guid.NewGuid():N}");
                Directory.CreateDirectory(tempDriversDir);
                int keptGpu = StageHostPhysicalGpuDrivers(tempDriversDir, Log);

                if (keptGpu > 0)
                {
                    // Also stage into VHDX:\LumeDrivers so live pnputil /install binds the GPU immediately on first boot!
                    var vhdxDriversDst = Path.Combine($"{vhdxDrive}:\\", "LumeDrivers");
                    CopyDirectoryClean(tempDriversDir, vhdxDriversDst, skipData: false);

                    Report(76, "Injetando driver da GPU física no LumeStation OS", "Vulkan, DirectX 12 e DLSS/FSR já prontos no 1º boot!");
                    Log("Injetando driver da GPU offline no VHDX (DISM /Add-Driver)...");
                    var addRes = await SystemProbeService.RunProcessAsync("dism.exe",
                        $"/English /Image:{vhdxDrive}:\\ /Add-Driver /Driver:\"{tempDriversDir}\" /Recurse",
                        l => { if (l.Contains("Install", StringComparison.OrdinalIgnoreCase)) Log(l.Trim()); }, ct);
                    Log(addRes.ExitCode == 0 ? "✅ Driver da GPU física injetado com sucesso!" : "⚠️ Alguns pacotes opcionais foram ignorados.");
                }
                else
                {
                    Log("⚠️ Nenhum pacote OEM de GPU física (NVIDIA/AMD/Intel) encontrado no DriverStore.");
                }

                Report(81, "Baixando Runtimes Oficiais (Visual C++ x64/x86 & DirectX)", "Instaladores oficiais assinados pela Microsoft...");
                await StageOfficialGamingRedistToVhdxAsync($"{vhdxDrive}:\\", ct);

                Report(84, "Sincronizando Runtimes Gaming (VC++, DirectX & Vulkan)", "Copiando DLLs oficiais ausentes para System32 e SysWOW64...");
                int copiedDlls = SyncMissingGamingRuntimeDlls($"{vhdxDrive}:\\");
                Log($"✅ {copiedDlls} DLL(s) oficiais de Visual C++ / DirectX / Vulkan pré-instaladas no LumeStation OS!");
            }

            // Step 6: Copy LumeStation + Provisioning Payloads into VHDX
            Report(86, "Instalando LumeStation & Otimizações Gaming", "Copiando LumeStation + unattend.xml + scripts Gaming...");
            var targetLume = Path.Combine($"{vhdxDrive}:\\", "LumeStation");
            var targetOsDir = Path.Combine(targetLume, "OS");
            Directory.CreateDirectory(targetOsDir);
            CopyDirectoryClean(lumeDir, targetLume, skipData: true);

            // Panther unattend.xml
            var pantherDir = Path.Combine($"{vhdxDrive}:\\", "Windows", "Panther");
            Directory.CreateDirectory(pantherDir);
            await File.WriteAllTextAsync(Path.Combine(pantherDir, "unattend.xml"),
                PayloadGeneratorService.GenerateVhdxUnattendXml(opt), new UTF8Encoding(false), ct);

            // SetupComplete.cmd + Optimize-LumeOS.ps1 + LumeOS-FirstBoot.ps1
            var scriptsDir = Path.Combine($"{vhdxDrive}:\\", "Windows", "Setup", "Scripts");
            Directory.CreateDirectory(scriptsDir);
            await File.WriteAllTextAsync(Path.Combine(scriptsDir, "SetupComplete.cmd"),
                PayloadGeneratorService.GenerateSetupCompleteCmd(), Encoding.ASCII, ct);
            await File.WriteAllTextAsync(Path.Combine(targetOsDir, "Optimize-LumeOS.ps1"),
                PayloadGeneratorService.GenerateOptimizeLumeOsPs1(opt), new UTF8Encoding(false), ct);
            await File.WriteAllTextAsync(Path.Combine(targetOsDir, "LumeOS-FirstBoot.ps1"),
                PayloadGeneratorService.GenerateFirstBootPs1(opt), new UTF8Encoding(false), ct);

            Log("✅ LumeStation + payloads Gaming gravados dentro do LumeStation OS!");

            // Step 7: Register safe Dual-Boot entry via bcdboot /d /addlast!
            Report(93, "Registrando Dual Boot no Windows Boot Manager", "Preservando seu Windows atual e adicionando LumeStation OS...");
            var bcdFlags = opt.MakeLumeDefaultBoot ? "" : "/d /addlast";
            Log($"Executando: bcdboot.exe {vhdxDrive}:\\Windows {bcdFlags}");
            var bbRes = await SystemProbeService.RunProcessAsync("bcdboot.exe", $"{vhdxDrive}:\\Windows {bcdFlags}".Trim(), l => Log(l), ct);
            if (bbRes.ExitCode != 0)
                return (false, $"Erro ao registrar entrada no Dual Boot (bcdboot):\n{bbRes.StdOut}\n{bbRes.StdErr}", vhdxPath);

            // Identify the newly created BCD entry and give it our clean name!
            var bcdAfter = await _bcd.GetStatusAsync();
            var newEntry = bcdAfter.Entries.FirstOrDefault(e =>
                !idsBefore.Contains(e.Identifier) && (e.IsVhdx || e.Device.Contains("LumeStationOS", StringComparison.OrdinalIgnoreCase)))
                ?? bcdAfter.Entries.FirstOrDefault(e => !idsBefore.Contains(e.Identifier));

            var bootTitle = string.IsNullOrWhiteSpace(opt.BootEntryName) ? "LumeStation OS (Console Gaming)" : opt.BootEntryName.Trim();
            if (newEntry != null)
            {
                await SystemProbeService.RunProcessAsync("bcdedit.exe", $"/set {newEntry.Identifier} description \"{bootTitle}\"", null, ct);
                Log($"✅ Entrada de Dual Boot renomeada para: {bootTitle} ({newEntry.Identifier})");
            }
            await _bcd.SetTimeoutAsync(opt.BootTimeoutSeconds);

            // Step 8: Cleanly detach VHDX
            Report(98, "Finalizando e desmontando VHDX", "Liberando o arquivo LumeStationOS.vhdx...");
            await DetachVhdxAsync(vhdxPath);
            vhdxDrive = "";

            Report(100, "✅ LumeStation OS (Dual Boot) pronto!", $"Salvo em {vhdxPath} e adicionado no menu de boot!", running: false, done: true, ok: true, outPath: vhdxPath);
            Log("🎉 CONCLUÍDO! Reinicie o PC e escolha 'LumeStation OS (Console Gaming)' na tela de boot!");
            return (true, $"✅ LumeStation OS criado com sucesso em {vhdxPath} e adicionado no menu Dual Boot!", vhdxPath);
        }
        catch (OperationCanceledException)
        {
            Report(0, "Construção cancelada", "Operação cancelada pelo usuário.", running: false, done: true, ok: false);
            return (false, "Operação cancelada pelo usuário.", "");
        }
        catch (Exception ex)
        {
            Log($"❌ ERRO: {ex.Message}");
            Report(0, "Erro na construção", ex.Message, running: false, done: true, ok: false);
            return (false, $"Erro durante a criação do LumeStation OS: {ex.Message}", "");
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(vhdxDrive) || File.Exists(vhdxPath))
            {
                try { await DetachVhdxAsync(vhdxPath); } catch { }
            }
            if (!string.IsNullOrWhiteSpace(isoDrive))
            {
                try { await DismountIsoAsync(opt.IsoPath); } catch { }
            }
            if (!string.IsNullOrWhiteSpace(tempDriversDir) && Directory.Exists(tempDriversDir))
            {
                try { Directory.Delete(tempDriversDir, true); } catch { }
            }
            if (!string.IsNullOrWhiteSpace(tempLumeDir) && Directory.Exists(tempLumeDir))
            {
                try { Directory.Delete(tempLumeDir, true); } catch { }
            }
        }
    }

    private static int PruneUnsafeExportedDrivers(string driversRoot)
    {
        // Only allow real physical GPU / LAN / Wi-Fi / Audio / Bluetooth / Controller classes
        var allowedClasses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Display", "Net", "MEDIA", "Bluetooth", "XboxComposite", "XnaComposite"
        };
        string[] blockedKeywords =
        {
            "kaspersky", "kltun", "klflt", "klhk", "klim", "klwfp", "klpd", "klbackup", "klif", "klav",
            "avast", "avg", "bitdefender", "norton", "mcafee", "eset", "malwarebytes", "crowdstrike",
            "vpn", "wintun", "wireguard", "openvpn", "tap-windows", "zerotier", "tailscale", "hamachi",
            "radmin", "cloudflare", "warp", "nordvpn", "protonvpn", "mullvad", "npcap", "winpcap",
            "parsec", "sudomaker", "virtualdisplay", "iddsample", "vdd", "spacedesk", "virtual",
            "vb-audio", "voicemeeter", "obs", "printer", "spool", "fax", "vmware", "vbox", "hyperv",
            "root\\kltun", "root\\"
        };

        int removed = 0;
        try
        {
            foreach (var sub in Directory.GetDirectories(driversRoot))
            {
                var dirName = Path.GetFileName(sub).ToLowerInvariant();
                bool unsafeDriver = blockedKeywords.Any(k => dirName.Contains(k, StringComparison.OrdinalIgnoreCase));

                if (!unsafeDriver)
                {
                    var inf = Directory.GetFiles(sub, "*.inf").FirstOrDefault();
                    if (inf == null)
                    {
                        unsafeDriver = true;
                    }
                    else
                    {
                        var fullText = File.ReadAllText(inf);
                        if (blockedKeywords.Any(k => fullText.Contains(k, StringComparison.OrdinalIgnoreCase)))
                        {
                            unsafeDriver = true;
                        }
                        else
                        {
                            var mClass = Regex.Match(fullText, @"^\s*Class\s*=\s*([^\r\n;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase);
                            var cls = mClass.Success ? mClass.Groups[1].Value.Trim().Trim('"') : "";
                            if (!allowedClasses.Contains(cls))
                            {
                                unsafeDriver = true;
                            }
                            else if (cls.Equals("Net", StringComparison.OrdinalIgnoreCase) ||
                                     cls.Equals("Display", StringComparison.OrdinalIgnoreCase))
                            {
                                // Require real physical hardware bus (PCI\VEN_ or USB\VID_) — NEVER virtual ROOT\ adapters!
                                bool hasPhysicalBus = fullText.Contains("PCI\\VEN_", StringComparison.OrdinalIgnoreCase) ||
                                                      fullText.Contains("USB\\VID_", StringComparison.OrdinalIgnoreCase);
                                if (!hasPhysicalBus)
                                    unsafeDriver = true;
                            }
                        }
                    }
                }

                if (unsafeDriver)
                {
                    try { Directory.Delete(sub, true); removed++; } catch { }
                }
            }
        }
        catch { }
        return removed;
    }

    /// <summary>
    /// Reliably mounts an existing VHDX (GPT or MBR) and returns the drive letter of its actual NTFS data partition
    /// (avoiding GPT Partition 1 which is the 16 MB MSR partition with no volume!).
    /// </summary>
    private static async Task<string> MountVhdxDataVolumeAsync(string vhdxPath, bool readOnly, CancellationToken ct)
    {
        var esc = vhdxPath.Replace("'", "''");
        var access = readOnly ? "ReadOnly" : "ReadWrite";
        var freeLetter = FindFreeDriveLetter();
        var ps = $@"
$ErrorActionPreference = 'Stop'
$img = Get-DiskImage -ImagePath '{esc}' -ErrorAction SilentlyContinue
if (-not $img -or -not $img.Attached) {{
    $img = Mount-DiskImage -ImagePath '{esc}' -Access {access} -PassThru
    Start-Sleep -Milliseconds 900
}}
$disk = $img | Get-Disk
$part = $disk | Get-Partition | Where-Object {{ $_.Type -eq 'Basic' -or ($_.Size -gt 1GB -and $_.GptType -ne '{{e3c9e316-0b5c-4db8-817d-f92df00215ae}}') }} | Sort-Object Size -Descending | Select-Object -First 1
if (-not $part) {{ throw 'Nenhuma particao NTFS encontrada dentro do VHDX.' }}
$letter = $part.DriveLetter
if (-not $letter -or $letter -eq [char]0) {{
    Set-Partition -DiskNumber $disk.Number -PartitionNumber $part.PartitionNumber -NewDriveLetter '{freeLetter}'
    Start-Sleep -Milliseconds 400
    $letter = '{freeLetter}'
}}
Write-Output $letter
";
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(ps));
        var res = await SystemProbeService.RunProcessAsync("powershell.exe", $"-NoProfile -EncodedCommand {encoded}", null, ct);
        var letter = res.StdOut.Trim().Split(new[] { '\r', '\n', ' ' }, StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "";
        return letter.Length == 1 && char.IsLetter(letter[0]) ? letter.ToUpperInvariant() : "";
    }

    public async Task<(bool Ok, string LogText)> InspectVhdxSetupLogsAsync(string vhdxPath)
    {
        if (string.IsNullOrWhiteSpace(vhdxPath) || !File.Exists(vhdxPath))
            return (false, "Arquivo LumeStationOS.vhdx não encontrado.");

        var sb = new StringBuilder();
        try
        {
            await DetachVhdxAsync(vhdxPath);
            var letter = await MountVhdxDataVolumeAsync(vhdxPath, readOnly: true, CancellationToken.None);
            if (string.IsNullOrWhiteSpace(letter) || !Directory.Exists($"{letter}:\\"))
                return (false, "Não foi possível montar a partição NTFS do VHDX para leitura.");

            string[] logPaths =
            {
                Path.Combine($"{letter}:\\", "Windows", "Panther", "setuperr.log"),
                Path.Combine($"{letter}:\\", "Windows", "Panther", "UnattendGC", "setuperr.log"),
                Path.Combine($"{letter}:\\", "Windows", "Panther", "UnattendGC", "setupact.log"),
                Path.Combine($"{letter}:\\", "LumeStation", "OS", "setup-log.txt")
            };

            foreach (var lp in logPaths)
            {
                if (!File.Exists(lp)) continue;
                var lines = File.ReadAllLines(lp);
                var tail = lines.Skip(Math.Max(0, lines.Length - 28)).ToArray();
                if (tail.Length == 0) continue;
                sb.AppendLine($"=== {lp.Replace($"{letter}:\\", "VHDX:\\")} ({lines.Length} linhas) ===");
                foreach (var ln in tail) sb.AppendLine(ln);
                sb.AppendLine();
            }

            if (sb.Length == 0)
                sb.AppendLine("Nenhum setuperr.log encontrado dentro do VHDX (Windows Setup ainda não gravou erros de Panther).");

            return (true, sb.ToString());
        }
        catch (Exception ex)
        {
            return (false, $"Erro ao ler logs do VHDX: {ex.Message}");
        }
        finally
        {
            try { await DetachVhdxAsync(vhdxPath); } catch { }
        }
    }

    public async Task<(bool Ok, string Message)> UpdateLumeStationInsideVhdxAsync(string vhdxPath, string localSourceDir, bool downloadLatest, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(vhdxPath) || !File.Exists(vhdxPath))
            return (false, "Arquivo LumeStationOS.vhdx não encontrado.");

        string? tempDir = null;
        try
        {
            Report(15, "Preparando atualização do LumeStation", "Localizando última versão...");
            var opt = new LumeOsBuildOptions { LumeStationSourceDir = localSourceDir, DownloadLatestLumeStation = downloadLatest };
            var srcDir = await ResolveLumeStationPayloadAsync(opt, ct);
            if (string.IsNullOrWhiteSpace(srcDir) || !File.Exists(Path.Combine(srcDir, "LumeStation.exe")))
                return (false, "LumeStation.exe não encontrado na origem informada.");
            if (srcDir.StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase)) tempDir = srcDir;

            Report(45, "Montando partição NTFS do LumeStationOS.vhdx", Path.GetFileName(vhdxPath));
            Log($"Montando VHDX: {vhdxPath}...");
            await DetachVhdxAsync(vhdxPath);
            var letter = await MountVhdxDataVolumeAsync(vhdxPath, readOnly: false, ct);
            if (string.IsNullOrWhiteSpace(letter) || !Directory.Exists($"{letter}:\\"))
                return (false, "Não foi possível montar a partição NTFS do VHDX (verifique se o VHDX não está em uso).");
            Log($"✅ Partição NTFS do VHDX montada em {letter}:");

            Report(75, "Atualizando arquivos dentro do LumeStation OS", "Preservando todos os seus saves e configurações...");
            var dst = Path.Combine($"{letter}:\\", "LumeStation");
            Directory.CreateDirectory(dst);
            CopyDirectoryClean(srcDir, dst, skipData: true);

            Report(86, "Sincronizando jogos, atalhos e dados Recomp do usuário", "Resolvendo .lnk, ponte Cross-OS e dados compartilhados (Suspect/VODKA)...");
            await SyncHostUserGamesToVhdxDataAsync(Path.Combine(dst, "Data"), $"{letter}:\\", ct);

            Report(95, "Desmontando VHDX", "Finalizando...");
            await DetachVhdxAsync(vhdxPath);

            Report(100, "✅ LumeStation atualizado dentro do VHDX!", "Pronto para o próximo boot!", running: false, done: true, ok: true, outPath: vhdxPath);
            Log($"✅ LumeStation atualizado com sucesso dentro de {vhdxPath}!");
            return (true, "✅ LumeStation atualizado com sucesso dentro do LumeStationOS.vhdx (sem precisar reiniciar)!");
        }
        finally
        {
            try { await DetachVhdxAsync(vhdxPath); } catch { }
            if (!string.IsNullOrWhiteSpace(tempDir) && Directory.Exists(tempDir))
                try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    /// <summary>
    /// Migrates the user's local LumeStation Data\ (profiles, prefs, custom games, Recomps, emulators, covers,
    /// playtime, IPTV, local audio, CD tags cache, tools &amp; save-backups) into VHDX:\LumeStation\Data\
    /// and enables portable.flag inside the VHDX so it works 100% identically even under the LumeGamer account!
    /// Intelligently skips non-portable DPAPI WebView2 browser caches (~1+ GB saved).
    /// </summary>
    public async Task<(bool Ok, string Message)> MigrateUserDataToVhdxAsync(string vhdxPath, string sourceDataDir, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(vhdxPath) || !File.Exists(vhdxPath))
            return (false, "Arquivo LumeStationOS.vhdx não encontrado.");
        if (string.IsNullOrWhiteSpace(sourceDataDir) || !Directory.Exists(sourceDataDir))
            return (false, "Pasta Data de origem do LumeStation não encontrada.");

        try
        {
            Report(15, "Montando partição NTFS do LumeStationOS.vhdx", Path.GetFileName(vhdxPath));
            Log($"Montando VHDX para migração de dados locais: {vhdxPath}...");
            await DetachVhdxAsync(vhdxPath);
            var letter = await MountVhdxDataVolumeAsync(vhdxPath, readOnly: false, ct);
            if (string.IsNullOrWhiteSpace(letter) || !Directory.Exists($"{letter}:\\"))
                return (false, "Não foi possível montar a partição NTFS do VHDX.");
            Log($"✅ VHDX montado em {letter}:");

            var dstLume = Path.Combine($"{letter}:\\", "LumeStation");
            var dstData = Path.Combine(dstLume, "Data");
            Directory.CreateDirectory(dstData);

            // Enable portable.flag inside VHDX:\LumeStation\ so C:\LumeStation\Data\ is loaded regardless of Windows user name!
            await File.WriteAllTextAsync(Path.Combine(dstLume, "portable.flag"), "portable-lumeos\r\n", Encoding.ASCII, ct);

            Report(35, "Migrando biblioteca, capas, perfis, emuladores e ferramentas", $"De {sourceDataDir} → {letter}:\\LumeStation\\Data (pulando cache WebView2)...");
            Log($"Copiando dados de {sourceDataDir} para {dstData} (ignorando caches WebView2 não-portáveis)...");

            // Robocopy is blazing fast and cleanly excludes WebView2 DPAPI cache folders!
            var roboArgs = $"\"{sourceDataDir}\" \"{dstData}\" /E /R:1 /W:1 /NFL /NDL /NJH /NJS /XD WebView2 WebView2-Session EBWebView Cache \"Code Cache\" GPUCache \"Service Worker\" GrShaderCache ShaderCache DawnCache";
            var robo = await SystemProbeService.RunProcessAsync("robocopy.exe", roboArgs, null, ct);
            if (robo.ExitCode >= 8)
                return (false, $"Erro durante a cópia dos dados (Robocopy código {robo.ExitCode}).");

            Report(82, "Sincronizando jogos, atalhos e dados Recomp do usuário", "Convertendo .lnk, ponte Cross-OS e dados compartilhados (Suspect/VODKA)...");
            await SyncHostUserGamesToVhdxDataAsync(dstData, $"{letter}:\\", ct);

            Report(92, "Desmontando VHDX", "Finalizando...");
            await DetachVhdxAsync(vhdxPath);

            Report(100, "✅ Migração concluída!", "Todos os seus jogos, capas, configs, emuladores e ferramentas já estão no LumeStation OS!", running: false, done: true, ok: true, outPath: vhdxPath);
            Log("🎉 Migração local concluída! No próximo boot no LumeStation OS tudo já aparecerá pronto!");
            return (true, "✅ Biblioteca, capas, configurações, emuladores e ferramentas migrados com sucesso para o LumeStation OS (portable.flag ativado)!");
        }
        catch (Exception ex)
        {
            Log($"❌ ERRO na migração: {ex.Message}");
            Report(0, "Erro na migração", ex.Message, running: false, done: true, ok: false);
            return (false, $"Erro ao migrar dados: {ex.Message}");
        }
        finally
        {
            try { await DetachVhdxAsync(vhdxPath); } catch { }
        }
    }

    /// <summary>
    /// Bridges games that were installed only for the current Windows user (or registered only in the host Windows Registry)
    /// into VHDX:\LumeStation\Data\:
    /// 1) Resolves any .lnk shortcuts inside custom-games.json (e.g. Desktop shortcuts -> real game .exe)
    ///    so they work under the LumeGamer account without touching host user profile paths.
    /// 2) Exports host-only registry/per-user games (GOG Registry, Amazon Prime HKCU, per-user game installs) into host-bridge-games.json,
    ///    which LumeStation automatically remaps to the host Windows drive letter at runtime.
    /// </summary>
    private async Task SyncHostUserGamesToVhdxDataAsync(string dstDataDir, string vhdxRoot, CancellationToken ct)
    {
        try
        {
            Directory.CreateDirectory(dstDataDir);

            // 1. Resolve .lnk shortcuts inside custom-games.json so they point directly to the real .exe
            var customGamesPath = Path.Combine(dstDataDir, "custom-games.json");
            if (File.Exists(customGamesPath))
            {
                try
                {
                    var node = JsonNode.Parse(await File.ReadAllTextAsync(customGamesPath, ct));
                    if (node is JsonArray arr)
                    {
                        int resolvedCount = 0;
                        foreach (var item in arr)
                        {
                            if (item is not JsonObject obj) continue;
                            var exePath = obj["exePath"]?.GetValue<string>();
                            if (string.IsNullOrWhiteSpace(exePath) ||
                                !exePath.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) ||
                                !File.Exists(exePath))
                                continue;

                            var (target, workDir) = ResolveShortcutTarget(exePath);
                            if (!string.IsNullOrWhiteSpace(target) && File.Exists(target))
                            {
                                obj["exePath"] = target;
                                var newDir = !string.IsNullOrWhiteSpace(workDir) && Directory.Exists(workDir)
                                    ? workDir
                                    : Path.GetDirectoryName(target);
                                if (!string.IsNullOrWhiteSpace(newDir))
                                    obj["installDir"] = newDir;
                                resolvedCount++;
                                Log($"🔗 Atalho resolvido no VHDX: {Path.GetFileName(exePath)} → {target}");
                            }
                        }
                        if (resolvedCount > 0)
                        {
                            var jsonOpts = new JsonSerializerOptions { WriteIndented = true };
                            await File.WriteAllTextAsync(customGamesPath, node.ToJsonString(jsonOpts), new UTF8Encoding(false), ct);
                            Log($"✅ {resolvedCount} atalho(s) .lnk convertido(s) para executáveis diretos em custom-games.json!");
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log($"⚠ Aviso ao resolver .lnk em custom-games.json: {ex.Message}");
                }
            }

            // 2. Collect host-only Registry / Per-User games into host-bridge-games.json
            var bridgeList = new List<Dictionary<string, string?>>();
            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void AddBridge(string id, string name, string platform, string platformLabel, string? appId, string? exePath, string? installDir)
            {
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(exePath)) return;
                if (!File.Exists(exePath)) return;
                if (!seenIds.Add(id)) return;
                bridgeList.Add(new Dictionary<string, string?>
                {
                    ["id"] = id,
                    ["name"] = name.Trim(),
                    ["platform"] = platform,
                    ["platformLabel"] = platformLabel,
                    ["appId"] = appId,
                    ["exePath"] = exePath,
                    ["installDir"] = installDir ?? Path.GetDirectoryName(exePath)
                });
            }

            // 2a. GOG Registry entries (HKLM + HKCU)
            void ScanGogReg(RegistryKey hive, string subPath)
            {
                try
                {
                    using var root = hive.OpenSubKey(subPath);
                    if (root == null) return;
                    foreach (var gid in root.GetSubKeyNames())
                    {
                        using var gk = root.OpenSubKey(gid);
                        if (gk == null) continue;
                        var name = gk.GetValue("gameName") as string ?? gk.GetValue("GAMENAME") as string;
                        var path = gk.GetValue("path") as string ?? gk.GetValue("PATH") as string;
                        var exe = gk.GetValue("exe") as string ?? gk.GetValue("EXE") as string;
                        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(exe)) continue;
                        AddBridge($"gog:{gid}", name, "gog", "GOG Galaxy", gid, exe, path);
                    }
                }
                catch { }
            }
            ScanGogReg(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\GOG.com\Games");
            ScanGogReg(Registry.LocalMachine, @"SOFTWARE\GOG.com\Games");
            ScanGogReg(Registry.CurrentUser, @"SOFTWARE\GOG.com\Games");

            // 2b. Per-user installed games in HKCU\Uninstall (Amazon Prime Games, Roblox, Minecraft, itch, etc.)
            try
            {
                using var uninst = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall");
                if (uninst != null)
                {
                    foreach (var sub in uninst.GetSubKeyNames())
                    {
                        using var k = uninst.OpenSubKey(sub);
                        if (k == null) continue;
                        var display = (k.GetValue("DisplayName") as string ?? "").Trim();
                        var loc = (k.GetValue("InstallLocation") as string ?? "").Trim().Trim('"');
                        var uninstStr = (k.GetValue("UninstallString") as string ?? "").Trim();
                        if (string.IsNullOrWhiteSpace(display) || string.IsNullOrWhiteSpace(loc) || !Directory.Exists(loc))
                            continue;

                        bool isAmazon = sub.StartsWith("AmazonGames", StringComparison.OrdinalIgnoreCase)
                            || uninstStr.Contains("Amazon Games", StringComparison.OrdinalIgnoreCase)
                            || loc.Contains("Amazon Games", StringComparison.OrdinalIgnoreCase);

                        if (isAmazon && !display.Contains("Amazon Games", StringComparison.OrdinalIgnoreCase))
                        {
                            var exe = FindLargestGameExe(loc);
                            if (exe != null)
                            {
                                var slug = Regex.Replace(sub, @"[^a-zA-Z0-9_-]", "_").ToLowerInvariant();
                                AddBridge($"prime:{slug}", display, "prime", "Prime Gaming", null, exe, loc);
                            }
                            continue;
                        }

                        // Known per-user games (e.g. Roblox Player installed under AppData\Local\Roblox)
                        if (display.StartsWith("Roblox Player", StringComparison.OrdinalIgnoreCase))
                        {
                            var exe = Path.Combine(loc, "RobloxPlayerBeta.exe");
                            if (File.Exists(exe))
                                AddBridge("host:roblox-player", "Roblox", "custom", "PC Local", null, exe, loc);
                        }
                    }
                }
            }
            catch { }

            var bridgePath = Path.Combine(dstDataDir, "host-bridge-games.json");
            var bridgeJson = JsonSerializer.Serialize(bridgeList, new JsonSerializerOptions { WriteIndented = true });
            await File.WriteAllTextAsync(bridgePath, bridgeJson, new UTF8Encoding(false), ct);
            Log($"✅ Ponte Cross-OS gravada ({bridgeList.Count} jogo(s) de Registro/Usuário + detecção automática Steam/Epic/EA/GOG em todos os discos)!");

            // 3. Share heavy per-user Recomp AppData folders (e.g. %LOCALAPPDATA%\Suspect ~8.4 GB!) with ZERO disk duplication:
            //    Moves to C:\LumeSharedAppData\Suspect (instant same-volume NTFS rename!) + creates Junction back to %LOCALAPPDATA%\Suspect,
            //    so BOTH Host Windows and LumeStation OS share the exact same native game & saves!
            await SharePerUserRecompAppDataAsync("Suspect", ct);

            // 4. Mirror per-user Recomp Registry keys (e.g. HKCU\Software\VODKA\InstallDir) into VHDX LumeGamer's offline NTUSER.DAT!
            await SyncHostRecompRegistryToVhdxAsync(vhdxRoot, ct);

            // 5. Export ALL LumeStation WebView2 session logins (YouTube TV, Netflix, Spotify, Twitch, Store Browser, etc.)
            //    + sync store-accounts / broadcast / IPTV configs from Host PC -> VHDX!
            await SyncHostLoginsToVhdxAsync(dstDataDir, ct);

            // 6. Enable Microsoft-WHQL PawnIO + native SYSTEM CPU Sensor Daemon (CPU Temp °C & CPU Power W)
            //    on BOTH Host Windows and inside LumeStation OS (VHDX)!
            await StagePawnIoAndCpuSensorAsync(vhdxRoot, ct);

            // 7. Ensure ALL external tools (FFmpeg/FFprobe, OBS Studio, HandBrakeCLI, PresentMon, MFG Super Motion + shaders)
            //    are pre-staged inside VHDX:\LumeStation\Data\tools\ so ZERO features ever ask for downloads in LS OS!
            await SyncHostToolsToVhdxAsync(dstDataDir, vhdxRoot, ct);

            // 8. Always verify/repair Winlogon\Shell inside VHDX user profiles so LumeStation OS boots
            //    directly into LumeStation (Console Shell Mode) instead of falling back to Windows Explorer!
            await EnsureVhdxShellModeEnforcedAsync(vhdxRoot, ct);

            // 9. Final readiness verification printed in the log!
            LogVhdxReadinessSummary(vhdxRoot, dstDataDir);
        }
        catch (Exception ex)
        {
            Log($"⚠ Aviso na ponte de jogos do host: {ex.Message}");
        }
    }

    private async Task EnsureVhdxShellModeEnforcedAsync(string vhdxRoot, CancellationToken ct)
    {
        try
        {
            var osDir = Path.Combine(vhdxRoot, "LumeStation", "OS");
            bool hasPending =
                File.Exists(Path.Combine(osDir, "pending-gaming-setup.flag")) ||
                File.Exists(Path.Combine(osDir, "pending-cpusensor-setup.flag"));

            string desiredShell = hasPending
                ? @"C:\LumeStation\OS\LumeOS-ShellBoot.cmd"
                : @"C:\LumeStation\LumeStation.exe --console-os --shell-mode";

            // Always keep LumeOS-ShellBoot.cmd updated in case a pending setup is scheduled
            if (hasPending)
            {
                Directory.CreateDirectory(osDir);
                await File.WriteAllTextAsync(Path.Combine(osDir, "LumeOS-ShellBoot.cmd"),
                    PayloadGeneratorService.GenerateShellBootWrapperCmd(), Encoding.ASCII, ct);
            }

            var usersDir = Path.Combine(vhdxRoot, "Users");
            if (!Directory.Exists(usersDir)) return;

            foreach (var uDir in Directory.GetDirectories(usersDir))
            {
                var uName = Path.GetFileName(uDir);
                if (uName.Equals("Public", StringComparison.OrdinalIgnoreCase) ||
                    uName.Equals("Default", StringComparison.OrdinalIgnoreCase) ||
                    uName.Equals("Default User", StringComparison.OrdinalIgnoreCase) ||
                    uName.Equals("All Users", StringComparison.OrdinalIgnoreCase))
                    continue;

                var ntuser = Path.Combine(uDir, "NTUSER.DAT");
                if (!File.Exists(ntuser)) continue;

                var ld = await SystemProbeService.RunProcessAsync("reg.exe", $"load HKLM\\LUME_VHDX_SHELL \"{ntuser}\"", null, ct);
                if (ld.ExitCode != 0) continue;
                try
                {
                    await SystemProbeService.RunProcessAsync("reg.exe",
                        $"add \"HKLM\\LUME_VHDX_SHELL\\Software\\Microsoft\\Windows NT\\CurrentVersion\\Winlogon\" /v Shell /t REG_SZ /d \"{desiredShell}\" /f",
                        null, ct);
                    Log($"✅ Boot direto em Modo Console OS garantido para '{uName}': Shell → {desiredShell}");
                }
                finally
                {
                    await SystemProbeService.RunProcessAsync("reg.exe", "unload HKLM\\LUME_VHDX_SHELL", null, ct);
                }
            }
        }
        catch (Exception ex)
        {
            Log($"⚠ Aviso ao verificar Winlogon\\Shell no VHDX: {ex.Message}");
        }
    }

    private async Task SyncHostToolsToVhdxAsync(string vhdxDataDir, string vhdxRoot, CancellationToken ct)
    {
        try
        {
            var dstTools = Path.Combine(vhdxDataDir, "tools");
            Directory.CreateDirectory(dstTools);

            var hostData = HostWebViewCookieExporter.FindBestHostLumeDataDir();
            if (!string.IsNullOrWhiteSpace(hostData))
            {
                var srcTools = Path.Combine(hostData, "tools");

                // 7a. Mirror ALL non-WebView2 root JSON configs, custom-art & save-backups from Host Data\ so profile stays 100% synced!
                string[] rootJsonFiles =
                [
                    "art-colors.json", "cd-tags-cache.json", "cloud-sync-config.json",
                    "custom-games.json", "emulators.json", "framegen-config.json",
                    "game-art-overrides.json", "game-synopsis-cache.json", "game-title-overrides.json",
                    "gamemode-config.json", "hotkeys.json", "local-audio-config.json",
                    "optimizer-config.json", "prefs.json", "profiles-index.json",
                    "steam-appnames-cache.json", "xbox-catalog-cache.json"
                ];
                foreach (var fn in rootJsonFiles)
                {
                    var s = Path.Combine(hostData, fn);
                    var d = Path.Combine(vhdxDataDir, fn);
                    if (File.Exists(s))
                        try { File.Copy(s, d, overwrite: true); } catch { }
                }

                // Re-resolve any .lnk inside custom-games.json right after copying fresh copy from Host!
                var cgPath = Path.Combine(vhdxDataDir, "custom-games.json");
                if (File.Exists(cgPath))
                {
                    try
                    {
                        var node = JsonNode.Parse(await File.ReadAllTextAsync(cgPath, ct));
                        if (node is JsonArray arr)
                        {
                            int fixedLnk = 0;
                            foreach (var item in arr)
                            {
                                if (item is not JsonObject obj) continue;
                                var ep = obj["exePath"]?.GetValue<string>();
                                if (string.IsNullOrWhiteSpace(ep) || !ep.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) || !File.Exists(ep))
                                    continue;
                                var (tgt, wd) = ResolveShortcutTarget(ep);
                                if (!string.IsNullOrWhiteSpace(tgt) && File.Exists(tgt))
                                {
                                    obj["exePath"] = tgt;
                                    var nd = !string.IsNullOrWhiteSpace(wd) && Directory.Exists(wd) ? wd : Path.GetDirectoryName(tgt);
                                    if (!string.IsNullOrWhiteSpace(nd)) obj["installDir"] = nd;
                                    fixedLnk++;
                                }
                            }
                            if (fixedLnk > 0)
                                await File.WriteAllTextAsync(cgPath, node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false), ct);
                        }
                    }
                    catch { }
                }

                // Sync custom-art (only newer/missing files via robocopy /XO so it's instant!)
                var srcArt = Path.Combine(hostData, "custom-art");
                var dstArt = Path.Combine(vhdxDataDir, "custom-art");
                if (Directory.Exists(srcArt))
                    await SystemProbeService.RunProcessAsync("robocopy.exe", $"\"{srcArt}\" \"{dstArt}\" /E /XO /R:1 /W:1 /NFL /NDL /NJH /NJS", null, ct);

                // Sync profile JSON files (prefs, play-sessions, broadcast, store-accounts, iptv, trophies, quick-resume)
                var srcDefProf = Path.Combine(hostData, "profiles", "default");
                var dstDefProf = Path.Combine(vhdxDataDir, "profiles", "default");
                if (Directory.Exists(srcDefProf))
                {
                    Directory.CreateDirectory(dstDefProf);
                    foreach (var jf in Directory.GetFiles(srcDefProf, "*.json"))
                    {
                        try { File.Copy(jf, Path.Combine(dstDefProf, Path.GetFileName(jf)), overwrite: true); } catch { }
                    }
                }

                // 7b. OBS Studio portable engine
                var srcObs = Path.Combine(srcTools, "obs");
                var dstObs = Path.Combine(dstTools, "obs");
                if (File.Exists(Path.Combine(srcObs, "bin", "64bit", "obs64.exe")) &&
                    !File.Exists(Path.Combine(dstObs, "bin", "64bit", "obs64.exe")))
                {
                    Log("📹 Copiando Motor OBS Studio portátil para o LumeStation OS...");
                    await SystemProbeService.RunProcessAsync("robocopy.exe", $"\"{srcObs}\" \"{dstObs}\" /E /R:1 /W:1 /NFL /NDL /NJH /NJS", null, ct);
                    Log("✅ Motor OBS Studio portátil instalado no VHDX!");
                }

                // 7c. HandBrakeCLI
                var srcHb = Path.Combine(srcTools, "handbrake");
                var dstHb = Path.Combine(dstTools, "handbrake");
                if (Directory.Exists(srcHb) && !File.Exists(Path.Combine(dstHb, "HandBrakeCLI.exe")))
                {
                    Log("🎬 Copiando HandBrakeCLI para o LumeStation OS...");
                    await SystemProbeService.RunProcessAsync("robocopy.exe", $"\"{srcHb}\" \"{dstHb}\" /E /R:1 /W:1 /NFL /NDL /NJH /NJS", null, ct);
                }

                // 7d. PresentMon 2.6.0
                var srcPm = Path.Combine(srcTools, "PresentMon-2.6.0-x64.exe");
                var dstPm = Path.Combine(dstTools, "PresentMon-2.6.0-x64.exe");
                if (File.Exists(srcPm) && !File.Exists(dstPm))
                    File.Copy(srcPm, dstPm, overwrite: true);
            }

            // 7e. FFmpeg + FFprobe (CRITICAL for Multistream Live + Audio CD FLAC/MP3 Ripper!)
            var dstFfmpegDir = Path.Combine(dstTools, "ffmpeg");
            if (!File.Exists(Path.Combine(dstFfmpegDir, "ffmpeg.exe")))
            {
                var foundFfmpeg = FindHostBinary("ffmpeg.exe", hostData);
                if (!string.IsNullOrWhiteSpace(foundFfmpeg) && File.Exists(foundFfmpeg))
                {
                    Directory.CreateDirectory(dstFfmpegDir);
                    Log($"🎞 Copiando FFmpeg + FFprobe ({Path.GetDirectoryName(foundFfmpeg)}) para o LumeStation OS...");
                    File.Copy(foundFfmpeg, Path.Combine(dstFfmpegDir, "ffmpeg.exe"), overwrite: true);
                    var srcProbe = Path.Combine(Path.GetDirectoryName(foundFfmpeg)!, "ffprobe.exe");
                    if (File.Exists(srcProbe))
                        File.Copy(srcProbe, Path.Combine(dstFfmpegDir, "ffprobe.exe"), overwrite: true);

                    // Also ensure Host portable Data\tools\ffmpeg has it so Host never depends on WinGet PATH
                    if (!string.IsNullOrWhiteSpace(hostData))
                    {
                        var hostFfDir = Path.Combine(hostData, "tools", "ffmpeg");
                        if (!File.Exists(Path.Combine(hostFfDir, "ffmpeg.exe")))
                        {
                            try
                            {
                                Directory.CreateDirectory(hostFfDir);
                                File.Copy(foundFfmpeg, Path.Combine(hostFfDir, "ffmpeg.exe"), overwrite: true);
                                if (File.Exists(srcProbe)) File.Copy(srcProbe, Path.Combine(hostFfDir, "ffprobe.exe"), overwrite: true);
                            }
                            catch { }
                        }
                    }
                    Log("✅ FFmpeg + FFprobe instalados no VHDX (Multistream + Ripper de CD prontos)!");
                }
                else
                {
                    Log("⚠ FFmpeg não encontrado no Windows principal — Multistream pode pedir instalação na primeira vez.");
                }
            }

            // 7f. MFG Super Motion (Frame Gen) + pre-compiled shader cache & preferences (DXGI for Shell Mode!)
            var hostMfg = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "MFG SUPER MOTION");
            var dstMfg = Path.Combine(dstTools, "mfgsm");
            if (File.Exists(Path.Combine(hostMfg, "Mfg Super Motion.exe")) &&
                !File.Exists(Path.Combine(dstMfg, "Mfg Super Motion.exe")))
            {
                Log("⚡ Copiando MFG Super Motion (Frame Gen) para o LumeStation OS...");
                await SystemProbeService.RunProcessAsync("robocopy.exe", $"\"{hostMfg}\" \"{dstMfg}\" /E /R:1 /W:1 /NFL /NDL /NJH /NJS", null, ct);
                Log("✅ MFG Super Motion pré-instalado no VHDX!");
            }

            // Copy MFG Super Motion pre-compiled Engine shaders & Learned data into LumeGamer's AppData\Local
            var hostMfgData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MFG SUPER MOTION");
            var usersDir = Path.Combine(vhdxRoot, "Users");
            if (Directory.Exists(hostMfgData) && Directory.Exists(usersDir))
            {
                foreach (var uDir in Directory.GetDirectories(usersDir))
                {
                    var uName = Path.GetFileName(uDir);
                    if (uName.Equals("Public", StringComparison.OrdinalIgnoreCase) ||
                        uName.Equals("Default", StringComparison.OrdinalIgnoreCase) ||
                        uName.Equals("Default User", StringComparison.OrdinalIgnoreCase) ||
                        uName.Equals("All Users", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var dstMfgAppData = Path.Combine(uDir, "AppData", "Local", "MFG SUPER MOTION");
                    Directory.CreateDirectory(dstMfgAppData);
                    await SystemProbeService.RunProcessAsync("robocopy.exe", $"\"{hostMfgData}\" \"{dstMfgAppData}\" /E /XO /R:1 /W:1 /NFL /NDL /NJH /NJS", null, ct);

                    // Ensure start.cfg uses DXGI (capture_api=0) inside LumeStation OS Shell Mode
                    var startCfg = Path.Combine(dstMfgAppData, "Engine", "start.cfg");
                    if (File.Exists(startCfg))
                    {
                        try
                        {
                            var txt = await File.ReadAllTextAsync(startCfg, ct);
                            txt = Regex.Replace(txt, @"(?m)^capture_api=\d+", "capture_api=0");
                            await File.WriteAllTextAsync(startCfg, txt, new UTF8Encoding(false), ct);
                        }
                        catch { }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log($"⚠ Aviso ao sincronizar ferramentas (FFmpeg / OBS / MFG) para o VHDX: {ex.Message}");
        }
    }

    private static string? FindHostBinary(string exeName, string? hostDataDir)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(hostDataDir))
            {
                var tDir = Path.Combine(hostDataDir, "tools");
                if (Directory.Exists(tDir))
                {
                    var hit = Directory.EnumerateFiles(tDir, exeName, SearchOption.AllDirectories).FirstOrDefault();
                    if (!string.IsNullOrWhiteSpace(hit)) return hit;
                }
            }

            // Check WinGet packages (e.g. Gyan.FFmpeg)
            var wingetDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WinGet", "Packages");
            if (Directory.Exists(wingetDir))
            {
                var wgHit = Directory.EnumerateFiles(wingetDir, exeName, SearchOption.AllDirectories).FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(wgHit)) return wgHit;
            }

            // Check PATH environment variable
            var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (var dir in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    var cand = Path.Combine(dir.Trim(), exeName);
                    if (File.Exists(cand))
                    {
                        // Resolve WinGet shim/reparse link if needed
                        var fi = new FileInfo(cand);
                        if (fi.Length > 500_000) return cand;
                    }
                }
                catch { }
            }
        }
        catch { }
        return null;
    }

    private void LogVhdxReadinessSummary(string vhdxRoot, string vhdxDataDir)
    {
        var tools = Path.Combine(vhdxDataDir, "tools");
        bool hasExe = File.Exists(Path.Combine(vhdxRoot, "LumeStation", "LumeStation.exe"));
        bool hasPortable = File.Exists(Path.Combine(vhdxRoot, "LumeStation", "portable.flag"));
        bool hasObs = File.Exists(Path.Combine(tools, "obs", "bin", "64bit", "obs64.exe"));
        bool hasFfmpeg = File.Exists(Path.Combine(tools, "ffmpeg", "ffmpeg.exe"));
        bool hasHb = File.Exists(Path.Combine(tools, "handbrake", "HandBrakeCLI.exe"));
        bool hasPm = File.Exists(Path.Combine(tools, "PresentMon-2.6.0-x64.exe"));
        bool hasMfg = File.Exists(Path.Combine(tools, "mfgsm", "Mfg Super Motion.exe"));
        bool hasPawn = File.Exists(Path.Combine(vhdxRoot, "LumeStation", "OS", "PawnIO", "PawnIO_setup.exe")) ||
                       File.Exists(Path.Combine(vhdxRoot, "Program Files", "PawnIO", "PawnIOLib.dll"));
        bool hasCookies = File.Exists(Path.Combine(vhdxDataDir, HostWebViewCookieExporter.PendingFileName));
        bool hasSuspect = Directory.Exists(@"C:\LumeSharedAppData\Suspect");

        static string Ok(bool b) => b ? "✅" : "⚠";
        Log("══════════════════════════════════════════════════════════");
        Log("  📋 CHECKLIST COMPLETO DO LUMESTATION OS (PRONTO P/ BOOT)");
        Log("══════════════════════════════════════════════════════════");
        Log($"  {Ok(hasExe && hasPortable)} LumeStation.exe + portable.flag");
        Log($"  {Ok(hasObs)} Motor OBS Studio Zero-Copy (obs64.exe)");
        Log($"  {Ok(hasFfmpeg)} FFmpeg + FFprobe (Multistream + Ripper CD FLAC/MP3)");
        Log($"  {Ok(hasHb)} HandBrakeCLI (Compressor de Gravações)");
        Log($"  {Ok(hasPm)} Intel PresentMon 2.6.0 (FPS / Média / 1% Low / 0.1% Low)");
        Log($"  {Ok(hasMfg)} MFG Super Motion (Frame Gen DXGI + Shaders)");
        Log($"  {Ok(hasPawn)} PawnIO WHQL + Daemon CPU (Temperatura °C + Watts)");
        Log($"  {Ok(hasCookies)} Logins WebView2 exportados (YouTube TV / Streaming / Lojas)");
        Log($"  {Ok(hasSuspect)} Recomp Suspect compartilhado sem duplicar 8,4 GB");
        Log("══════════════════════════════════════════════════════════");
    }

    private async Task SyncHostLoginsToVhdxAsync(string vhdxDataDir, CancellationToken ct)
    {
        try
        {
            var hostData = HostWebViewCookieExporter.FindBestHostLumeDataDir();
            if (string.IsNullOrWhiteSpace(hostData)) return;

            // Sync account/streaming JSON configs (store-accounts, broadcast, iptv, cloud-sync) into VHDX default profile
            var srcDefProf = Path.Combine(hostData, "profiles", "default");
            var dstDefProf = Path.Combine(vhdxDataDir, "profiles", "default");
            if (Directory.Exists(srcDefProf))
            {
                Directory.CreateDirectory(dstDefProf);
                string[] syncFiles = ["store-accounts.json", "broadcast-config.json", "iptv-config.json", "trophies-cache.json"];
                foreach (var fn in syncFiles)
                {
                    var s = Path.Combine(srcDefProf, fn);
                    var d = Path.Combine(dstDefProf, fn);
                    if (File.Exists(s))
                        try { File.Copy(s, d, overwrite: true); } catch { }
                }
                var cloudSrc = Path.Combine(hostData, "cloud-sync-config.json");
                if (File.Exists(cloudSrc))
                    try { File.Copy(cloudSrc, Path.Combine(vhdxDataDir, "cloud-sync-config.json"), overwrite: true); } catch { }
            }

            Log($"🔑 Exportando logins das sessões WebView2 do LumeStation ({hostData})...");
            var (cookieCount, sessCount) = await HostWebViewCookieExporter.ExportHostSessionsToVhdxAsync(hostData, vhdxDataDir, Log, ct);
            if (cookieCount > 0)
                Log($"✅ {cookieCount} cookies de {sessCount} sessão(ões) prontos para re-criptografia automática no próximo boot do LumeStation OS!");
            else
                Log("ℹ Nenhuma sessão WebView2 com cookies encontrada para exportar.");
        }
        catch (Exception ex)
        {
            Log($"⚠ Aviso ao migrar logins WebView2: {ex.Message}");
        }
    }

    private async Task StagePawnIoAndCpuSensorAsync(string vhdxRoot, CancellationToken ct)
    {
        try
        {
            // 1. Activate native SYSTEM CPU sensor daemon on Host Windows right now (zero UAC for user!)
            var hostPawnDir = @"C:\Program Files\PawnIO";
            bool hasPawnIo = File.Exists(Path.Combine(hostPawnDir, "PawnIOLib.dll"));
            if (hasPawnIo)
            {
                var detLumeDir = SystemProbeService.DetectLumeStationDir();
                var hostLumeExe = !string.IsNullOrWhiteSpace(detLumeDir)
                    ? Path.Combine(detLumeDir, "LumeStation.exe")
                    : "";

                if (File.Exists(hostLumeExe))
                {
                    var psHost = $@"
$act = New-ScheduledTaskAction -Execute '{hostLumeExe.Replace("'", "''")}' -Argument '--cpu-sensor-daemon'
$trg = New-ScheduledTaskTrigger -AtStartup
$prn = New-ScheduledTaskPrincipal -UserId 'NT AUTHORITY\SYSTEM' -LogonType ServiceAccount -RunLevel Highest
$set = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Days 0) -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1)
Register-ScheduledTask -TaskName 'LumeStationCpuSensor' -Action $act -Trigger $trg -Principal $prn -Settings $set -Force | Out-Null
Start-ScheduledTask -TaskName 'LumeStationCpuSensor' -ErrorAction SilentlyContinue
";
                    await SystemProbeService.RunProcessAsync("powershell.exe",
                        $"-NoProfile -ExecutionPolicy Bypass -Command \"{psHost.Replace("\"", "\\\"").Replace("\r", " ").Replace("\n", "; ")}\"", null, ct);
                    Log("✅ Sensor nativo de CPU (PawnIO WHQL — Temperatura °C + Watts) ativado no Windows principal!");
                }

                // 2. Stage official WHQL PawnIO_setup.exe (needed to create the Root\PawnIO software device!)
                var osDir = Path.Combine(vhdxRoot, "LumeStation", "OS");
                var dstPawnDrv = Path.Combine(osDir, "PawnIO");
                Directory.CreateDirectory(dstPawnDrv);
                var dstPawnSetup = Path.Combine(dstPawnDrv, "PawnIO_setup.exe");

                // PawnIO's own uninstall.exe in C:\Program Files\PawnIO is the exact official PawnIO_setup.exe binary!
                var hostUninst = Path.Combine(hostPawnDir, "uninstall.exe");
                if (!File.Exists(dstPawnSetup) && File.Exists(hostUninst))
                {
                    File.Copy(hostUninst, dstPawnSetup, overwrite: true);
                }
                else if (!File.Exists(dstPawnSetup))
                {
                    try
                    {
                        using var hc = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
                        hc.DefaultRequestHeaders.UserAgent.ParseAdd("LumeStationOSBuilder/1.0");
                        var bytes = await hc.GetByteArrayAsync("https://github.com/namazso/PawnIO.Setup/releases/latest/download/PawnIO_setup.exe", ct);
                        await File.WriteAllBytesAsync(dstPawnSetup, bytes, ct);
                    }
                    catch { }
                }

                // Schedule 1-time silent PawnIO_setup.exe -install -silent + LumeStationCpuSensor activation inside LumeStation OS
                if (File.Exists(dstPawnSetup) && !File.Exists(Path.Combine(osDir, "cpu-sensor-v2-ready.flag")))
                {
                    await File.WriteAllTextAsync(Path.Combine(osDir, "Install-CpuSensor.ps1"),
                        PayloadGeneratorService.GenerateInstallCpuSensorPs1(), new UTF8Encoding(false), ct);
                    await File.WriteAllTextAsync(Path.Combine(osDir, "LumeOS-ShellBoot.cmd"),
                        PayloadGeneratorService.GenerateShellBootWrapperCmd(), Encoding.ASCII, ct);
                    await File.WriteAllTextAsync(Path.Combine(osDir, "pending-cpusensor-setup.flag"),
                        DateTime.Now.ToString("O"), Encoding.ASCII, ct);

                    var usersDir = Path.Combine(vhdxRoot, "Users");
                    if (Directory.Exists(usersDir))
                    {
                        foreach (var uDir in Directory.GetDirectories(usersDir))
                        {
                            var uName = Path.GetFileName(uDir);
                            if (uName.Equals("Public", StringComparison.OrdinalIgnoreCase) ||
                                uName.Equals("Default", StringComparison.OrdinalIgnoreCase) ||
                                uName.Equals("Default User", StringComparison.OrdinalIgnoreCase) ||
                                uName.Equals("All Users", StringComparison.OrdinalIgnoreCase))
                                continue;

                            var ntuser = Path.Combine(uDir, "NTUSER.DAT");
                            if (!File.Exists(ntuser)) continue;
                            var ld = await SystemProbeService.RunProcessAsync("reg.exe", $"load HKLM\\LUME_VHDX_CPU \"{ntuser}\"", null, ct);
                            if (ld.ExitCode != 0) continue;
                            try
                            {
                                await SystemProbeService.RunProcessAsync("reg.exe",
                                    "add \"HKLM\\LUME_VHDX_CPU\\Software\\Microsoft\\Windows NT\\CurrentVersion\\Winlogon\" /v Shell /t REG_SZ /d \"C:\\LumeStation\\OS\\LumeOS-ShellBoot.cmd\" /f",
                                    null, ct);
                            }
                            finally
                            {
                                await SystemProbeService.RunProcessAsync("reg.exe", "unload HKLM\\LUME_VHDX_CPU", null, ct);
                            }
                        }
                    }
                    Log("✅ Instalador oficial WHQL PawnIO_setup.exe (-install -silent) + Sensor nativo de CPU agendados para ativação silenciosa no próximo boot do LumeStation OS!");
                }
            }
            else
            {
                Log("ℹ PawnIO não detectado no host — sensores de CPU usarão HWiNFO64 / Afterburner caso abertos.");
            }
        }
        catch (Exception ex)
        {
            Log($"⚠ Aviso ao preparar PawnIO/Sensores de CPU: {ex.Message}");
        }
    }

    private async Task SharePerUserRecompAppDataAsync(string folderName, CancellationToken ct)
    {
        try
        {
            var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localApp)) return;
            var srcDir = Path.Combine(localApp, folderName);
            if (!Directory.Exists(srcDir)) return;

            var rootDrive = Path.GetPathRoot(srcDir) ?? @"C:\";
            var sharedBase = Path.Combine(rootDrive, "LumeSharedAppData");
            var sharedTarget = Path.Combine(sharedBase, folderName);

            var srcInfo = new DirectoryInfo(srcDir);
            bool alreadyJunction = (srcInfo.Attributes & FileAttributes.ReparsePoint) != 0;

            if (!alreadyJunction)
            {
                if (Directory.Exists(sharedTarget))
                {
                    Log($"ℹ Pasta compartilhada já existe em {sharedTarget} — mantendo intacta.");
                    return;
                }

                Directory.CreateDirectory(sharedBase);
                // Instant same-volume NTFS move (0 bytes copied, 0 extra space!)
                Directory.Move(srcDir, sharedTarget);

                // Create transparent NTFS Junction back at C:\Users\<User>\AppData\Local\<folderName>
                var mk = await SystemProbeService.RunProcessAsync("cmd.exe", $"/c mklink /J \"{srcDir}\" \"{sharedTarget}\"", null, ct);
                if (mk.ExitCode != 0)
                {
                    // Rollback immediately if junction failed!
                    Directory.Move(sharedTarget, srcDir);
                    Log($"⚠ Não foi possível criar junction para {folderName}; revertido com segurança.");
                    return;
                }

                // Grant Users (S-1-5-32-545) Modify access ONLY on C:\LumeSharedAppData\<folderName> so LumeGamer in LS OS can read/save!
                await SystemProbeService.RunProcessAsync("icacls.exe", $"\"{sharedTarget}\" /grant *S-1-5-32-545:(OI)(CI)M /T /C /Q", null, ct);
                Log($"🔗 {folderName} compartilhado sem duplicar espaço ({sharedTarget}) — pronto para Windows e LumeStation OS com saves unificados!");
            }
            else if (Directory.Exists(sharedTarget))
            {
                // Ensure permissions are already set
                await SystemProbeService.RunProcessAsync("icacls.exe", $"\"{sharedTarget}\" /grant *S-1-5-32-545:(OI)(CI)M /C /Q", null, ct);
                Log($"✅ {folderName} já está compartilhado em {sharedTarget} para o LumeStation OS!");
            }
        }
        catch (Exception ex)
        {
            Log($"⚠ Aviso ao compartilhar AppData de {folderName}: {ex.Message}");
        }
    }

    private async Task SyncHostRecompRegistryToVhdxAsync(string vhdxRoot, CancellationToken ct)
    {
        try
        {
            using var vodkaKey = Registry.CurrentUser.OpenSubKey(@"Software\VODKA", writable: false);
            var vodkaDir = vodkaKey?.GetValue("InstallDir") as string;
            if (string.IsNullOrWhiteSpace(vodkaDir)) return;

            var usersDir = Path.Combine(vhdxRoot, "Users");
            if (!Directory.Exists(usersDir)) return;

            foreach (var uDir in Directory.GetDirectories(usersDir))
            {
                var uName = Path.GetFileName(uDir);
                if (uName.Equals("Public", StringComparison.OrdinalIgnoreCase) ||
                    uName.Equals("Default", StringComparison.OrdinalIgnoreCase) ||
                    uName.Equals("Default User", StringComparison.OrdinalIgnoreCase) ||
                    uName.Equals("All Users", StringComparison.OrdinalIgnoreCase))
                    continue;

                var ntuser = Path.Combine(uDir, "NTUSER.DAT");
                if (!File.Exists(ntuser)) continue;

                var load = await SystemProbeService.RunProcessAsync("reg.exe", $"load HKLM\\LUME_VHDX_RECOMP \"{ntuser}\"", null, ct);
                if (load.ExitCode != 0) continue;
                try
                {
                    await SystemProbeService.RunProcessAsync("reg.exe",
                        $"add \"HKLM\\LUME_VHDX_RECOMP\\Software\\VODKA\" /v InstallDir /t REG_SZ /d \"{vodkaDir}\" /f", null, ct);
                    Log($"✅ Registro Recomp sincronizado no VHDX ({uName}): HKCU\\Software\\VODKA → {vodkaDir}");
                }
                finally
                {
                    await SystemProbeService.RunProcessAsync("reg.exe", "unload HKLM\\LUME_VHDX_RECOMP", null, ct);
                }
            }
        }
        catch (Exception ex)
        {
            Log($"⚠ Aviso ao sincronizar registro Recomp no VHDX: {ex.Message}");
        }
    }

    private static (string? TargetPath, string? WorkingDir) ResolveShortcutTarget(string lnkPath)
    {
        try
        {
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null) return (null, null);
            var shell = Activator.CreateInstance(shellType);
            if (shell == null) return (null, null);
            var shortcut = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, [lnkPath]);
            if (shortcut == null) return (null, null);
            var scType = shortcut.GetType();
            var target = scType.InvokeMember("TargetPath", BindingFlags.GetProperty, null, shortcut, null) as string;
            var workDir = scType.InvokeMember("WorkingDirectory", BindingFlags.GetProperty, null, shortcut, null) as string;
            return (target, workDir);
        }
        catch
        {
            return (null, null);
        }
    }

    private static string? FindLargestGameExe(string dir)
    {
        try
        {
            return Directory.GetFiles(dir, "*.exe", SearchOption.TopDirectoryOnly)
                .Where(f =>
                {
                    var fn = Path.GetFileName(f).ToLowerInvariant();
                    return !fn.Contains("unins") && !fn.Contains("crash") && !fn.Contains("redist") && !fn.Contains("updater");
                })
                .OrderByDescending(f => { try { return new FileInfo(f).Length; } catch { return 0L; } })
                .FirstOrDefault();
        }
        catch { return null; }
    }

    /// <summary>
    /// Runs a comprehensive 7-point offline forensic audit on an existing LumeStationOS.vhdx:
    /// 1) Physical GPU driver + Vulkan runtime, 2) Visual C++ 2015-2022 x64/x86, 3) DirectX &amp; XInput,
    /// 4) WebView2 Runtime, 5) Offline Pagefile registry, 6) LumeStation &amp; portable Data, 7) Crashes/Minidumps.
    /// </summary>
    public async Task<(bool Ok, string ReportText, int IssueCount)> AuditVhdxHealthAsync(string vhdxPath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(vhdxPath) || !File.Exists(vhdxPath))
            return (false, "Arquivo LumeStationOS.vhdx não encontrado.", 1);

        var sb = new StringBuilder();
        int issues = 0;
        bool hiveLoaded = false;

        try
        {
            Report(15, "Montando VHDX para Auditoria Completa", Path.GetFileName(vhdxPath));
            await DetachVhdxAsync(vhdxPath);
            var letter = await MountVhdxDataVolumeAsync(vhdxPath, readOnly: true, ct);
            if (string.IsNullOrWhiteSpace(letter) || !Directory.Exists($"{letter}:\\"))
                return (false, "Não foi possível montar a partição NTFS do VHDX em modo leitura.", 1);

            var root = $"{letter}:\\";
            var sys32 = Path.Combine(root, "Windows", "System32");
            var wow64 = Path.Combine(root, "Windows", "SysWOW64");

            sb.AppendLine("══════════════════════════════════════════════════════════════");
            sb.AppendLine($"  🔬 AUDITORIA DE SAÚDE — {Path.GetFileName(vhdxPath)} ({letter}:)");
            sb.AppendLine("══════════════════════════════════════════════════════════════");

            // 1. Physical GPU Driver & Vulkan
            Report(30, "Auditando GPU física & Vulkan...", "DISM /Get-Drivers + vulkan-1.dll");
            var drvRes = await SystemProbeService.RunProcessAsync("dism.exe", $"/English /Image:{root} /Get-Drivers", null, ct);
            bool hasVulkan = File.Exists(Path.Combine(sys32, "vulkan-1.dll"));
            bool hasNvDriver = drvRes.StdOut.Contains("nv_disp", StringComparison.OrdinalIgnoreCase) || drvRes.StdOut.Contains("Provider Name : NVIDIA", StringComparison.OrdinalIgnoreCase);
            bool hasAmdDriver = drvRes.StdOut.Contains("Provider Name : Advanced Micro Devices", StringComparison.OrdinalIgnoreCase) || drvRes.StdOut.Contains("Provider Name : AMD", StringComparison.OrdinalIgnoreCase);
            bool hasIntelGpu = drvRes.StdOut.Contains("iigd", StringComparison.OrdinalIgnoreCase) && drvRes.StdOut.Contains("Class Name : Display", StringComparison.OrdinalIgnoreCase);
            bool hasRealPhysicalGpu = hasNvDriver || hasAmdDriver || hasIntelGpu;

            if (hasRealPhysicalGpu && hasVulkan)
            {
                string vendor = hasNvDriver ? "NVIDIA" : (hasAmdDriver ? "AMD" : "Intel");
                sb.AppendLine($"✅ [1/7 GPU & Vulkan] Driver físico {vendor} instalado no DriverStore + vulkan-1.dll presente!");
            }
            else
            {
                issues++;
                sb.AppendLine($"❌ [1/7 GPU & Vulkan] FALTANDO! DriverFísicoGPU={hasRealPhysicalGpu} (NVIDIA={hasNvDriver}, AMD={hasAmdDriver}, Intel={hasIntelGpu}), vulkan-1.dll={hasVulkan} -> Causa 'Vulkan device query failed (-9)'!");
            }

            // Check if any dangerous VPN/NDIS driver exists in VHDX
            if (drvRes.StdOut.Contains("kltun", StringComparison.OrdinalIgnoreCase) || drvRes.StdOut.Contains("Kaspersky", StringComparison.OrdinalIgnoreCase))
            {
                issues++;
                sb.AppendLine("❌ [Alerta NDIS] Driver Kaspersky/kltun detectado no VHDX (risco de tela azul NDIS.SYS)!");
            }

            // 2. Visual C++ 2015-2022 Redistributable (x64 & x86)
            Report(48, "Auditando Visual C++ & DirectX...", "System32 + SysWOW64");
            string[] vcDlls = { "vcruntime140.dll", "vcruntime140_1.dll", "msvcp140.dll" };
            var missingVc64 = vcDlls.Where(d => !File.Exists(Path.Combine(sys32, d))).ToList();
            var missingVc86 = new[] { "vcruntime140.dll", "msvcp140.dll" }.Where(d => !File.Exists(Path.Combine(wow64, d))).ToList();
            if (missingVc64.Count == 0 && missingVc86.Count == 0)
                sb.AppendLine("✅ [2/7 Visual C++ 2015-2022] DLLs x64 e x86 completas.");
            else
            {
                issues++;
                sb.AppendLine($"❌ [2/7 Visual C++ 2015-2022] Faltando: x64=[{string.Join(", ", missingVc64)}] x86=[{string.Join(", ", missingVc86)}] -> Jogos/Recomps/Emuladores podem não abrir!");
            }

            // 3. DirectX & XInput
            string[] dxDlls = { "d3dcompiler_47.dll", "xinput1_4.dll", "d3dx9_43.dll", "d3dx11_43.dll", "xinput1_3.dll" };
            var missingDx = dxDlls.Where(d => !File.Exists(Path.Combine(sys32, d))).ToList();
            if (missingDx.Count == 0)
                sb.AppendLine("✅ [3/7 DirectX & XInput] DLLs essenciais (DX9/DX11/D3DCompiler/XInput) presentes.");
            else
            {
                issues++;
                sb.AppendLine($"⚠️ [3/7 DirectX Legacy] Faltando em System32: [{string.Join(", ", missingDx)}] (clique no botão de Auto-Reparo para copiar do seu Windows!).");
            }

            // 4. WebView2 Runtime
            var wvDir = Path.Combine(root, "Program Files (x86)", "Microsoft", "EdgeWebView", "Application");
            bool hasWv2 = Directory.Exists(wvDir) && Directory.GetDirectories(wvDir).Length > 0;
            if (hasWv2) sb.AppendLine("✅ [4/7 WebView2 Runtime] Presente (interface do LumeStation OK).");
            else { issues++; sb.AppendLine("⚠️ [4/7 WebView2 Runtime] Não detectado em Program Files (x86)\\Microsoft\\EdgeWebView."); }

            // 5. Offline Pagefile Registry Check
            Report(68, "Auditando registro offline (Pagefile & Shell)...", "SYSTEM hive");
            var sysHive = Path.Combine(sys32, "config", "SYSTEM");
            if (File.Exists(sysHive))
            {
                var ld = await SystemProbeService.RunProcessAsync("reg.exe", $"load HKLM\\LUME_AUD_SYS \"{sysHive}\"", null, ct);
                if (ld.ExitCode == 0)
                {
                    hiveLoaded = true;
                    var q = await SystemProbeService.RunProcessAsync("reg.exe",
                        "query \"HKLM\\LUME_AUD_SYS\\ControlSet001\\Control\\Session Manager\\Memory Management\" /v PagingFiles", null, ct);
                    var pfLine = q.StdOut.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                        .FirstOrDefault(l => l.Contains("PagingFiles", StringComparison.OrdinalIgnoreCase))?.Trim() ?? "(não definido)";
                    if (pfLine.Contains("16384") || pfLine.Contains("32768"))
                    {
                        issues++;
                        sb.AppendLine($"❌ [5/7 Pagefile VHDX] Fixo em C: ({pfLine}) -> Causa o aviso 'O Windows criou um arquivo de paginação temporário'!");
                    }
                    else
                    {
                        sb.AppendLine($"✅ [5/7 Pagefile VHDX] OK ({pfLine}).");
                    }
                    await SystemProbeService.RunProcessAsync("reg.exe", "unload HKLM\\LUME_AUD_SYS", null, ct);
                    hiveLoaded = false;
                }
            }

            // 6. LumeStation Installation & Portable Data
            var lumeExe = Path.Combine(root, "LumeStation", "LumeStation.exe");
            var portFlag = Path.Combine(root, "LumeStation", "portable.flag");
            var dataDir = Path.Combine(root, "LumeStation", "Data");
            if (File.Exists(lumeExe))
            {
                var fvi = System.Diagnostics.FileVersionInfo.GetVersionInfo(lumeExe);
                sb.AppendLine($"✅ [6/7 LumeStation] v{fvi.FileVersion} instalado · portable.flag={(File.Exists(portFlag) ? "SIM" : "NÃO")} · Data={(Directory.Exists(dataDir) ? "SIM" : "NÃO")}.");
            }
            else
            {
                issues++;
                sb.AppendLine("❌ [6/7 LumeStation] LumeStation.exe não encontrado em C:\\LumeStation!");
            }

            // 7. Minidumps & Crash Logs
            Report(86, "Verificando crashes e minidumps...", "crash.log + Minidump");
            var mdDir = Path.Combine(root, "Windows", "Minidump");
            var dmps = Directory.Exists(mdDir) ? Directory.GetFiles(mdDir, "*.dmp") : Array.Empty<string>();
            var crashLog = Path.Combine(dataDir, "crash.log");
            bool hasCrashLog = File.Exists(crashLog) && new FileInfo(crashLog).Length > 0;
            if (dmps.Length == 0 && !hasCrashLog)
                sb.AppendLine("✅ [7/7 Estabilidade] Nenhum Minidump BSOD nem crash.log do LumeStation encontrado!");
            else
            {
                sb.AppendLine($"⚠️ [7/7 Estabilidade] Minidumps BSOD: {dmps.Length} · LumeStation crash.log: {(hasCrashLog ? "SIM" : "NÃO")}");
                if (hasCrashLog)
                {
                    var tail = File.ReadAllLines(crashLog).TakeLast(8);
                    foreach (var l in tail) sb.AppendLine($"    {l}");
                }
            }

            sb.AppendLine("══════════════════════════════════════════════════════════════");
            sb.AppendLine(issues == 0
                ? "🎉 TUDO 100% SAUDÁVEL! Seu LumeStation OS está pronto para rodar jogos!"
                : $"🔧 Encontrada(s) {issues} pendência(s) — clique no botão '🎮 Auto-Reparo Gaming (GPU + Vulkan + VC++ + DX + Pagefile)' acima para corrigir TUDO em 1 clique!");

            Report(100, issues == 0 ? "✅ Auditoria: Tudo 100% OK!" : $"⚠️ Auditoria: {issues} pendência(s) detectada(s)",
                issues == 0 ? "LumeStation OS pronto para jogar!" : "Use o botão de Auto-Reparo Gaming para corrigir em 1 clique.", running: false, done: true, ok: true);
            return (true, sb.ToString(), issues);
        }
        catch (Exception ex)
        {
            return (false, $"Erro na auditoria: {ex.Message}", 1);
        }
        finally
        {
            if (hiveLoaded)
                try { await SystemProbeService.RunProcessAsync("reg.exe", "unload HKLM\\LUME_AUD_SYS"); } catch { }
            try { await DetachVhdxAsync(vhdxPath); } catch { }
        }
    }

    /// <summary>
    /// 1-Click Gaming Stack Repair for an existing LumeStationOS.vhdx:
    /// 1) Injects ONLY physical GPU drivers (NVIDIA/AMD/Intel on PCI\VEN_ — ZERO network/NDIS/VPN drivers!)
    /// 2) Copies missing official Microsoft Visual C++ 2015-2022, DirectX Legacy &amp; Khronos Vulkan DLLs from host System32/SysWOW64
    /// 3) Fixes offline SYSTEM registry PagingFiles to system-managed (eliminates temporary pagefile popup!)
    /// 4) Runs post-repair health audit automatically.
    /// </summary>
    public async Task<(bool Ok, string Message)> InjectGpuDriverAndFixPagefileAsync(string vhdxPath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(vhdxPath) || !File.Exists(vhdxPath))
            return (false, "Arquivo LumeStationOS.vhdx não encontrado.");

        string? tempDrivers = null;
        bool hiveLoaded = false;
        try
        {
            Report(8, "Localizando driver físico da GPU (NVIDIA / AMD / Intel)", "Apenas vídeo físico direto do DriverStore — zero rede/NDIS/VPN!");
            tempDrivers = Path.Combine(Path.GetTempPath(), $"LumeOS_GPU_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDrivers);
            int keptGpu = StageHostPhysicalGpuDrivers(tempDrivers, Log);
            Log($"✅ {keptGpu} pacote(s) de driver de GPU física pronto(s) para injeção (zero drivers de rede/NDIS/antivírus/virtuais!).");

            Report(32, "Montando partição NTFS do LumeStationOS.vhdx", Path.GetFileName(vhdxPath));
            await DetachVhdxAsync(vhdxPath);
            var letter = await MountVhdxDataVolumeAsync(vhdxPath, readOnly: false, ct);
            if (string.IsNullOrWhiteSpace(letter) || !Directory.Exists($"{letter}:\\"))
                return (false, "Não foi possível montar a partição NTFS do VHDX.");
            Log($"✅ VHDX montado em {letter}:");

            if (keptGpu > 0)
            {
                // Copy GPU driver into VHDX:\LumeDrivers so live pnputil /install replaces Microsoft Basic Display Adapter on next boot!
                var vhdxDriversDst = Path.Combine($"{letter}:\\", "LumeDrivers");
                if (Directory.Exists(vhdxDriversDst)) try { Directory.Delete(vhdxDriversDst, true); } catch { }
                CopyDirectoryClean(tempDrivers, vhdxDriversDst, skipData: false);

                Report(42, "Injetando driver da GPU no LumeStation OS", "Instalando Vulkan, DirectX 12 e DLSS/FSR offline...");
                Log("Executando DISM /Add-Driver somente para GPU física...");
                var add = await SystemProbeService.RunProcessAsync("dism.exe",
                    $"/English /Image:{letter}:\\ /Add-Driver /Driver:\"{tempDrivers}\" /Recurse",
                    l => { if (l.Contains("Install", StringComparison.OrdinalIgnoreCase)) Log(l.Trim()); }, ct);
                Log(add.ExitCode == 0 ? "✅ Driver da GPU injetado no DriverStore do VHDX!" : $"⚠️ DISM retornou código {add.ExitCode} (verifique log acima).");
            }
            else
            {
                Log("⚠️ Nenhum driver OEM de GPU física encontrado na exportação — você pode instalar o driver NVIDIA/AMD pelo Windows Update dentro do LumeStation OS.");
            }

            // Download/cache official Microsoft Visual C++ 2015-2022 (x64 & x86) + DirectX Web Installer into VHDX!
            Report(58, "Preparando instaladores oficiais Microsoft (Visual C++ x64/x86 & DirectX)", "Garantindo 100% das DLLs de eFootball, Steam, Recomps e Emuladores...");
            await StageOfficialGamingRedistToVhdxAsync($"{letter}:\\", ct);

            // Copy missing official signed Gaming Runtimes (Visual C++ 2015-2022, DirectX Legacy, Vulkan loader) from Host PC
            Report(70, "Sincronizando DLLs Gaming (Visual C++, DirectX & Vulkan)", "Copiando DLLs oficiais ausentes para System32 e SysWOW64...");
            int copiedDlls = SyncMissingGamingRuntimeDlls($"{letter}:\\");
            Log($"✅ {copiedDlls} DLL(s) de runtime Gaming (VC++ / DirectX / Vulkan) adicionada(s) ao LumeStation OS!");

            // Schedule 1-time live pnputil GPU binding + official VC++/DirectX setup on NEXT boot of LumeStation OS!
            // Crucial for already-booted VHDX where Windows previously bound the RTX 4070 to BasicDisplay (5 FPS)!
            Report(78, "Agendando ativação automática da GPU & VC++/DirectX no próximo boot", "Substitui Microsoft Basic Display Adapter ao vivo na inicialização...");
            await ScheduleLiveGamingSetupOnNextBootAsync($"{letter}:\\", ct);

            // Fix offline SYSTEM hive PagingFiles so dynamic VHDX never shows the temporary pagefile popup!
            Report(82, "Corrigindo arquivo de paginação (Pagefile) no registro do VHDX", "Configurando gerenciamento automático sem alertas...");
            var sysHive = Path.Combine($"{letter}:\\", "Windows", "System32", "config", "SYSTEM");
            if (File.Exists(sysHive))
            {
                var ld = await SystemProbeService.RunProcessAsync("reg.exe", $"load HKLM\\LUME_VHDX_SYS \"{sysHive}\"", null, ct);
                if (ld.ExitCode == 0)
                {
                    hiveLoaded = true;
                    foreach (var cs in new[] { "ControlSet001", "ControlSet002" })
                    {
                        await SystemProbeService.RunProcessAsync("reg.exe",
                            $"add \"HKLM\\LUME_VHDX_SYS\\{cs}\\Control\\Session Manager\\Memory Management\" /v PagingFiles /t REG_MULTI_SZ /d \"?:\\pagefile.sys\" /f",
                            null, ct);
                    }
                    await SystemProbeService.RunProcessAsync("reg.exe", "unload HKLM\\LUME_VHDX_SYS", null, ct);
                    hiveLoaded = false;
                    Log("✅ Pagefile corrigido no registro offline do LumeStation OS!");
                }
            }

            Report(94, "Desmontando VHDX", "Finalizando...");
            await DetachVhdxAsync(vhdxPath);

            Report(100, "✅ Auto-Reparo Gaming concluído!", "GPU + Vulkan + VC++ + DirectX + Pagefile prontos no LumeStation OS!", running: false, done: true, ok: true, outPath: vhdxPath);
            return (true, $"✅ {keptGpu} pacote(s) de GPU física + {copiedDlls} DLL(s) VC++/DX/Vulkan + Pagefile corrigido! Reinicie no LumeStation OS e teste seus jogos!");
        }
        catch (Exception ex)
        {
            Log($"❌ ERRO: {ex.Message}");
            Report(0, "Erro no Auto-Reparo Gaming", ex.Message, running: false, done: true, ok: false);
            return (false, $"Erro: {ex.Message}");
        }
        finally
        {
            if (hiveLoaded)
                try { await SystemProbeService.RunProcessAsync("reg.exe", "unload HKLM\\LUME_VHDX_SYS"); } catch { }
            try { await DetachVhdxAsync(vhdxPath); } catch { }
            if (!string.IsNullOrWhiteSpace(tempDrivers) && Directory.Exists(tempDrivers))
                try { Directory.Delete(tempDrivers, true); } catch { }
        }
    }

    private async Task StageOfficialGamingRedistToVhdxAsync(string vhdxRoot, CancellationToken ct)
    {
        var cacheDir = Path.Combine(SystemProbeService.DataDir, "redist");
        var dstDir = Path.Combine(vhdxRoot, "LumeStation", "OS", "redist");
        Directory.CreateDirectory(cacheDir);
        Directory.CreateDirectory(dstDir);

        var files = new (string Name, string Url)[]
        {
            ("vc_redist.x64.exe", "https://aka.ms/vs/17/release/vc_redist.x64.exe"),
            ("vc_redist.x86.exe", "https://aka.ms/vs/17/release/vc_redist.x86.exe"),
            ("dxwebsetup.exe", "https://download.microsoft.com/download/1/7/1/1718CCC4-6315-4D8E-9543-8E28A4E18C4C/dxwebsetup.exe")
        };

        foreach (var (name, url) in files)
        {
            try
            {
                var cached = Path.Combine(cacheDir, name);
                if (!File.Exists(cached) || new FileInfo(cached).Length < 50_000)
                {
                    Log($"⬇ Baixando instalador oficial Microsoft: {name}...");
                    var bytes = await Http.GetByteArrayAsync(url, ct);
                    await File.WriteAllBytesAsync(cached, bytes, ct);
                }
                File.Copy(cached, Path.Combine(dstDir, name), overwrite: true);
                Log($"✅ {name} pronto em C:\\LumeStation\\OS\\redist\\");
            }
            catch (Exception ex)
            {
                Log($"⚠️ Não foi possível baixar {name}: {ex.Message}");
            }
        }
    }

    private async Task ScheduleLiveGamingSetupOnNextBootAsync(string vhdxRoot, CancellationToken ct)
    {
        var osDir = Path.Combine(vhdxRoot, "LumeStation", "OS");
        Directory.CreateDirectory(osDir);

        await File.WriteAllTextAsync(Path.Combine(osDir, "Install-Gaming-Essentials.ps1"),
            PayloadGeneratorService.GenerateInstallGamingEssentialsPs1(), new UTF8Encoding(false), ct);
        await File.WriteAllTextAsync(Path.Combine(osDir, "LumeOS-ShellBoot.cmd"),
            PayloadGeneratorService.GenerateShellBootWrapperCmd(), Encoding.ASCII, ct);
        await File.WriteAllTextAsync(Path.Combine(osDir, "pending-gaming-setup.flag"),
            DateTime.Now.ToString("O"), Encoding.ASCII, ct);

        // Find user profile NTUSER.DAT (e.g., Users\LumeGamer\NTUSER.DAT) and point Winlogon\Shell to our 1-time wrapper
        // (once Install-Gaming-Essentials.ps1 finishes activating the GPU + installing VC++/DirectX, it restores Shell to LumeStation.exe!)
        var usersDir = Path.Combine(vhdxRoot, "Users");
        if (!Directory.Exists(usersDir)) return;

        var skipUsers = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Public", "Default", "Default User", "All Users", "defaultuser0" };
        foreach (var uDir in Directory.GetDirectories(usersDir))
        {
            var uName = Path.GetFileName(uDir);
            if (skipUsers.Contains(uName)) continue;
            var ntUser = Path.Combine(uDir, "NTUSER.DAT");
            if (!File.Exists(ntUser)) continue;

            var ld = await SystemProbeService.RunProcessAsync("reg.exe", $"load HKLM\\LUME_VHDX_USR \"{ntUser}\"", null, ct);
            if (ld.ExitCode == 0)
            {
                try
                {
                    await SystemProbeService.RunProcessAsync("reg.exe",
                        "add \"HKLM\\LUME_VHDX_USR\\Software\\Microsoft\\Windows NT\\CurrentVersion\\Winlogon\" /v Shell /t REG_SZ /d \"C:\\LumeStation\\OS\\LumeOS-ShellBoot.cmd\" /f",
                        null, ct);
                    Log($"✅ Ativação ao vivo (GPU PnP + VC++ x64/x86 + DirectX) agendada para o próximo boot do usuário '{uName}'!");
                }
                finally
                {
                    await SystemProbeService.RunProcessAsync("reg.exe", "unload HKLM\\LUME_VHDX_USR", null, CancellationToken.None);
                }
            }
        }
    }

    private static int SyncMissingGamingRuntimeDlls(string vhdxRoot)
    {
        string[] dllNames =
        {
            // Visual C++ 2015-2022 Redistributable
            "vcruntime140.dll", "vcruntime140_1.dll", "msvcp140.dll", "msvcp140_1.dll", "msvcp140_2.dll",
            "msvcp140_atomic_wait.dll", "msvcp140_codecvt_ids.dll", "concrt140.dll", "vcomp140.dll", "vccorlib140.dll",
            // Visual C++ 2013 / 2012 / 2010 (classic games & emulators)
            "msvcr120.dll", "msvcp120.dll", "msvcr110.dll", "msvcp110.dll", "msvcr100.dll", "msvcp100.dll",
            // DirectX 9 / 10 / 11 Legacy & XInput / XAudio
            "d3dx9_43.dll", "d3dx9_42.dll", "d3dx10_43.dll", "d3dx11_43.dll", "d3dcompiler_43.dll", "d3dcompiler_47.dll",
            "xinput1_3.dll", "xinput1_4.dll", "x3daudio1_7.dll", "xapofx1_5.dll", "xaudio2_7.dll",
            // Khronos Vulkan Loader
            "vulkan-1.dll"
        };

        int copied = 0;
        var hostWin = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        foreach (var sub in new[] { "System32", "SysWOW64" })
        {
            var srcDir = Path.Combine(hostWin, sub);
            var dstDir = Path.Combine(vhdxRoot, "Windows", sub);
            if (!Directory.Exists(srcDir) || !Directory.Exists(dstDir)) continue;

            foreach (var dll in dllNames)
            {
                try
                {
                    var src = Path.Combine(srcDir, dll);
                    var dst = Path.Combine(dstDir, dll);
                    if (File.Exists(src) && !File.Exists(dst))
                    {
                        File.Copy(src, dst, overwrite: false);
                        copied++;
                    }
                }
                catch { }
            }
        }
        return copied;
    }

    /// <summary>
    /// Copies ONLY verified physical GPU driver packages (NVIDIA nv_disp*, AMD u0*/amd*, Intel iigd*)
    /// directly from C:\Windows\System32\DriverStore\FileRepository\ into destinationDir.
    /// 10x faster than exporting all host drivers and 100% immune to false-blocking NVIDIA's INF text
    /// or leaking SudoMaker/Parsec/Kaspersky drivers!
    /// </summary>
    public static int StageHostPhysicalGpuDrivers(string destinationDir, Action<string>? log = null)
    {
        Directory.CreateDirectory(destinationDir);
        var repo = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "DriverStore", "FileRepository");
        if (!Directory.Exists(repo)) return 0;

        string[] blockedDir = { "parsec", "sudomaker", "sudovda", "iddsample", "spacedesk", "vmware", "vbox", "basicdisplay" };
        int staged = 0;

        try
        {
            // Inspect candidate Display driver folders (newest first so we pick the latest active NVIDIA/AMD/Intel package)
            var candidates = Directory.GetDirectories(repo)
                .Where(d =>
                {
                    var name = Path.GetFileName(d).ToLowerInvariant();
                    if (blockedDir.Any(b => name.Contains(b))) return false;
                    return name.StartsWith("nv_disp") || name.StartsWith("nvlt") || name.StartsWith("nvdm") ||
                           name.StartsWith("u0") || name.StartsWith("c0") || name.StartsWith("amd") ||
                           name.StartsWith("iigd") || name.StartsWith("igdlh");
                })
                .OrderByDescending(Directory.GetLastWriteTimeUtc)
                .ToList();

            var seenVendors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var srcDir in candidates)
            {
                var inf = Directory.GetFiles(srcDir, "*.inf").FirstOrDefault();
                if (inf == null) continue;

                // Read first 16 KB for Class/Provider + check for real PCI GPU vendor ID
                string head;
                using (var sr = new StreamReader(inf))
                {
                    var buf = new char[16384];
                    int n = sr.Read(buf, 0, buf.Length);
                    head = new string(buf, 0, n);
                }

                var mClass = Regex.Match(head, @"^\s*Class\s*=\s*([^\r\n;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase);
                var cls = mClass.Success ? mClass.Groups[1].Value.Trim().Trim('"') : "";
                if (!cls.Equals("Display", StringComparison.OrdinalIgnoreCase)) continue;

                var fullText = File.ReadAllText(inf);
                string vendor = "";
                if (fullText.Contains("PCI\\VEN_10DE", StringComparison.OrdinalIgnoreCase)) vendor = "NVIDIA";
                else if (fullText.Contains("PCI\\VEN_1002", StringComparison.OrdinalIgnoreCase)) vendor = "AMD";
                else if (fullText.Contains("PCI\\VEN_8086", StringComparison.OrdinalIgnoreCase)) vendor = "Intel";
                if (string.IsNullOrWhiteSpace(vendor)) continue;

                // Only stage the newest package per GPU vendor (avoids bloated older versions)
                if (!seenVendors.Add(vendor)) continue;

                var folderName = Path.GetFileName(srcDir);
                log?.Invoke($"🎮 GPU física detectada no DriverStore ({vendor}): {folderName}");
                CopyDirectoryClean(srcDir, Path.Combine(destinationDir, folderName), skipData: false);
                staged++;

                // For NVIDIA, also stage HDMI Audio driver (nvhda.inf_*) so TV/Monitor HDMI audio works out of the box!
                if (vendor == "NVIDIA")
                {
                    var nvHda = Directory.GetDirectories(repo, "nvhda.inf_amd64_*")
                        .OrderByDescending(Directory.GetLastWriteTimeUtc)
                        .FirstOrDefault();
                    if (nvHda != null)
                    {
                        var hdaName = Path.GetFileName(nvHda);
                        log?.Invoke($"🔊 Áudio HDMI NVIDIA detectado: {hdaName}");
                        CopyDirectoryClean(nvHda, Path.Combine(destinationDir, hdaName), skipData: false);
                        staged++;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            log?.Invoke($"⚠️ Aviso ao copiar driver da GPU: {ex.Message}");
        }
        return staged;
    }

    public static int KeepOnlyPhysicalGpuDrivers(string driversRoot)
    {
        // Only block known virtual display folder/provider names — NEVER block the word "virtual" inside NVIDIA INF body!
        string[] blockedProvider = { "parsec", "sudomaker", "sudovda", "iddsample", "spacedesk", "vmware", "vbox", "basicdisplay" };
        int kept = 0;
        try
        {
            foreach (var sub in Directory.GetDirectories(driversRoot))
            {
                bool keep = false;
                var dirName = Path.GetFileName(sub).ToLowerInvariant();
                if (!blockedProvider.Any(b => dirName.Contains(b, StringComparison.OrdinalIgnoreCase)))
                {
                    var inf = Directory.GetFiles(sub, "*.inf").FirstOrDefault();
                    if (inf != null)
                    {
                        var text = File.ReadAllText(inf);
                        var header = text.Length > 4096 ? text[..4096] : text;
                        var mClass = Regex.Match(header, @"^\s*Class\s*=\s*([^\r\n;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase);
                        var cls = mClass.Success ? mClass.Groups[1].Value.Trim().Trim('"') : "";
                        bool isDisplay = cls.Equals("Display", StringComparison.OrdinalIgnoreCase);
                        bool isRealGpuVendor =
                            text.Contains("PCI\\VEN_10DE", StringComparison.OrdinalIgnoreCase) ||
                            text.Contains("PCI\\VEN_1002", StringComparison.OrdinalIgnoreCase) ||
                            text.Contains("PCI\\VEN_8086", StringComparison.OrdinalIgnoreCase);
                        bool hasBlocked = blockedProvider.Any(b => header.Contains(b, StringComparison.OrdinalIgnoreCase));
                        if (isDisplay && isRealGpuVendor && !hasBlocked)
                            keep = true;
                    }
                }

                if (keep) kept++;
                else { try { Directory.Delete(sub, true); } catch { } }
            }
        }
        catch { }
        return kept;
    }

    public async Task<(bool Ok, string Message)> UninstallLumeStationOsAsync(string bcdId, string vhdxPath, bool deleteVhdx)
    {
        var msgs = new List<string>();
        if (!string.IsNullOrWhiteSpace(bcdId))
        {
            var del = await _bcd.DeleteEntryAsync(bcdId);
            msgs.Add(del.Message);
            if (!del.Ok) return (false, del.Message);
        }
        if (deleteVhdx && !string.IsNullOrWhiteSpace(vhdxPath) && File.Exists(vhdxPath))
        {
            await DetachVhdxAsync(vhdxPath);
            try
            {
                File.Delete(vhdxPath);
                msgs.Add($"Arquivo {vhdxPath} removido e espaço liberado no SSD!");
            }
            catch (Exception ex)
            {
                msgs.Add($"Entrada de boot removida, mas não foi possível apagar o VHDX agora ({ex.Message}).");
            }
        }
        return (true, string.Join(" ", msgs));
    }

    public async Task<string> ResolveLumeStationPayloadAsync(LumeOsBuildOptions opt, CancellationToken ct)
    {
        if (!opt.DownloadLatestLumeStation && !string.IsNullOrWhiteSpace(opt.LumeStationSourceDir) &&
            File.Exists(Path.Combine(opt.LumeStationSourceDir, "LumeStation.exe")))
        {
            return opt.LumeStationSourceDir;
        }

        // Download latest Portable ZIP from official GitHub Release
        Log("Consultando última Release do LumeStation no GitHub (Pegazuswarri0R/LumeStation)...");
        using var resp = await Http.GetAsync("https://api.github.com/repos/Pegazuswarri0R/LumeStation/releases/latest", ct);
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        string? zipUrl = null;
        if (doc.RootElement.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in assets.EnumerateArray())
            {
                var name = a.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                if (name.Contains("Portable", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    zipUrl = a.TryGetProperty("browser_download_url", out var uEl) ? uEl.GetString() : null;
                    break;
                }
            }
        }
        if (string.IsNullOrWhiteSpace(zipUrl))
            throw new InvalidOperationException("Não foi encontrado pacote Portable .zip na última release do GitHub.");

        var workDir = Path.Combine(Path.GetTempPath(), $"LumeStation_DL_{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);
        var zipPath = Path.Combine(workDir, "LumeStation-Portable.zip");
        var extractDir = Path.Combine(workDir, "extracted");

        Log($"Baixando {zipUrl} ...");
        var bytes = await Http.GetByteArrayAsync(zipUrl, ct);
        await File.WriteAllBytesAsync(zipPath, bytes, ct);
        ZipFile.ExtractToDirectory(zipPath, extractDir, overwriteFiles: true);
        return extractDir;
    }

    public static async Task<string> MountIsoAsync(string isoPath, CancellationToken ct)
    {
        var esc = isoPath.Replace("'", "''");
        var ps = $"$img = Get-DiskImage -ImagePath '{esc}' -ErrorAction SilentlyContinue; if (-not $img -or -not $img.Attached) {{ $img = Mount-DiskImage -ImagePath '{esc}' -PassThru; Start-Sleep -Milliseconds 600 }}; ($img | Get-Volume).DriveLetter";
        var res = await SystemProbeService.RunProcessAsync("powershell.exe", $"-NoProfile -Command \"{ps}\"", null, ct);
        var letter = res.StdOut.Trim().Split(new[] { '\r', '\n', ' ' }, StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "";
        return letter.Length == 1 && char.IsLetter(letter[0]) ? letter.ToUpperInvariant() : "";
    }

    public static async Task DismountIsoAsync(string isoPath)
    {
        var esc = isoPath.Replace("'", "''");
        await SystemProbeService.RunProcessAsync("powershell.exe", $"-NoProfile -Command \"Dismount-DiskImage -ImagePath '{esc}' -ErrorAction SilentlyContinue\"");
    }

    private static async Task DetachVhdxAsync(string vhdxPath)
    {
        var script = $"select vdisk file=\"{vhdxPath}\"\ndetach vdisk\nexit";
        await RunDiskpartScriptAsync(script, CancellationToken.None);
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunDiskpartScriptAsync(string script, CancellationToken ct)
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"lume_dp_{Guid.NewGuid():N}.txt");
        try
        {
            await File.WriteAllTextAsync(tmp, script, Encoding.ASCII, ct);
            return await SystemProbeService.RunProcessAsync("diskpart.exe", $"/s \"{tmp}\"", null, ct);
        }
        finally
        {
            try { File.Delete(tmp); } catch { }
        }
    }

    public static string FindFreeDriveLetter()
    {
        var used = new HashSet<char>(DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])));
        foreach (var ch in new[] { 'L', 'M', 'N', 'O', 'P', 'Q', 'R', 'S', 'T', 'U', 'V', 'W', 'X', 'Y', 'Z' })
        {
            if (!used.Contains(ch)) return ch.ToString();
        }
        return "";
    }

    public static void CopyDirectoryClean(string sourceDir, string destDir, bool skipData)
    {
        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.GetFiles(sourceDir))
        {
            var name = Path.GetFileName(file);
            if (skipData && (name.Equals("portable.flag", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase)))
                continue;
            File.Copy(file, Path.Combine(destDir, name), overwrite: true);
        }
        foreach (var sub in Directory.GetDirectories(sourceDir))
        {
            var name = Path.GetFileName(sub);
            if (skipData && name.Equals("Data", StringComparison.OrdinalIgnoreCase))
                continue;
            CopyDirectoryClean(sub, Path.Combine(destDir, name), skipData);
        }
    }
}
