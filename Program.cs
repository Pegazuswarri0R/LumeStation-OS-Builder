using System.Diagnostics;
using System.Text.Json;
using LumeStationOSBuilder.Services;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace LumeStationOSBuilder;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();
        Application.Run(new BuilderMainForm());
    }
}

public sealed class BuilderMainForm : Form
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly WebView2 _web = new();
    private readonly BcdManagerService _bcd = new();
    private readonly VhdxBuilderService _vhdx;
    private readonly IsoBuilderService _iso;
    private CancellationTokenSource? _activeCts;

    public BuilderMainForm()
    {
        _vhdx = new VhdxBuilderService(_bcd);
        _iso = new IsoBuilderService(_vhdx);

        Text = "LumeStation OS Builder v1.0.1 — Dual Boot Gaming & ISO Creator";
        Width = 1180;
        Height = 820;
        MinimumSize = new Size(960, 680);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(10, 14, 24);

        var icoPath = Path.Combine(AppContext.BaseDirectory, "assets", "lume.ico");
        if (File.Exists(icoPath))
        {
            try { Icon = new Icon(icoPath); } catch { }
        }

        _web.Dock = DockStyle.Fill;
        _web.DefaultBackgroundColor = Color.FromArgb(10, 14, 24);
        Controls.Add(_web);

        _vhdx.OnProgress += p => SendEvent("build:progress", p);
        _vhdx.OnLog += line => SendEvent("build:log", new { line });
        _iso.OnProgress += p => SendEvent("build:progress", p);
        _iso.OnLog += line => SendEvent("build:log", new { line });

        Load += async (_, _) => await InitWebViewAsync();
        FormClosing += (_, _) =>
        {
            try { _activeCts?.Cancel(); } catch { }
        };
    }

    private async Task InitWebViewAsync()
    {
        try
        {
            var userDataDir = Path.Combine(SystemProbeService.DataDir, "WebView2");
            Directory.CreateDirectory(userDataDir);
            var env = await CoreWebView2Environment.CreateAsync(null, userDataDir);
            await _web.EnsureCoreWebView2Async(env);

            _web.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
            _web.CoreWebView2.Settings.AreDevToolsEnabled = false;
            _web.CoreWebView2.SetVirtualHostNameToFolderMapping(
                "builder.lumestation.local",
                Path.Combine(AppContext.BaseDirectory, "wwwroot"),
                CoreWebView2HostResourceAccessKind.Allow);

            _web.CoreWebView2.WebMessageReceived += OnWebMessageReceived;
            _web.CoreWebView2.Navigate("https://builder.lumestation.local/index.html");
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"Erro ao inicializar WebView2 Runtime:\n{ex.Message}\n\nVerifique se o Microsoft Edge WebView2 Runtime está instalado.",
                "LumeStation OS Builder", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void SendEvent(string name, object? data)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try
        {
            BeginInvoke(() =>
            {
                try
                {
                    if (IsDisposed || _web.IsDisposed || _web.CoreWebView2 == null) return;
                    var json = JsonSerializer.Serialize(new { type = "event", name, data }, JsonOpts);
                    _web.CoreWebView2.PostWebMessageAsJson(json);
                }
                catch { }
            });
        }
        catch { }
    }

    private void SendResponse(string id, object? data)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try
        {
            BeginInvoke(() =>
            {
                try
                {
                    if (IsDisposed || _web.IsDisposed || _web.CoreWebView2 == null) return;
                    var json = JsonSerializer.Serialize(new { type = "response", id, data }, JsonOpts);
                    _web.CoreWebView2.PostWebMessageAsJson(json);
                }
                catch { }
            });
        }
        catch { }
    }

    private async void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        string id = "";
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            id = root.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
            var cmd = root.TryGetProperty("cmd", out var cmdEl) ? cmdEl.GetString() ?? "" : "";
            var payload = root.TryGetProperty("payload", out var pEl) ? pEl : default;

            object result = await HandleCommandAsync(cmd, payload);
            SendResponse(id, result);
        }
        catch (Exception ex)
        {
            SendResponse(id, new { ok = false, message = ex.Message });
        }
    }

    private async Task<object> HandleCommandAsync(string cmd, JsonElement payload)
    {
        switch (cmd)
        {
            case "app:init":
            {
                var probe = SystemProbeService.Probe();
                var bcd = await _bcd.GetStatusAsync();
                return new { ok = true, version = "1.0.0", probe, bcd };
            }

            case "dialog:pick-iso":
            {
                using var ofd = new OpenFileDialog
                {
                    Title = "Selecionar ISO oficial do Windows 10 ou Windows 11",
                    Filter = "Imagem ISO do Windows (*.iso)|*.iso|Todos os arquivos (*.*)|*.*"
                };
                if (ofd.ShowDialog(this) == DialogResult.OK)
                    return new { ok = true, path = ofd.FileName };
                return new { ok = false, path = "" };
            }

            case "dialog:pick-folder":
            {
                var desc = payload.TryGetProperty("title", out var tEl) ? tEl.GetString() ?? "Selecionar pasta" : "Selecionar pasta";
                using var fbd = new FolderBrowserDialog { Description = desc, UseDescriptionForTitle = true };
                if (fbd.ShowDialog(this) == DialogResult.OK)
                    return new { ok = true, path = fbd.SelectedPath };
                return new { ok = false, path = "" };
            }

            case "iso:inspect":
            {
                var path = payload.TryGetProperty("path", out var pEl) ? pEl.GetString() ?? "" : "";
                var info = await _vhdx.InspectIsoAsync(path);
                return new { ok = info.Ok, info };
            }

            case "vhdx:build":
            {
                if (_activeCts != null)
                    return new { ok = false, message = "Já existe uma construção em andamento." };

                var opt = JsonSerializer.Deserialize<LumeOsBuildOptions>(payload.GetRawText(), JsonOpts) ?? new LumeOsBuildOptions();
                _activeCts = new CancellationTokenSource();
                try
                {
                    var (ok, msg, vhdxPath) = await _vhdx.BuildDualBootVhdxAsync(opt, _activeCts.Token);
                    var probe = SystemProbeService.Probe();
                    var bcd = await _bcd.GetStatusAsync();
                    return new { ok, message = msg, vhdxPath, probe, bcd };
                }
                finally
                {
                    _activeCts?.Dispose();
                    _activeCts = null;
                }
            }

            case "iso:build":
            {
                if (_activeCts != null)
                    return new { ok = false, message = "Já existe uma construção em andamento." };

                var opt = JsonSerializer.Deserialize<LumeOsBuildOptions>(payload.GetRawText(), JsonOpts) ?? new LumeOsBuildOptions();
                _activeCts = new CancellationTokenSource();
                try
                {
                    var (ok, msg, outPath, builtIso) = await _iso.BuildCustomIsoAsync(opt, _activeCts.Token);
                    return new { ok, message = msg, outputPath = outPath, builtIso };
                }
                finally
                {
                    _activeCts?.Dispose();
                    _activeCts = null;
                }
            }

            case "build:cancel":
            {
                try { _activeCts?.Cancel(); } catch { }
                return new { ok = true };
            }

            case "vhdx:inspect-logs":
            {
                var vhdxPath = payload.TryGetProperty("vhdxPath", out var vEl) ? vEl.GetString() ?? "" : "";
                var (ok, logText) = await _vhdx.InspectVhdxSetupLogsAsync(vhdxPath);
                return new { ok, logText };
            }

            case "vhdx:update-lume":
            {
                var vhdxPath = payload.TryGetProperty("vhdxPath", out var vEl) ? vEl.GetString() ?? "" : "";
                var srcDir = payload.TryGetProperty("sourceDir", out var sEl) ? sEl.GetString() ?? "" : "";
                var dl = payload.TryGetProperty("downloadLatest", out var dEl) && dEl.ValueKind == JsonValueKind.True;
                var (ok, msg) = await _vhdx.UpdateLumeStationInsideVhdxAsync(vhdxPath, srcDir, dl);
                return new { ok, message = msg };
            }

            case "vhdx:audit":
            {
                var vhdxPath = payload.TryGetProperty("vhdxPath", out var vEl) ? vEl.GetString() ?? "" : "";
                var (ok, reportText, issues) = await _vhdx.AuditVhdxHealthAsync(vhdxPath);
                return new { ok, reportText, issues };
            }

            case "vhdx:inject-gpu":
            {
                var vhdxPath = payload.TryGetProperty("vhdxPath", out var vEl) ? vEl.GetString() ?? "" : "";
                var (ok, msg) = await _vhdx.InjectGpuDriverAndFixPagefileAsync(vhdxPath);
                return new { ok, message = msg };
            }

            case "vhdx:migrate-data":
            {
                var vhdxPath = payload.TryGetProperty("vhdxPath", out var vEl) ? vEl.GetString() ?? "" : "";
                var srcData = payload.TryGetProperty("sourceDataDir", out var sEl) ? sEl.GetString() ?? "" : "";
                if (string.IsNullOrWhiteSpace(srcData) || !Directory.Exists(srcData))
                {
                    // Auto-pick best local Data folder (detected LumeStation\Data -> any <Drive>:\LumeStation\Data -> %APPDATA%\LumeConsole)
                    var det = SystemProbeService.DetectLumeStationDir();
                    var candidates = new List<string>();
                    if (!string.IsNullOrWhiteSpace(det)) candidates.Add(Path.Combine(det, "Data"));
                    var bestData = HostWebViewCookieExporter.FindBestHostLumeDataDir();
                    if (!string.IsNullOrWhiteSpace(bestData)) candidates.Add(bestData);
                    candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LumeConsole"));
                    srcData = candidates.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p) && Directory.Exists(p)) ?? "";
                }
                var (ok, msg) = await _vhdx.MigrateUserDataToVhdxAsync(vhdxPath, srcData);
                return new { ok, message = msg };
            }

            case "vhdx:uninstall":
            {
                var bcdId = payload.TryGetProperty("bcdId", out var bEl) ? bEl.GetString() ?? "" : "";
                var vhdxPath = payload.TryGetProperty("vhdxPath", out var vEl) ? vEl.GetString() ?? "" : "";
                var delFile = payload.TryGetProperty("deleteVhdx", out var dEl) && dEl.ValueKind == JsonValueKind.True;
                var (ok, msg) = await _vhdx.UninstallLumeStationOsAsync(bcdId, vhdxPath, delFile);
                var probe = SystemProbeService.Probe();
                var bcd = await _bcd.GetStatusAsync();
                return new { ok, message = msg, probe, bcd };
            }

            case "bcd:refresh":
            {
                var probe = SystemProbeService.Probe();
                var bcd = await _bcd.GetStatusAsync();
                return new { ok = bcd.Ok, probe, bcd };
            }

            case "bcd:backup":
            {
                var (ok, path, msg) = await _bcd.CreateBackupAsync("manual");
                var bcd = await _bcd.GetStatusAsync();
                return new { ok, path, message = msg, bcd };
            }

            case "bcd:restore":
            {
                var path = payload.TryGetProperty("path", out var pEl) ? pEl.GetString() ?? "" : "";
                var (ok, msg) = await _bcd.RestoreBackupAsync(path);
                var bcd = await _bcd.GetStatusAsync();
                return new { ok, message = msg, bcd };
            }

            case "bcd:set-default":
            {
                var id = payload.TryGetProperty("identifier", out var iEl) ? iEl.GetString() ?? "" : "";
                var (ok, msg) = await _bcd.SetDefaultAsync(id);
                var bcd = await _bcd.GetStatusAsync();
                return new { ok, message = msg, bcd };
            }

            case "bcd:set-timeout":
            {
                int sec = payload.TryGetProperty("seconds", out var sEl) && sEl.TryGetInt32(out var v) ? v : 10;
                var (ok, msg) = await _bcd.SetTimeoutAsync(sec);
                var bcd = await _bcd.GetStatusAsync();
                return new { ok, message = msg, bcd };
            }

            case "bcd:set-policy":
            {
                bool g = payload.TryGetProperty("graphical", out var gEl) && gEl.ValueKind == JsonValueKind.True;
                var (ok, msg) = await _bcd.SetBootMenuPolicyAsync(g);
                var bcd = await _bcd.GetStatusAsync();
                return new { ok, message = msg, bcd };
            }

            case "bcd:reboot-once":
            {
                var id = payload.TryGetProperty("identifier", out var iEl) ? iEl.GetString() ?? "" : "";
                var (ok, msg) = await _bcd.RebootOnceIntoAsync(id);
                return new { ok, message = msg };
            }

            case "bcd:delete":
            {
                var id = payload.TryGetProperty("identifier", out var iEl) ? iEl.GetString() ?? "" : "";
                var (ok, msg) = await _bcd.DeleteEntryAsync(id);
                var bcd = await _bcd.GetStatusAsync();
                return new { ok, message = msg, bcd };
            }

            case "shell:open-url":
            {
                var url = payload.TryGetProperty("url", out var uEl) ? uEl.GetString() ?? "" : "";
                if (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                return new { ok = true };
            }

            case "shell:open-folder":
            {
                var path = payload.TryGetProperty("path", out var pEl) ? pEl.GetString() ?? "" : "";
                if (!string.IsNullOrWhiteSpace(path))
                {
                    var dir = File.Exists(path) ? Path.GetDirectoryName(path) : path;
                    if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
                }
                return new { ok = true };
            }

            default:
                return new { ok = false, message = $"Comando desconhecido: {cmd}" };
        }
    }
}
