using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32;

namespace LumeStationOSBuilder.Services;

public sealed class DriveOptionDto
{
    public string Letter { get; set; } = "";
    public string Label { get; set; } = "";
    public string FileSystem { get; set; } = "";
    public double FreeGb { get; set; }
    public double TotalGb { get; set; }
    public bool Recommended { get; set; }
    public string ExistingVhdxPath { get; set; } = "";
}

public sealed class SystemProbeDto
{
    public bool IsAdmin { get; set; }
    public string FirmwareType { get; set; } = "UEFI"; // UEFI | BIOS
    public bool IsUefi { get; set; }
    public string OsName { get; set; } = "";
    public string OsEdition { get; set; } = "";
    public string CpuName { get; set; } = "";
    public string GpuName { get; set; } = "";
    public int RamGb { get; set; }
    public string DetectedLumeStationDir { get; set; } = "";
    public string OscdimgPath { get; set; } = "";
    public List<DriveOptionDto> Drives { get; set; } = new();
    public List<string> ExistingVhdxFiles { get; set; } = new();
    public string BuilderDataDir { get; set; } = "";
}

public static class SystemProbeService
{
    private enum FIRMWARE_TYPE : uint
    {
        Unknown = 0,
        Bios = 1,
        Uefi = 2,
        Max = 3
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFirmwareType(out FIRMWARE_TYPE firmwareType);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    public static string DataDir
    {
        get
        {
            var dir = Path.Combine(AppContext.BaseDirectory, "Data");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public static SystemProbeDto Probe()
    {
        bool isAdmin = false;
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            isAdmin = new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { }

        bool isUefi = true;
        string fwText = "UEFI";
        try
        {
            if (GetFirmwareType(out var ft))
            {
                isUefi = ft == FIRMWARE_TYPE.Uefi;
                fwText = ft == FIRMWARE_TYPE.Bios ? "BIOS (Legacy)" : "UEFI";
            }
        }
        catch { }

        string osName = "Windows";
        string osEdition = "";
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            if (key != null)
            {
                var prod = key.GetValue("ProductName")?.ToString() ?? "Windows";
                var disp = key.GetValue("DisplayVersion")?.ToString() ?? "";
                var buildStr = key.GetValue("CurrentBuildNumber")?.ToString() ?? "";
                osEdition = key.GetValue("EditionID")?.ToString() ?? "";
                if (int.TryParse(buildStr, out var bld) && bld >= 22000 && prod.Contains("Windows 10"))
                    prod = prod.Replace("Windows 10", "Windows 11");
                osName = $"{prod} {disp} (Build {buildStr})".Trim();
            }
        }
        catch { }

        string cpu = "";
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            cpu = (key?.GetValue("ProcessorNameString")?.ToString() ?? "").Trim();
        }
        catch { }

        string gpu = DetectPrimaryGpuFromRegistry();

        int ramGb = 0;
        try
        {
            var ms = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (GlobalMemoryStatusEx(ref ms))
                ramGb = (int)Math.Round(ms.ullTotalPhys / (1024.0 * 1024.0 * 1024.0));
        }
        catch { }

        var drives = new List<DriveOptionDto>();
        var existingVhdx = new List<string>();
        try
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                if (d.DriveType != DriveType.Fixed || !d.IsReady) continue;
                var letter = d.Name.Substring(0, 1).ToUpperInvariant();
                var freeGb = Math.Round(d.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0), 1);
                var totalGb = Math.Round(d.TotalSize / (1024.0 * 1024.0 * 1024.0), 1);

                string foundVhdx = "";
                foreach (var candidate in new[]
                {
                    Path.Combine($"{letter}:\\", "LumeStationOS", "LumeStationOS.vhdx"),
                    Path.Combine($"{letter}:\\", "LumeStationOS.vhdx")
                })
                {
                    if (File.Exists(candidate))
                    {
                        foundVhdx = candidate;
                        existingVhdx.Add(candidate);
                        break;
                    }
                }

