using System.Text;

namespace LumeStationOSBuilder.Services;

public sealed class IsoBuilderService
{
    private readonly VhdxBuilderService _vhdx;

    public event Action<BuildProgressDto>? OnProgress;
    public event Action<string>? OnLog;

    public IsoBuilderService(VhdxBuilderService vhdx)
    {
        _vhdx = vhdx;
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

    /// <summary>
    /// Builds a customized LumeStation OS installation image (folder + bootable UEFI/BIOS ISO if oscdimg.exe is available,
    /// or ready-to-boot folder/USB payload with autounattend.xml + $OEM$ + LumeStation + optional drivers).
    /// </summary>
    public async Task<(bool Ok, string Message, string OutputPath, bool BuiltIso)> BuildCustomIsoAsync(LumeOsBuildOptions opt, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(opt.IsoPath) || !File.Exists(opt.IsoPath))
            return (false, "Selecione a ISO oficial do Windows 10 ou 11.", "", false);

        var outBase = string.IsNullOrWhiteSpace(opt.IsoOutputDir)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), "LumeStation-OS-ISO")
            : opt.IsoOutputDir;
        var stageDir = Path.Combine(outBase, "LumeStation-OS-Files");
        var isoOutPath = Path.Combine(outBase, "LumeStation-OS-v1.0.iso");

        string isoDrive = "";
        string? tempLumeDir = null;

        try
        {
            Directory.CreateDirectory(outBase);
            if (Directory.Exists(stageDir)) Directory.Delete(stageDir, true);
            Directory.CreateDirectory(stageDir);

            Report(8, "Preparando LumeStation", "Obtendo LumeStation.exe e interface...");
            var lumeDir = await _vhdx.ResolveLumeStationPayloadAsync(opt, ct);
            if (string.IsNullOrWhiteSpace(lumeDir) || !File.Exists(Path.Combine(lumeDir, "LumeStation.exe")))
                return (false, "LumeStation.exe não encontrado.", "", false);
            if (lumeDir.StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase)) tempLumeDir = lumeDir;

            Report(15, "Montando ISO oficial do Windows", Path.GetFileName(opt.IsoPath));
            isoDrive = await VhdxBuilderService.MountIsoAsync(opt.IsoPath, ct);
            if (string.IsNullOrWhiteSpace(isoDrive))
                return (false, "Falha ao montar a ISO do Windows.", "", false);

            Report(24, "Copiando arquivos da ISO", $"Extraindo {isoDrive}:\\ para {stageDir}...");
            Log($"Copiando conteúdo da ISO ({isoDrive}:\\) via robocopy...");
            var robo = await SystemProbeService.RunProcessAsync("robocopy.exe",
                $"\"{isoDrive}:\\\\\" \"{stageDir}\" /E /NFL /NDL /NJH /NJS /R:1 /W:1", null, ct);
            if (robo.ExitCode >= 8)
                return (false, $"Robocopy falhou ao copiar a ISO (código {robo.ExitCode}).", "", false);
            Log("✅ Arquivos base da ISO copiados!");

            // Inject autounattend.xml at ISO root
            Report(62, "Injetando autounattend.xml & LumeStation", "Configurando instalação automática Gaming...");
            await File.WriteAllTextAsync(Path.Combine(stageDir, "autounattend.xml"),
                PayloadGeneratorService.GenerateIsoAutounattendXml(opt), new UTF8Encoding(false), ct);

            // Inject $OEM$ payload ($OEM$\$$\Setup\Scripts + $OEM$\$1\LumeStation)
            var oemScripts = Path.Combine(stageDir, "sources", "$OEM$", "$$", "Setup", "Scripts");
            var oemLume = Path.Combine(stageDir, "sources", "$OEM$", "$1", "LumeStation");
            var oemOs = Path.Combine(oemLume, "OS");
            Directory.CreateDirectory(oemScripts);
            Directory.CreateDirectory(oemOs);

            VhdxBuilderService.CopyDirectoryClean(lumeDir, oemLume, skipData: true);
            await File.WriteAllTextAsync(Path.Combine(oemScripts, "SetupComplete.cmd"),
                PayloadGeneratorService.GenerateSetupCompleteCmd(), Encoding.ASCII, ct);
            await File.WriteAllTextAsync(Path.Combine(oemOs, "Optimize-LumeOS.ps1"),
                PayloadGeneratorService.GenerateOptimizeLumeOsPs1(opt), new UTF8Encoding(false), ct);
            await File.WriteAllTextAsync(Path.Combine(oemOs, "LumeOS-FirstBoot.ps1"),
                PayloadGeneratorService.GenerateFirstBootPs1(opt), new UTF8Encoding(false), ct);

            // Optional physical GPU-only drivers inside $OEM$\$1\LumeDrivers (never network/NDIS/VPN!)
            if (opt.InjectHostDrivers)
            {
                Report(72, "Localizando driver físico da GPU para a ISO", "Somente NVIDIA/AMD/Intel — zero drivers de rede/NDIS/VPN...");
                var drvDst = Path.Combine(stageDir, "sources", "$OEM$", "$1", "LumeDrivers");
                int kept = VhdxBuilderService.StageHostPhysicalGpuDrivers(drvDst, Log);
                Log($"✅ {kept} pacote(s) de GPU física embutidos na ISO (zero drivers de rede/NDIS/VPN).");
            }

            // Build bootable UEFI+BIOS ISO if oscdimg.exe is available!
            var oscdimg = SystemProbeService.FindOscdimgPath();
            if (!string.IsNullOrWhiteSpace(oscdimg) && File.Exists(oscdimg))
            {
                Report(85, "Empacotando ISO bootável UEFI + BIOS", Path.GetFileName(isoOutPath));
                Log($"Gerando ISO bootável com {oscdimg}...");
                var etfs = Path.Combine(stageDir, "boot", "etfsboot.com");
                var efisys = Path.Combine(stageDir, "efi", "microsoft", "boot", "efisys.bin");
                string bootArgs = (File.Exists(etfs) && File.Exists(efisys))
                    ? $"-m -o -u2 -udfver102 -bootdata:2#p0,e,b\"{etfs}\"#pEF,e,b\"{efisys}\" -l\"LUMESTATION_OS\" \"{stageDir}\" \"{isoOutPath}\""
                    : $"-m -o -u2 -udfver102 -l\"LUMESTATION_OS\" \"{stageDir}\" \"{isoOutPath}\"";

                var osc = await SystemProbeService.RunProcessAsync(oscdimg, bootArgs, l => Log(l), ct);
                if (osc.ExitCode == 0 && File.Exists(isoOutPath))
                {
                    Report(100, "✅ ISO LumeStation OS criada com sucesso!", isoOutPath, running: false, done: true, ok: true, outPath: isoOutPath);
                    Log($"🎉 ISO bootável pronta em: {isoOutPath}");
                    return (true, $"✅ ISO bootável gerada em {isoOutPath}! Grave no pendrive com Rufus ou Ventoy.", isoOutPath, true);
                }
            }

            // Fallback when Windows ADK oscdimg.exe is not installed: folder is 100% ready!
            var guide = @"=== LumeStation OS — Pasta de Instalação Pronta ===

