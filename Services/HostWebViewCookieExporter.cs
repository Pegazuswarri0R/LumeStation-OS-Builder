using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace LumeStationOSBuilder.Services;

public sealed class ExportedCookieDto
{
    public string Name { get; set; } = "";
    public string Value { get; set; } = "";
    public string Domain { get; set; } = "";
    public string Path { get; set; } = "/";
    public double Expires { get; set; }
    public bool IsHttpOnly { get; set; }
    public bool IsSecure { get; set; }
    public int SameSite { get; set; }
}

/// <summary>
/// Exports LumeStation's own WebView2 session cookies (pip-player, youtube-tv, login-browser,
/// broadcast-* — covering YouTube TV, Netflix, Spotify, Prime Video, Disney+, Twitch, Steam/Epic/GOG/Xbox)
/// using Microsoft's official CoreWebView2.CookieManager API under the host Windows user so LumeStation OS
/// can re-encrypt them natively under LumeGamer's DPAPI on first boot.
/// </summary>
public static class HostWebViewCookieExporter
{
    public const string PendingFileName = "pending-webview-cookies.json";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static string? FindBestHostLumeDataDir(string? preferredSourceDataDir = null)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(preferredSourceDataDir))
            candidates.Add(preferredSourceDataDir);
        var det = SystemProbeService.DetectLumeStationDir();
        if (!string.IsNullOrWhiteSpace(det))
            candidates.Add(Path.Combine(det, "Data"));
        try
        {
            foreach (var drv in DriveInfo.GetDrives())
            {
                if (!drv.IsReady || drv.DriveType != DriveType.Fixed) continue;
                candidates.Add(Path.Combine(drv.RootDirectory.FullName, "LumeStation", "Data"));
            }
        }
        catch { }
        candidates.Add(Path.Combine(AppContext.BaseDirectory, "..", "..", "LUME CONSOLE", "LumeStation PORTABLE", "Data"));
        candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LumeConsole"));

        string? best = null;
        int bestScore = -1;

        foreach (var raw in candidates)
        {
            try
            {
                var full = Path.GetFullPath(raw);
                if (!Directory.Exists(full)) continue;
                var sessDir = Path.Combine(full, "profiles", "default", "WebView2-Session");
                int score = 0;
                if (Directory.Exists(Path.Combine(sessDir, "pip-player"))) score += 4;
                if (Directory.Exists(Path.Combine(sessDir, "youtube-tv"))) score += 3;
                if (Directory.Exists(Path.Combine(sessDir, "login-browser"))) score += 3;
                if (File.Exists(Path.Combine(full, "profiles", "default", "store-accounts.json"))) score += 2;
                if (score > bestScore)
                {
                    bestScore = score;
                    best = full;
                }
            }
            catch { }
        }
        return best;
    }

    public static Task<(int TotalCookies, int SessionCount)> ExportHostSessionsToVhdxAsync(
        string hostDataDir,
        string vhdxDataDir,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        var tcs = new TaskCompletionSource<(int, int)>();

        var thread = new Thread(() =>
        {
            try
            {
                var sessRoot = Path.Combine(hostDataDir, "profiles", "default", "WebView2-Session");
                if (!Directory.Exists(sessRoot))
                {
                    tcs.TrySetResult((0, 0));
                    return;
                }

                // Close running LumeStation instances briefly so Chromium doesn't lock the Cookies SQLite file
                try
                {
                    foreach (var p in Process.GetProcessesByName("LumeStation"))
                    {
                        try { p.Kill(entireProcessTree: true); } catch { }
                    }
                    Thread.Sleep(350);
                }
                catch { }

                var sessionDirs = new List<(string Name, string Dir)>();
                foreach (var sub in Directory.GetDirectories(sessRoot))
                {
                    var name = Path.GetFileName(sub);
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    if (name.Equals("EBWebView", StringComparison.OrdinalIgnoreCase)) continue;
                    sessionDirs.Add((name, sub));
                }

                if (sessionDirs.Count == 0)
                {
                    tcs.TrySetResult((0, 0));
                    return;
                }

                var exported = new Dictionary<string, List<ExportedCookieDto>>(StringComparer.OrdinalIgnoreCase);
                int totalCookies = 0;

                using var form = new Form
                {
                    ShowInTaskbar = false,
                    Opacity = 0,
                    Size = new Size(1, 1),
                    StartPosition = FormStartPosition.Manual,
                    Location = new Point(-32000, -32000)
                };

                form.Load += async (_, _) =>
                {
                    try
                    {
                        foreach (var (name, dir) in sessionDirs)
                        {
                            if (ct.IsCancellationRequested) break;
                            try
                            {
                                using var wv = new WebView2 { Dock = DockStyle.Fill };
                                form.Controls.Clear();
                                form.Controls.Add(wv);

                                var env = await CoreWebView2Environment.CreateAsync(null, dir);
                                await wv.EnsureCoreWebView2Async(env);
                                if (wv.CoreWebView2 == null) continue;

                                var cookies = await wv.CoreWebView2.CookieManager.GetCookiesAsync(null);
                                if (cookies != null && cookies.Count > 0)
                                {
                                    var list = new List<ExportedCookieDto>(cookies.Count);
                                    foreach (var c in cookies)
                                    {
                                        double exp = 0;
                                        try
                                        {
                                            if (c.Expires.Year > 1971 && c.Expires.Year < 2100)
                                                exp = new DateTimeOffset(DateTime.SpecifyKind(c.Expires, DateTimeKind.Utc)).ToUnixTimeSeconds();
                                        }
                                        catch { }

                                        list.Add(new ExportedCookieDto
                                        {
                                            Name = c.Name ?? "",
                                            Value = c.Value ?? "",
                                            Domain = c.Domain ?? "",
                                            Path = string.IsNullOrWhiteSpace(c.Path) ? "/" : c.Path,
                                            Expires = exp,
                                            IsHttpOnly = c.IsHttpOnly,
                                            IsSecure = c.IsSecure,
                                            SameSite = (int)c.SameSite
                                        });
                                    }
                                    exported[name] = list;
                                    totalCookies += list.Count;
                                    log?.Invoke($"🔑 Sessão '{name}': {list.Count} cookies de login exportados!");
                                }
                            }
                            catch (Exception ex)
                            {
                                log?.Invoke($"⚠ Sessão '{name}' ignorada: {ex.Message}");
                            }
                        }

                        if (exported.Count > 0 && totalCookies > 0)
                        {
                            Directory.CreateDirectory(vhdxDataDir);
                            var outPath = Path.Combine(vhdxDataDir, PendingFileName);
                            await File.WriteAllTextAsync(outPath, JsonSerializer.Serialize(exported, JsonOpts), new UTF8Encoding(false), ct);
                        }
                    }
                    finally
                    {
                        form.Close();
                    }
                };

                Application.Run(form);
                tcs.TrySetResult((totalCookies, exported.Count));
            }
            catch (Exception ex)
            {
                log?.Invoke($"⚠ Aviso ao exportar sessões WebView2: {ex.Message}");
                tcs.TrySetResult((0, 0));
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        return tcs.Task;
    }
}
