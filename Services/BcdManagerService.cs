using System.Text.RegularExpressions;

namespace LumeStationOSBuilder.Services;

public sealed class BcdOsEntryDto
{
    public string Identifier { get; set; } = "";
    public string Description { get; set; } = "";
    public string Device { get; set; } = "";
    public string Path { get; set; } = "";
    public bool IsCurrent { get; set; }
    public bool IsDefault { get; set; }
    public bool IsVhdx { get; set; }
    public bool IsLumeStationOs { get; set; }
}

public sealed class BcdStatusDto
{
    public bool Ok { get; set; }
    public string DefaultId { get; set; } = "";
    public int TimeoutSeconds { get; set; } = 10;
    public bool GraphicalMenu { get; set; } = true;
    public List<BcdOsEntryDto> Entries { get; set; } = new();
    public List<string> BackupFiles { get; set; } = new();
    public string Error { get; set; } = "";
}

public sealed class BcdManagerService
{
    private static string BackupDir
    {
        get
        {
            var dir = Path.Combine(SystemProbeService.DataDir, "bcd-backups");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public async Task<BcdStatusDto> GetStatusAsync()
    {
        var dto = new BcdStatusDto();
        try
        {
            var mgr = await SystemProbeService.RunProcessAsync("bcdedit.exe", "/enum {bootmgr}");
            var os = await SystemProbeService.RunProcessAsync("bcdedit.exe", "/enum osloader");
            if (os.ExitCode != 0)
            {
                dto.Ok = false;
                dto.Error = "Não foi possível ler o BCD (execute como Administrador).";
                return dto;
            }

            // Parse {bootmgr} default & timeout (works in PT-BR & EN-US!)
            foreach (var raw in mgr.StdOut.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var line = raw.Trim();
                var mDef = Regex.Match(line, @"^(?:default|padr\S+)\s+(\{[^\}]+\})", RegexOptions.IgnoreCase);
                if (mDef.Success) dto.DefaultId = mDef.Groups[1].Value.Trim();

                var mTime = Regex.Match(line, @"^(?:timeout|tempo limite)\s+(\d+)", RegexOptions.IgnoreCase);
                if (mTime.Success && int.TryParse(mTime.Groups[1].Value, out var t))
                    dto.TimeoutSeconds = t;
            }

            // Parse osloader blocks
            BcdOsEntryDto? cur = null;
            bool anyLegacy = false;
            foreach (var raw in os.StdOut.Split(new[] { '\r', '\n' }))
            {
                var line = raw.Trim();
                if (line.StartsWith("---"))
                {
                    if (cur != null && !string.IsNullOrWhiteSpace(cur.Identifier))
                        dto.Entries.Add(cur);
                    cur = new BcdOsEntryDto();
                    continue;
                }
                if (cur == null || string.IsNullOrWhiteSpace(line)) continue;

                var parts = Regex.Split(line, @"\s{2,}");
                if (parts.Length < 2) continue;
                var key = parts[0].Trim().ToLowerInvariant();
                var val = string.Join(" ", parts.Skip(1)).Trim();

                if (key is "identifier" or "identificador")
                {
                    cur.Identifier = val;
                    cur.IsCurrent = val.Equals("{current}", StringComparison.OrdinalIgnoreCase);
                }
                else if (key == "description" || key.StartsWith("descri", StringComparison.OrdinalIgnoreCase))
                {
                    // Clean OEM CP850 non-breaking space (0xFF -> 'ÿ' in Latin-1) so "Windows 11" renders cleanly
                    cur.Description = Regex.Replace(val, @"[\u00A0\u00FF]", " ");
                }
                else if (key is "device" or "dispositivo")
                {
                    cur.Device = val;
                    cur.IsVhdx = val.Contains("vhd=", StringComparison.OrdinalIgnoreCase) ||
                                 val.Contains(".vhdx", StringComparison.OrdinalIgnoreCase);
                }
                else if (key is "path" or "caminho")
                {
                    cur.Path = val;
                }
                else if (key == "bootmenupolicy" && val.Equals("Legacy", StringComparison.OrdinalIgnoreCase))
                {
                    anyLegacy = true;
                }
            }
            if (cur != null && !string.IsNullOrWhiteSpace(cur.Identifier))
                dto.Entries.Add(cur);

            foreach (var e in dto.Entries)
            {
                e.IsDefault = !string.IsNullOrWhiteSpace(dto.DefaultId) &&
                              (e.Identifier.Equals(dto.DefaultId, StringComparison.OrdinalIgnoreCase) ||
                               (dto.DefaultId.Equals("{current}", StringComparison.OrdinalIgnoreCase) && e.IsCurrent));
                e.IsLumeStationOs = e.Description.Contains("LumeStation", StringComparison.OrdinalIgnoreCase) ||
                                    e.Device.Contains("LumeStationOS.vhdx", StringComparison.OrdinalIgnoreCase);
            }

            dto.GraphicalMenu = !anyLegacy;
            dto.BackupFiles = Directory.GetFiles(BackupDir, "*.bcd")
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .Take(10)
                .ToList();
            dto.Ok = true;
        }
        catch (Exception ex)
        {
            dto.Ok = false;
            dto.Error = ex.Message;
        }
        return dto;
    }

    public async Task<(bool Ok, string BackupPath, string Message)> CreateBackupAsync(string label = "auto")
    {
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var file = Path.Combine(BackupDir, $"bcd-{label}-{stamp}.bcd");
        var res = await SystemProbeService.RunProcessAsync("bcdedit.exe", $"/export \"{file}\"");
        return res.ExitCode == 0 && File.Exists(file)
            ? (true, file, $"Backup do BCD salvo em {file}")
            : (false, "", $"Falha ao criar backup do BCD: {res.StdOut} {res.StdErr}".Trim());
    }

    public async Task<(bool Ok, string Message)> RestoreBackupAsync(string backupPath)
    {
        if (string.IsNullOrWhiteSpace(backupPath) || !File.Exists(backupPath))
            return (false, "Arquivo de backup do BCD não encontrado.");
        var res = await SystemProbeService.RunProcessAsync("bcdedit.exe", $"/import \"{backupPath}\"");
        return res.ExitCode == 0
            ? (true, "BCD restaurado com sucesso!")
            : (false, $"Erro ao restaurar BCD: {res.StdOut} {res.StdErr}".Trim());
    }

    public async Task<(bool Ok, string Message)> SetDefaultAsync(string identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier)) return (false, "Identificador inválido.");
        var res = await SystemProbeService.RunProcessAsync("bcdedit.exe", $"/default {identifier}");
        return res.ExitCode == 0
            ? (true, "Sistema operacional padrão atualizado!")
            : (false, $"Erro ao definir padrão: {res.StdOut} {res.StdErr}".Trim());
    }

