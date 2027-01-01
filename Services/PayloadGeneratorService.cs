using System.Text;

namespace LumeStationOSBuilder.Services;

public sealed class LumeOsBuildOptions
{
    public string IsoPath { get; set; } = "";
    public int ImageIndex { get; set; } = 1;
    public string EditionName { get; set; } = "";
    public string TargetDrive { get; set; } = "D";
    public int VhdxSizeGb { get; set; } = 64;
    public string LumeStationSourceDir { get; set; } = "";
    public bool DownloadLatestLumeStation { get; set; }
    public string AccountName { get; set; } = "LumeGamer";
    public string Locale { get; set; } = "pt-BR";
    public string BootEntryName { get; set; } = "LumeStation OS (Console Gaming)";
    public int BootTimeoutSeconds { get; set; } = 10;
    public bool MakeLumeDefaultBoot { get; set; }
    public bool InjectHostDrivers { get; set; } = true;
    public bool EnableDebloat { get; set; } = true;
    public bool EnableUltimatePerfAndHags { get; set; } = true;
    public bool EnableEtwFpsPermission { get; set; } = true;
    public bool EnableQuickResumeHibernate { get; set; } = true;
    public bool EnableRecompPagefile { get; set; } = true;
    public bool LaunchLumeAsShell { get; set; } = true;
    public bool BypassTpmAndSecureBoot { get; set; } = true; // ISO mode
    public string IsoOutputDir { get; set; } = "";
    public string TargetUsbDrive { get; set; } = "";
}

/// <summary>
/// Generates 100% transparent, auditable provisioning payloads (unattend.xml / autounattend.xml /
/// SetupComplete.cmd / Optimize-LumeOS.ps1 / LumeOS-FirstBoot.ps1) for LumeStation OS.
/// Preserves Xbox Game Pass, Microsoft Store, Anti-Cheats, DirectX 12, Vulkan, Audio, Wi-Fi and Controllers!
/// </summary>
public static class PayloadGeneratorService
{
    public static string GenerateVhdxUnattendXml(LumeOsBuildOptions opt)
    {
        var user = SanitizeUsername(opt.AccountName);
        var locale = string.IsNullOrWhiteSpace(opt.Locale) ? "pt-BR" : opt.Locale;
        var tz = locale.StartsWith("pt", StringComparison.OrdinalIgnoreCase)
            ? "E. South America Standard Time"
            : "UTC";
        var kb = locale.StartsWith("pt", StringComparison.OrdinalIgnoreCase)
            ? "pt-BR"
            : "en-US";

        // IMPORTANT: Do NOT include deprecated <SkipMachineOOBE> / <SkipUserOOBE> —
        // Windows 11 24H2 / 25H2 / Build 26300 rejects them during oobeSystem after the 38% reboot!
        return $@"<?xml version=""1.0"" encoding=""utf-8""?>
<unattend xmlns=""urn:schemas-microsoft-com:unattend"">
  <settings pass=""specialize"">
    <component name=""Microsoft-Windows-Shell-Setup"" processorArchitecture=""amd64"" publicKeyToken=""31bf3856ad364e35"" language=""neutral"" versionScope=""nonSxS"" xmlns:wcm=""http://schemas.microsoft.com/WMIConfig/2002/State"">
      <ComputerName>LUMESTATION-OS</ComputerName>
      <TimeZone>{tz}</TimeZone>
    </component>
    <component name=""Microsoft-Windows-Deployment"" processorArchitecture=""amd64"" publicKeyToken=""31bf3856ad364e35"" language=""neutral"" versionScope=""nonSxS"" xmlns:wcm=""http://schemas.microsoft.com/WMIConfig/2002/State"">
      <RunSynchronous>
        <RunSynchronousCommand wcm:action=""add"">
          <Order>1</Order>
          <Path>reg add HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\OOBE /v BypassNRO /t REG_DWORD /d 1 /f</Path>
        </RunSynchronousCommand>
      </RunSynchronous>
    </component>
  </settings>
  <settings pass=""oobeSystem"">
    <component name=""Microsoft-Windows-International-Core"" processorArchitecture=""amd64"" publicKeyToken=""31bf3856ad364e35"" language=""neutral"" versionScope=""nonSxS"">
      <InputLocale>{kb}</InputLocale>
      <SystemLocale>{locale}</SystemLocale>
      <UILanguage>{locale}</UILanguage>
      <UserLocale>{locale}</UserLocale>
    </component>
    <component name=""Microsoft-Windows-Shell-Setup"" processorArchitecture=""amd64"" publicKeyToken=""31bf3856ad364e35"" language=""neutral"" versionScope=""nonSxS"" xmlns:wcm=""http://schemas.microsoft.com/WMIConfig/2002/State"">
      <OOBE>
        <HideEULAPage>true</HideEULAPage>
        <HideLocalAccountScreen>true</HideLocalAccountScreen>
        <HideOEMRegistrationScreen>true</HideOEMRegistrationScreen>
        <HideOnlineAccountScreens>true</HideOnlineAccountScreens>
        <HideWirelessSetupInOOBE>true</HideWirelessSetupInOOBE>
        <ProtectYourPC>3</ProtectYourPC>
      </OOBE>
      <UserAccounts>
        <LocalAccounts>
          <LocalAccount wcm:action=""add"">
            <Name>{user}</Name>
            <DisplayName>LumeStation Gamer</DisplayName>
            <Group>Administrators</Group>
            <Password>
              <Value></Value>
              <PlainText>true</PlainText>
            </Password>
          </LocalAccount>
        </LocalAccounts>
      </UserAccounts>
      <AutoLogon>
        <Enabled>true</Enabled>
        <Username>{user}</Username>
        <Password>
          <Value></Value>
          <PlainText>true</PlainText>
        </Password>
        <LogonCount>999999</LogonCount>
      </AutoLogon>
      <FirstLogonCommands>
        <SynchronousCommand wcm:action=""add"">
          <Order>1</Order>
          <Description>LumeStation OS First Boot Console Setup</Description>
          <CommandLine>powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\LumeStation\OS\LumeOS-FirstBoot.ps1</CommandLine>
          <RequiresUserInput>false</RequiresUserInput>
        </SynchronousCommand>
      </FirstLogonCommands>
    </component>
  </settings>
</unattend>
";
    }