                drives.Add(new DriveOptionDto
                {
                    Letter = letter,
                    Label = string.IsNullOrWhiteSpace(d.VolumeLabel) ? $"Disco Local ({letter}:)" : d.VolumeLabel,
                    FileSystem = d.DriveFormat,
                    FreeGb = freeGb,
                    TotalGb = totalGb,
                    Recommended = d.DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase) && freeGb >= 40,
                    ExistingVhdxPath = foundVhdx
                });
            }
        }
        catch { }

        return new SystemProbeDto
        {
            IsAdmin = isAdmin,
            FirmwareType = fwText,
            IsUefi = isUefi,
            OsName = osName,
            OsEdition = osEdition,
            CpuName = cpu,
            GpuName = gpu,
            RamGb = ramGb,
            DetectedLumeStationDir = DetectLumeStationDir(),
            OscdimgPath = FindOscdimgPath(),
            Drives = drives,
            ExistingVhdxFiles = existingVhdx,
            BuilderDataDir = DataDir
        };
    }

    private static string DetectPrimaryGpuFromRegistry()
    {
        try
        {
            using var cls = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (cls == null) return "";
            string best = "";
            foreach (var sub in cls.GetSubKeyNames())
            {
                if (!sub.StartsWith("0")) continue;
                using var k = cls.OpenSubKey(sub);
                var desc = k?.GetValue("DriverDesc")?.ToString()?.Trim() ?? "";
                if (string.IsNullOrWhiteSpace(desc)) continue;
                if (desc.Contains("Basic Display", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("Virtual", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("Parsec", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (desc.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("RTX", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("Radeon RX", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("Intel Arc", StringComparison.OrdinalIgnoreCase))
                    return desc;
                if (string.IsNullOrWhiteSpace(best)) best = desc;
            }
            return best;
        }
        catch { return ""; }
    }

    public static string DetectLumeStationDir()
    {
        var baseDir = AppContext.BaseDirectory;
        var parentDir = Directory.GetParent(baseDir.TrimEnd('\\'))?.FullName ?? "";
        var grandParent = Directory.GetParent(parentDir.TrimEnd('\\'))?.FullName ?? "";

        var candidates = new List<string>
        {
            Path.Combine(parentDir, "LUME CONSOLE", "LumeStation PORTABLE"),
            Path.Combine(grandParent, "LUME CONSOLE", "LumeStation PORTABLE"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "LumeStation"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "LumeStation")
        };

        try
        {
            foreach (var drv in DriveInfo.GetDrives())
            {
                if (!drv.IsReady || drv.DriveType != DriveType.Fixed) continue;
                candidates.Add(Path.Combine(drv.RootDirectory.FullName, "LumeStation"));
                candidates.Add(Path.Combine(drv.RootDirectory.FullName, "LumeStation PORTABLE"));
            }
        }
        catch { }

        foreach (var dir in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(dir) && File.Exists(Path.Combine(dir, "LumeStation.exe")))
                return dir;
        }
        return "";
    }

    public static string FindOscdimgPath()
    {
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "tools", "oscdimg.exe"),
            Path.Combine(DataDir, "tools", "oscdimg.exe"),
            Path.Combine(pf86, @"Windows Kits\10\Assessment and Deployment Kit\Deployment Tools\amd64\Oscdimg\oscdimg.exe"),
            Path.Combine(pf, @"Windows Kits\10\Assessment and Deployment Kit\Deployment Tools\amd64\Oscdimg\oscdimg.exe")
        };
        return candidates.FirstOrDefault(File.Exists) ?? "";
    }

    public static async Task<(int ExitCode, string StdOut, string StdErr)> RunProcessAsync(
        string fileName, string arguments, Action<string>? onOutputLine = null, CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        using var proc = new Process { StartInfo = psi };
        var sbOut = new System.Text.StringBuilder();
        var sbErr = new System.Text.StringBuilder();

        proc.OutputDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            sbOut.AppendLine(e.Data);
            onOutputLine?.Invoke(e.Data);
        };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            sbErr.AppendLine(e.Data);
            onOutputLine?.Invoke(e.Data);
        };

        proc.Start();
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        try
        {
            await proc.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw;
        }

        return (proc.ExitCode, sbOut.ToString(), sbErr.ToString());
    }
}