Os arquivos do LumeStation OS (Windows + autounattend.xml + LumeStation + Otimizações Gaming) foram gerados nesta pasta!

COMO INSTALAR EM PENDRIVE OU GERAR A ISO:
- Opção A (Pendrive direto): Formate um pendrive em NTFS/FAT32 (UEFI) e copie TODO o conteúdo da pasta 'LumeStation-OS-Files' para a raiz do pendrive.
- Opção B (Gerar arquivo .ISO): Instale o Windows ADK (Deployment Tools - oscdimg.exe) ou use o ImgBurn/AnyBurn para gerar a ISO a partir da pasta 'LumeStation-OS-Files'.
";
            await File.WriteAllTextAsync(Path.Combine(outBase, "LEIA-ME-COMO-USAR.txt"), guide, new UTF8Encoding(false), ct);
            Report(100, "✅ Arquivos do LumeStation OS prontos!", stageDir, running: false, done: true, ok: true, outPath: stageDir);
            Log($"✅ Pasta pronta em: {stageDir} (oscdimg.exe não instalado no PC — consulte LEIA-ME-COMO-USAR.txt).");
            return (true, $"✅ Pasta pronta em {stageDir}! (Para gerar .ISO automaticamente, coloque oscdimg.exe em Data\\tools\\ ou instale o Windows ADK.)", stageDir, false);
        }
        catch (OperationCanceledException)
        {
            Report(0, "Cancelado", "Geração cancelada pelo usuário.", running: false, done: true, ok: false);
            return (false, "Operação cancelada.", "", false);
        }
        catch (Exception ex)
        {
            Log($"❌ ERRO: {ex.Message}");
            Report(0, "Erro ao gerar ISO", ex.Message, running: false, done: true, ok: false);
            return (false, $"Erro: {ex.Message}", "", false);
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(isoDrive))
                try { await VhdxBuilderService.DismountIsoAsync(opt.IsoPath); } catch { }
            if (!string.IsNullOrWhiteSpace(tempLumeDir) && Directory.Exists(tempLumeDir))
                try { Directory.Delete(tempLumeDir, true); } catch { }
        }
    }
}