    public static string GenerateIsoAutounattendXml(LumeOsBuildOptions opt)
    {
        var user = SanitizeUsername(opt.AccountName);
        var locale = string.IsNullOrWhiteSpace(opt.Locale) ? "pt-BR" : opt.Locale;
        var tz = locale.StartsWith("pt", StringComparison.OrdinalIgnoreCase)
            ? "E. South America Standard Time"
            : "UTC";
        var kb = locale.StartsWith("pt", StringComparison.OrdinalIgnoreCase)
            ? "pt-BR"
            : "en-US";

        var bypassBlock = opt.BypassTpmAndSecureBoot ? @"
      <RunSynchronous>
        <RunSynchronousCommand wcm:action=""add""><Order>1</Order><Path>reg add HKLM\SYSTEM\Setup\LabConfig /v BypassTPMCheck /t REG_DWORD /d 1 /f</Path></RunSynchronousCommand>
        <RunSynchronousCommand wcm:action=""add""><Order>2</Order><Path>reg add HKLM\SYSTEM\Setup\LabConfig /v BypassSecureBootCheck /t REG_DWORD /d 1 /f</Path></RunSynchronousCommand>
        <RunSynchronousCommand wcm:action=""add""><Order>3</Order><Path>reg add HKLM\SYSTEM\Setup\LabConfig /v BypassRAMCheck /t REG_DWORD /d 1 /f</Path></RunSynchronousCommand>
      </RunSynchronous>" : "";

        return $@"<?xml version=""1.0"" encoding=""utf-8""?>
<unattend xmlns=""urn:schemas-microsoft-com:unattend"">
  <settings pass=""windowsPE"">
    <component name=""Microsoft-Windows-International-Core-WinPE"" processorArchitecture=""amd64"" publicKeyToken=""31bf3856ad364e35"" language=""neutral"" versionScope=""nonSxS"">
      <SetupUILanguage><UILanguage>{locale}</UILanguage></SetupUILanguage>
      <InputLocale>{kb}</InputLocale>
      <SystemLocale>{locale}</SystemLocale>
      <UILanguage>{locale}</UILanguage>
      <UserLocale>{locale}</UserLocale>
    </component>
    <component name=""Microsoft-Windows-Setup"" processorArchitecture=""amd64"" publicKeyToken=""31bf3856ad364e35"" language=""neutral"" versionScope=""nonSxS"" xmlns:wcm=""http://schemas.microsoft.com/WMIConfig/2002/State"">
      <UserData>
        <AcceptEula>true</AcceptEula>
        <ProductKey><Key></Key><WillShowUI>OnError</WillShowUI></ProductKey>
      </UserData>{bypassBlock}
    </component>
  </settings>
  <settings pass=""specialize"">
    <component name=""Microsoft-Windows-Shell-Setup"" processorArchitecture=""amd64"" publicKeyToken=""31bf3856ad364e35"" language=""neutral"" versionScope=""nonSxS"">
      <ComputerName>LUMESTATION-OS</ComputerName>
      <TimeZone>{tz}</TimeZone>
    </component>
    <component name=""Microsoft-Windows-Deployment"" processorArchitecture=""amd64"" publicKeyToken=""31bf3856ad364e35"" language=""neutral"" versionScope=""nonSxS"" xmlns:wcm=""http://schemas.microsoft.com/WMIConfig/2002/State"">
      <RunSynchronous>
        <RunSynchronousCommand wcm:action=""add"">
          <Order>1</Order>
          <Path>reg add HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\OOBE /v BypassNRO /t REG_DWORD /d 1 /f</Path>
        </RunSynchronousCommand>
      </RunSynchronous>
    </component>
  </settings>
  <settings pass=""oobeSystem"">
    <component name=""Microsoft-Windows-International-Core"" processorArchitecture=""amd64"" publicKeyToken=""31bf3856ad364e35"" language=""neutral"" versionScope=""nonSxS"">
      <InputLocale>{kb}</InputLocale>
      <SystemLocale>{locale}</SystemLocale>
      <UILanguage>{locale}</UILanguage>
      <UserLocale>{locale}</UserLocale>
    </component>
    <component name=""Microsoft-Windows-Shell-Setup"" processorArchitecture=""amd64"" publicKeyToken=""31bf3856ad364e35"" language=""neutral"" versionScope=""nonSxS"" xmlns:wcm=""http://schemas.microsoft.com/WMIConfig/2002/State"">
      <OOBE>
        <HideEULAPage>true</HideEULAPage>
        <HideLocalAccountScreen>true</HideLocalAccountScreen>
        <HideOEMRegistrationScreen>true</HideOEMRegistrationScreen>
        <HideOnlineAccountScreens>true</HideOnlineAccountScreens>
        <HideWirelessSetupInOOBE>true</HideWirelessSetupInOOBE>
        <ProtectYourPC>3</ProtectYourPC>
      </OOBE>
      <UserAccounts>
        <LocalAccounts>
          <LocalAccount wcm:action=""add"">
            <Name>{user}</Name>
            <DisplayName>LumeStation Gamer</DisplayName>
            <Group>Administrators</Group>
            <Password><Value></Value><PlainText>true</PlainText></Password>
          </LocalAccount>
        </LocalAccounts>
      </UserAccounts>
      <AutoLogon>
        <Enabled>true</Enabled>
        <Username>{user}</Username>
        <Password><Value></Value><PlainText>true</PlainText></Password>
        <LogonCount>999999</LogonCount>
      </AutoLogon>
      <FirstLogonCommands>
        <SynchronousCommand wcm:action=""add"">
          <Order>1</Order>
          <Description>LumeStation OS First Boot Console Setup</Description>
          <CommandLine>powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\LumeStation\OS\LumeOS-FirstBoot.ps1</CommandLine>
          <RequiresUserInput>false</RequiresUserInput>
        </SynchronousCommand>
      </FirstLogonCommands>
    </component>
  </settings>
</unattend>
";
    }