    public async Task<(bool Ok, string Message)> SetTimeoutAsync(int seconds)
    {
        seconds = Math.Clamp(seconds, 3, 60);
        var res = await SystemProbeService.RunProcessAsync("bcdedit.exe", $"/timeout {seconds}");
        return res.ExitCode == 0
            ? (true, $"Tempo do menu de boot ajustado para {seconds} segundos.")
            : (false, $"Erro ao ajustar timeout: {res.StdOut} {res.StdErr}".Trim());
    }

    public async Task<(bool Ok, string Message)> SetBootMenuPolicyAsync(bool graphical)
    {
        var policy = graphical ? "Standard" : "Legacy";
        var res = await SystemProbeService.RunProcessAsync("bcdedit.exe", $"/set {{current}} bootmenupolicy {policy}");
        return res.ExitCode == 0
            ? (true, graphical ? "Menu de boot gráfico moderno ativado." : "Menu de boot clássico (rápido, tela preta) ativado.")
            : (false, $"Erro ao alterar estilo do menu: {res.StdOut} {res.StdErr}".Trim());
    }

    public async Task<(bool Ok, string Message)> RebootOnceIntoAsync(string identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier)) return (false, "Entrada inválida.");
        var res = await SystemProbeService.RunProcessAsync("bcdedit.exe", $"/bootsequence {identifier}");
        if (res.ExitCode != 0)
            return (false, $"Erro ao agendar boot único: {res.StdOut} {res.StdErr}".Trim());

        await SystemProbeService.RunProcessAsync("shutdown.exe", "/r /t 2 /c \"Reiniciando direto no LumeStation OS...\"");
        return (true, "Reiniciando o PC direto no LumeStation OS (sessão única; no próximo boot volta ao padrão)!");
    }

    public async Task<(bool Ok, string Message)> DeleteEntryAsync(string identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier) || identifier.Equals("{current}", StringComparison.OrdinalIgnoreCase))
            return (false, "Não é permitido excluir o Windows que está em execução agora.");

        await CreateBackupAsync("before-delete");
        var res = await SystemProbeService.RunProcessAsync("bcdedit.exe", $"/delete {identifier}");
        return res.ExitCode == 0
            ? (true, "Entrada removida do menu de boot com segurança!")
            : (false, $"Erro ao remover entrada: {res.StdOut} {res.StdErr}".Trim());
    }
}