    public static string GenerateSetupCompleteCmd()
    {
        return @"@echo off
title LumeStation OS - Configuracao Gaming
if exist ""C:\LumeStation\OS\Optimize-LumeOS.ps1"" (
    powershell.exe -NoProfile -ExecutionPolicy Bypass -File ""C:\LumeStation\OS\Optimize-LumeOS.ps1"" > ""C:\LumeStation\OS\setup-log.txt"" 2>&1
)
exit /b 0
";
    }

    public static string GenerateOptimizeLumeOsPs1(LumeOsBuildOptions opt)
    {
        var user = SanitizeUsername(opt.AccountName);
        var sb = new StringBuilder();
        sb.AppendLine("# LumeStation OS — Gaming System Provisioning Script (100% Open-Source & Auditable)");
        sb.AppendLine("$ErrorActionPreference = 'SilentlyContinue'");
        sb.AppendLine("Write-Output '=== LumeStation OS Gaming Provisioning ==='");
        sb.AppendLine();

        if (opt.EnableDebloat)
        {
            sb.AppendLine("# 1. Remove non-gaming bloatware UWP apps (PRESERVES Xbox, Game Pass, Microsoft Store & WebView2!)");
            sb.AppendLine("$bloat = @(");
            sb.AppendLine("  'Clipchamp.Clipchamp', 'Microsoft.BingNews', 'Microsoft.BingWeather', 'Microsoft.BingSearch',");
            sb.AppendLine("  'Microsoft.GetHelp', 'Microsoft.Getstarted', 'Microsoft.MicrosoftOfficeHub', 'Microsoft.MicrosoftSolitaireCollection',");
            sb.AppendLine("  'Microsoft.People', 'Microsoft.PowerAutomateDesktop', 'Microsoft.Todos', 'Microsoft.WindowsAlarms',");
            sb.AppendLine("  'Microsoft.WindowsFeedbackHub', 'Microsoft.WindowsMaps', 'Microsoft.YourPhone', 'Microsoft.ZuneMusic',");
            sb.AppendLine("  'Microsoft.ZuneVideo', 'MicrosoftTeams', 'MSTeams', 'Microsoft.Copilot', 'MicrosoftWindows.Client.WebExperience',");
            sb.AppendLine("  'Microsoft.549981C3F5F10', 'Microsoft.OutlookForWindows'");
            sb.AppendLine(")");
            sb.AppendLine("foreach ($app in $bloat) {");
            sb.AppendLine("  Get-AppxProvisionedPackage -Online | Where-Object { $_.DisplayName -like \"*$app*\" } | Remove-AppxProvisionedPackage -Online | Out-Null");
            sb.AppendLine("  Get-AppxPackage -AllUsers | Where-Object { $_.Name -like \"*$app*\" } | Remove-AppxPackage -AllUsers | Out-Null");
            sb.AppendLine("}");
            sb.AppendLine();
            sb.AppendLine("# Disable non-gaming background services (KEEPS Xbox, Store, Audio, Wi-Fi, Bluetooth, Controllers & Anti-Cheat!)");
            sb.AppendLine("foreach ($svc in @('DiagTrack','dmwappushservice','WSearch','Spooler','Fax','MapsBroker','RetailDemo','WerSvc')) {");
            sb.AppendLine("  Set-Service -Name $svc -StartupType Disabled");
            sb.AppendLine("}");
            sb.AppendLine();
            sb.AppendLine("# Disable Telemetry, Consumer Features, Copilot, Widgets, OneDrive auto-setup");
            sb.AppendLine("reg add 'HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows\\DataCollection' /v AllowTelemetry /t REG_DWORD /d 0 /f | Out-Null");
            sb.AppendLine("reg add 'HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows\\CloudContent' /v DisableWindowsConsumerFeatures /t REG_DWORD /d 1 /f | Out-Null");
            sb.AppendLine("reg add 'HKLM\\SOFTWARE\\Policies\\Microsoft\\Dsh' /v AllowNewsAndInterests /t REG_DWORD /d 0 /f | Out-Null");
            sb.AppendLine("reg add 'HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows\\WindowsCopilot' /v TurnOffWindowsCopilot /t REG_DWORD /d 1 /f | Out-Null");
            sb.AppendLine("reg add 'HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows\\OneDrive' /v DisableFileSyncNGSC /t REG_DWORD /d 1 /f | Out-Null");
            sb.AppendLine();
        }

        if (opt.EnableUltimatePerfAndHags)
        {
            sb.AppendLine("# 2. Ultimate Performance Power Plan + HAGS + Gaming Priority");
            sb.AppendLine("powercfg -duplicatescheme e9a42b02-d5df-448d-aa00-03f14749eb61 | Out-Null");
            sb.AppendLine("$ult = (powercfg /list | Select-String 'e9a42b02|Ultimate|Desempenho M' | Select-Object -First 1).ToString()");
            sb.AppendLine("if ($ult -match '([0-9a-fA-F\\-]{36})') { powercfg /setactive $Matches[1] | Out-Null }");
            sb.AppendLine("powercfg /change monitor-timeout-ac 0 | Out-Null");
            sb.AppendLine("powercfg /change standby-timeout-ac 0 | Out-Null");
            sb.AppendLine("reg add 'HKLM\\SYSTEM\\CurrentControlSet\\Control\\GraphicsDrivers' /v HwSchMode /t REG_DWORD /d 2 /f | Out-Null");
            sb.AppendLine("reg add 'HKLM\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\Multimedia\\SystemProfile' /v SystemResponsiveness /t REG_DWORD /d 0 /f | Out-Null");
            sb.AppendLine("reg add 'HKLM\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\Multimedia\\SystemProfile\\Tasks\\Games' /v 'GPU Priority' /t REG_DWORD /d 8 /f | Out-Null");
            sb.AppendLine("reg add 'HKLM\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\Multimedia\\SystemProfile\\Tasks\\Games' /v 'Priority' /t REG_DWORD /d 6 /f | Out-Null");
            sb.AppendLine("reg add 'HKLM\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\Multimedia\\SystemProfile\\Tasks\\Games' /v 'Scheduling Category' /t REG_SZ /d High /f | Out-Null");
            sb.AppendLine();
        }

        if (opt.EnableQuickResumeHibernate)
        {
            sb.AppendLine("# 3. Enable S4 Hibernation for LumeStation Hybrid Quick Resume");
            sb.AppendLine("powercfg /hibernate on | Out-Null");
            sb.AppendLine("powercfg /hibernate /type full | Out-Null");
            sb.AppendLine();
        }

        if (opt.EnableEtwFpsPermission)
        {
            sb.AppendLine("# 4. Grant Performance Log Users (SID S-1-5-32-559) for Zero-Injection ETW FPS Overlay (No MSI/RivaTuner needed!)");
            sb.AppendLine($"$sid = New-Object System.Security.Principal.SecurityIdentifier('S-1-5-32-559')");
            sb.AppendLine("$grpName = $sid.Translate([System.Security.Principal.NTAccount]).Value.Split('\\')[-1]");
            sb.AppendLine($"net localgroup \"$grpName\" \"{user}\" /add | Out-Null");
            sb.AppendLine();
        }

        if (opt.EnableRecompPagefile)
        {
            sb.AppendLine("# 5. Configure safe system-managed Virtual Memory (avoids temporary pagefile warning on dynamic VHDX!)");
            sb.AppendLine("reg add 'HKLM\\SYSTEM\\CurrentControlSet\\Control\\Session Manager\\Memory Management' /v PagingFiles /t REG_MULTI_SZ /d '?:\\pagefile.sys' /f | Out-Null");
            sb.AppendLine();
        }

        sb.AppendLine("# 6. Install Physical GPU drivers (C:\\LumeDrivers) and Official Visual C++ 2015-2022 Redistributables");
        sb.AppendLine("if (Test-Path 'C:\\LumeDrivers') { pnputil /add-driver 'C:\\LumeDrivers\\*.inf' /subdirs /install | Out-Null; pnputil /scan-devices | Out-Null }");
        sb.AppendLine("if (Test-Path 'C:\\LumeStation\\OS\\redist\\vc_redist.x64.exe') { Start-Process 'C:\\LumeStation\\OS\\redist\\vc_redist.x64.exe' -ArgumentList '/install /quiet /norestart' -Wait }");
        sb.AppendLine("if (Test-Path 'C:\\LumeStation\\OS\\redist\\vc_redist.x86.exe') { Start-Process 'C:\\LumeStation\\OS\\redist\\vc_redist.x86.exe' -ArgumentList '/install /quiet /norestart' -Wait }");
        sb.AppendLine("Write-Output '=== LumeStation OS Provisioning Complete ==='");
        return sb.ToString();
    }

    public static string GenerateShellBootWrapperCmd()
    {
        return @"@echo off
title LumeStation OS
if exist ""C:\LumeStation\OS\pending-gaming-setup.flag"" (
    powershell.exe -NoProfile -ExecutionPolicy Bypass -Command ""Start-Process powershell.exe -Verb RunAs -Wait -ArgumentList '-NoProfile -ExecutionPolicy Bypass -File C:\LumeStation\OS\Install-Gaming-Essentials.ps1'""
)
if exist ""C:\LumeStation\OS\pending-cpusensor-setup.flag"" (
    powershell.exe -NoProfile -ExecutionPolicy Bypass -Command ""Start-Process powershell.exe -Verb RunAs -Wait -WindowStyle Hidden -ArgumentList '-NoProfile -ExecutionPolicy Bypass -File C:\LumeStation\OS\Install-CpuSensor.ps1'""
)
if exist ""C:\LumeStation\LumeStation.exe"" (
    start """" /D ""C:\LumeStation"" ""C:\LumeStation\LumeStation.exe"" --console-os --shell-mode
) else (
    start explorer.exe
)
";
    }

    public static string GenerateInstallCpuSensorPs1()
    {
        return @"$ErrorActionPreference = 'Continue'
$setupExe = 'C:\LumeStation\OS\PawnIO\PawnIO_setup.exe'
if (Test-Path $setupExe) {
    Start-Process -FilePath $setupExe -ArgumentList '-install -silent' -Wait -WindowStyle Hidden
    Start-Sleep -Seconds 1
}
Start-Service -Name 'PawnIO' -ErrorAction SilentlyContinue
if (Test-Path 'C:\LumeStation\LumeStation.exe') {
    Stop-ScheduledTask -TaskName 'LumeStationCpuSensor' -ErrorAction SilentlyContinue
    $act = New-ScheduledTaskAction -Execute 'C:\LumeStation\LumeStation.exe' -Argument '--cpu-sensor-daemon'
    $trg = New-ScheduledTaskTrigger -AtStartup
    $prn = New-ScheduledTaskPrincipal -UserId 'NT AUTHORITY\SYSTEM' -LogonType ServiceAccount -RunLevel Highest
    $set = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Days 0) -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1)
    Register-ScheduledTask -TaskName 'LumeStationCpuSensor' -Action $act -Trigger $trg -Principal $prn -Settings $set -Force | Out-Null
    Start-ScheduledTask -TaskName 'LumeStationCpuSensor' -ErrorAction SilentlyContinue
}
Set-Content -Path 'C:\LumeStation\OS\cpu-sensor-v2-ready.flag' -Value (Get-Date -Format 'o') -Encoding ASCII
Remove-Item 'C:\LumeStation\OS\pending-cpusensor-setup.flag' -Force -ErrorAction SilentlyContinue
$wlKey = 'HKCU:\Software\Microsoft\Windows NT\CurrentVersion\Winlogon'
if (-not (Test-Path $wlKey)) { New-Item -Path $wlKey -Force | Out-Null }
Set-ItemProperty -Path $wlKey -Name 'Shell' -Value 'C:\LumeStation\LumeStation.exe --console-os --shell-mode' -Type String -Force
";
    }

    public static string GenerateInstallGamingEssentialsPs1()
    {
        return @"$ErrorActionPreference = 'Continue'
$host.UI.RawUI.WindowTitle = 'LumeStation OS — Ativando GPU + Visual C++ + DirectX'
$log = 'C:\LumeStation\OS\gaming-essentials.log'
Start-Transcript -Path $log -Force | Out-Null
Write-Host '================================================================' -ForegroundColor Cyan
Write-Host '   LumeStation OS — Instalando Drivers GPU & Runtimes Gaming   ' -ForegroundColor Cyan
Write-Host '================================================================' -ForegroundColor Cyan
Write-Host ''

if (Test-Path 'C:\LumeDrivers') {
    Write-Host '[1/3] Ativando driver fisico da GPU (NVIDIA / AMD / Intel)...' -ForegroundColor Yellow
    Write-Host '      (A tela pode piscar 1 vez quando a placa de video ativar!)' -ForegroundColor Gray
    & pnputil.exe /add-driver 'C:\LumeDrivers\*.inf' /subdirs /install
    & pnputil.exe /scan-devices
    Start-Sleep -Seconds 2
}

$vc64 = 'C:\LumeStation\OS\redist\vc_redist.x64.exe'
$vc86 = 'C:\LumeStation\OS\redist\vc_redist.x86.exe'
$dx   = 'C:\LumeStation\OS\redist\dxwebsetup.exe'

if (Test-Path $vc64) {
    Write-Host '[2/3] Instalando Microsoft Visual C++ 2015-2022 (x64)...' -ForegroundColor Yellow
    Start-Process $vc64 -ArgumentList '/install /quiet /norestart' -Wait
}
if (Test-Path $vc86) {
    Write-Host '      Instalando Microsoft Visual C++ 2015-2022 (x86)...' -ForegroundColor Yellow
    Start-Process $vc86 -ArgumentList '/install /quiet /norestart' -Wait
}
if (Test-Path $dx) {
    Write-Host '[3/3] Instalando Microsoft DirectX End-User Runtime (DX9/10/11/XAudio)...' -ForegroundColor Yellow
    Start-Process $dx -ArgumentList '/Q' -Wait
}

$pawnSetup = 'C:\LumeStation\OS\PawnIO\PawnIO_setup.exe'
if (Test-Path $pawnSetup) {
    Write-Host '[+] Instalando driver WHQL PawnIO (Root\PawnIO) e sensores nativos de CPU (Temp/Watts)...' -ForegroundColor Yellow
    Start-Process -FilePath $pawnSetup -ArgumentList '-install -silent' -Wait -WindowStyle Hidden
    Start-Service -Name 'PawnIO' -ErrorAction SilentlyContinue
}
if (Test-Path 'C:\LumeStation\LumeStation.exe') {
    $act = New-ScheduledTaskAction -Execute 'C:\LumeStation\LumeStation.exe' -Argument '--cpu-sensor-daemon'
    $trg = New-ScheduledTaskTrigger -AtStartup
    $prn = New-ScheduledTaskPrincipal -UserId 'NT AUTHORITY\SYSTEM' -LogonType ServiceAccount -RunLevel Highest
    $set = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Days 0) -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1)
    Register-ScheduledTask -TaskName 'LumeStationCpuSensor' -Action $act -Trigger $trg -Principal $prn -Settings $set -Force | Out-Null
    Start-ScheduledTask -TaskName 'LumeStationCpuSensor' -ErrorAction SilentlyContinue
    Set-Content -Path 'C:\LumeStation\OS\cpu-sensor-v2-ready.flag' -Value (Get-Date -Format 'o') -Encoding ASCII
}

# Remove pending flag and point Shell directly back to LumeStation.exe for instant future boots
Remove-Item 'C:\LumeStation\OS\pending-gaming-setup.flag' -Force -ErrorAction SilentlyContinue
$wlKey = 'HKCU:\Software\Microsoft\Windows NT\CurrentVersion\Winlogon'
if (-not (Test-Path $wlKey)) { New-Item -Path $wlKey -Force | Out-Null }
Set-ItemProperty -Path $wlKey -Name 'Shell' -Value 'C:\LumeStation\LumeStation.exe --console-os --shell-mode' -Type String -Force

Write-Host ''
Write-Host 'Tudo instalado com sucesso! Abrindo LumeStation...' -ForegroundColor Green
Stop-Transcript | Out-Null
Start-Sleep -Seconds 2
";
    }

    public static string GenerateFirstBootPs1(LumeOsBuildOptions opt)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# LumeStation OS — First User Logon Configuration");
        sb.AppendLine("$ErrorActionPreference = 'SilentlyContinue'");
        sb.AppendLine();
        sb.AppendLine("# Enable Windows Game Mode & Disable Game Bar / Tips / Lockscreen clutter");
        sb.AppendLine("reg add 'HKCU\\Software\\Microsoft\\GameBar' /v AutoGameModeEnabled /t REG_DWORD /d 1 /f | Out-Null");
        sb.AppendLine("reg add 'HKCU\\Software\\Microsoft\\GameBar' /v AllowAutoGameMode /t REG_DWORD /d 1 /f | Out-Null");
        sb.AppendLine("reg add 'HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\GameDVR' /v AppCaptureEnabled /t REG_DWORD /d 0 /f | Out-Null");
        sb.AppendLine("reg add 'HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\ContentDeliveryManager' /v SubscribedContent-338389Enabled /t REG_DWORD /d 0 /f | Out-Null");
        sb.AppendLine("reg add 'HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\Advanced' /v TaskbarDa /t REG_DWORD /d 0 /f | Out-Null");
        sb.AppendLine();
        sb.AppendLine("# Create emergency Desktop shortcut to restore Windows Explorer anytime");
        sb.AppendLine("$desk = [Environment]::GetFolderPath('Desktop')");
        sb.AppendLine("@'");
        sb.AppendLine("@echo off");
        sb.AppendLine("reg delete \"HKCU\\Software\\Microsoft\\Windows NT\\CurrentVersion\\Winlogon\" /v Shell /f >nul 2>&1");
        sb.AppendLine("start explorer.exe");
        sb.AppendLine("'@ | Set-Content -Path (Join-Path $desk 'Restaurar-Windows-Explorer.cmd') -Encoding ASCII");
        sb.AppendLine();

        if (opt.LaunchLumeAsShell)
        {
            sb.AppendLine("# Configure LumeStation as Official User Console OS Shell (No explorer.exe overhead!)");
            sb.AppendLine("if (Test-Path 'C:\\LumeStation\\LumeStation.exe') {");
            sb.AppendLine("  $wlKey = 'HKCU:\\Software\\Microsoft\\Windows NT\\CurrentVersion\\Winlogon'");
            sb.AppendLine("  if (-not (Test-Path $wlKey)) { New-Item -Path $wlKey -Force | Out-Null }");
            sb.AppendLine("  Set-ItemProperty -Path $wlKey -Name 'Shell' -Value 'C:\\LumeStation\\LumeStation.exe --console-os --shell-mode' -Type String -Force");
            sb.AppendLine("  # Launch LumeStation immediately in Console OS mode");
            sb.AppendLine("  Start-Process 'C:\\LumeStation\\LumeStation.exe' -ArgumentList '--console-os --shell-mode' -WorkingDirectory 'C:\\LumeStation'");
            sb.AppendLine("}");
        }
        else
        {
            sb.AppendLine("if (Test-Path 'C:\\LumeStation\\LumeStation.exe') {");
            sb.AppendLine("  Start-Process 'C:\\LumeStation\\LumeStation.exe' -ArgumentList '--console-os' -WorkingDirectory 'C:\\LumeStation'");
            sb.AppendLine("}");
        }

        return sb.ToString();
    }

    private static string SanitizeUsername(string? raw)
    {
        var clean = new string((raw ?? "LumeGamer").Where(c => char.IsLetterOrDigit(c) || c == '_' || c == '-').ToArray());
        if (string.IsNullOrWhiteSpace(clean)) clean = "LumeGamer";
        return clean.Length > 18 ? clean[..18] : clean;
    }
}
