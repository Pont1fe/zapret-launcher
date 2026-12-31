param([string]$Exe,
      [ValidateRange(4,120)][int]$Seconds = 8,
      [Parameter(DontShow)][string]$TestRoot)
# Run as powershell.exe -NoProfile -STA -File tests\home-performance.ps1
# Same demo window, two passes per state. CPU includes the hosting PowerShell
# process, not the desktop compositor. Working set and private bytes are snapshots.
$ErrorActionPreference = 'Stop'
if (!$Exe) { $Exe = (Resolve-Path (Join-Path $PSScriptRoot '..\dist\ZapretLauncher.exe')).Path }
$out = [IO.Directory]::CreateDirectory((Join-Path $PSScriptRoot '..\obj\perf44')).FullName
if (!$TestRoot) {
    $env:TEMP = $env:TMP = $out
    & "$PSScriptRoot\isolated.ps1" -TestScript $PSCommandPath -TestArgs @('-Exe', $Exe, '-Seconds', "$Seconds")
    exit $LASTEXITCODE
}
$env:TEMP = $env:TMP = $TestRoot
$env:ZAPRETLAUNCHER_DEMO = '1'
Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase, System.Windows.Forms
if (![Windows.SystemParameters]::ClientAreaAnimation) { throw 'Windows animation effects disabled. No comparison possible.' }
$work = (New-Item -ItemType Directory -Path (Join-Path $TestRoot 'app')).FullName
$copy = Join-Path $work 'ZapretLauncher.exe'
Copy-Item -LiteralPath $Exe -Destination $copy
[void][IO.Directory]::CreateDirectory((Join-Path $work 'zapret'))
Set-Content (Join-Path $work 'zapret\general.bat') '@echo off'
$asm = [Reflection.Assembly]::LoadFile($copy)
$sf = [Reflection.BindingFlags]'Static, Public, NonPublic'
$instance = [Reflection.BindingFlags]'Instance, Public, NonPublic'
$type = $asm.GetType('ZapretLauncher.Launcher', $true)
if (!$type.GetField('DemoMode', $sf).GetValue($null)) { throw 'Demo mode required' }
$app = [Windows.Application]::new()
$app.ShutdownMode = 'OnExplicitShutdown'
$app.Resources.MergedDictionaries.Add([Windows.Markup.XamlReader]::Load($asm.GetManifestResourceStream('styles.xaml')))
$cfg = $asm.GetType('ZapretLauncher.Config').GetMethod('Load', $sf).Invoke($null, $null)
$cfg.Language = 'ru'; $cfg.Theme = 'dark'; $cfg.Accent = 'teal'; $cfg.Transparent = $false
$cfg.OnboardingDone = $true; $cfg.WindowMaximized = $false; $cfg.Scale = 100
$cfg.WindowWidth = 1240; $cfg.WindowHeight = 760; $cfg.Strategy = 'general.bat'
$cfg.LastSeenVersion = $asm.GetType('ZapretLauncher.AppVersion').GetField('Value').GetValue($null)
$server = [Activator]::CreateInstance($asm.GetType('ZapretLauncher.VpnServer'))
$server.Name = 'Demo'; $server.Link = 'vless://x@example.invalid:443'
$cfg.VpnServers.Add($server)
$cfg.VpnSelected = 0; $cfg.VpnHelpDone = $true; $cfg.HomeRoutesCollapsed = $false
$cfg.VpnApps.Add('Demo.exe'); $cfg.VpnApps.Add('Work.exe')
$asm.GetType('ZapretLauncher.I18n').GetMethod('Init', $sf).Invoke($null, @('ru'))
$asm.GetType('ZapretLauncher.Theme').GetMethod('Apply', $sf).Invoke($null, @('dark', $false, 'teal', $false))
$launcher = [Activator]::CreateInstance($type, $instance, $null, @($false, $cfg), $null)
function Read-Field([string]$name) { return ,$type.GetField($name, $instance).GetValue($launcher) }
function Invoke-Launcher([string]$method) { $type.GetMethod($method, $instance).Invoke($launcher, [object[]]$args) }
function Wait-Dispatcher([int]$ms) {
    $frame = [Windows.Threading.DispatcherFrame]::new()
    $timer = [Windows.Threading.DispatcherTimer]::new()
    $timer.Interval = [TimeSpan]::FromMilliseconds($ms)
    $timer.Add_Tick({ $timer.Stop(); $frame.Continue = $false }.GetNewClosure())
    $timer.Start()
    [Windows.Threading.Dispatcher]::PushFrame($frame)
}
$window = Read-Field 'window'
$process = [Diagnostics.Process]::GetCurrentProcess()
$cores = [Environment]::ProcessorCount
try {
    Wait-Dispatcher 1500
    if (!$window.IsVisible -or !$window.IsLoaded) { throw 'No visible WPF window' }
    $type.GetField('vpnRunning', $instance).SetValue($launcher, $true)
    $type.GetField('vpnActive', $instance).SetValue($launcher, (Invoke-Launcher 'VpnKey'))
    $type.GetField('vpnVerifiedMs', $instance).SetValue($launcher, 125)
    $siteType = $asm.GetType('ZapretLauncher.SiteResult')
    $sites = [Activator]::CreateInstance([Collections.Generic.List``1].MakeGenericType($siteType))
    foreach ($name in 'Discord','YouTube','Telegram') {
        $site = [Activator]::CreateInstance($siteType)
        $site.Name = $name; $site.Ok = $true; $site.Ms = 120; $site.CheckedAt = [DateTime]::UtcNow
        $sites.Add($site)
    }
    $type.GetField('siteResults', $instance).SetValue($launcher, $sites)
    Invoke-Launcher 'BuildSitePanel'
    Invoke-Launcher 'UpdateCardState' 'on'
    Invoke-Launcher 'UpdateGreeting'
    $rates = [Collections.Generic.List[double]]::new()
    $rates.AddRange([double[]](0.7,1.3,1.1,2.4,1.7,1.2,0.7,2.2,1.9,3.8,2.8,1.5,2.3))
    Invoke-Launcher 'RenderHomeTrace' 'HomeNet' $rates
    Invoke-Launcher 'RenderHomeTrace' 'HomeVpn' $rates
    Wait-Dispatcher 2000
    $wave = (Read-Field 'waveUpper').RenderTransform
    $pulses = Read-Field 'routePulses'
    if ($pulses.Count -ne 2 -or (Read-Field 'mascotMood') -ne 'happy') { throw 'Unexpected demo scene' }
    $samples = foreach ($moving in $false,$true,$true,$false) {
        $cfg.ReduceMotion = !$moving
        [void](Invoke-Launcher 'RefreshMotionControls')
        [void](Invoke-Launcher 'RefreshHomeActivity')
        Wait-Dispatcher 1000
        if ((Read-Field 'wavesPlaying') -ne $moving -or $pulses[0].HasAnimatedProperties -ne $moving) { throw 'Unexpected motion state' }
        $x = $wave.X
        $process.Refresh()
        $cpu = $process.TotalProcessorTime
        $ws = $process.WorkingSet64
        $privateBytes = $process.PrivateMemorySize64
        $clock = [Diagnostics.Stopwatch]::StartNew()
        Wait-Dispatcher ($Seconds * 1000)
        $clock.Stop()
        $process.Refresh()
        $used = ($process.TotalProcessorTime - $cpu).TotalSeconds
        $pct = 100 * $used / $clock.Elapsed.TotalSeconds
        if (([Math]::Abs($x - $wave.X) -gt 0.0001) -ne $moving) { throw 'Unexpected wave displacement' }
        $sample = [PSCustomObject]@{
            Motion = $moving; Seconds = $clock.Elapsed.TotalSeconds; CpuSeconds = $used
            CpuOneCorePct = $pct; CpuSystemPct = $pct / $cores
            StartWorkingMiB = $ws / 1MB; EndWorkingMiB = $process.WorkingSet64 / 1MB
            StartPrivateMiB = $privateBytes / 1MB; EndPrivateMiB = $process.PrivateMemorySize64 / 1MB
        }
        Write-Host ($sample | ConvertTo-Json -Compress)
        $sample
    }
    $result = [PSCustomObject]@{
        Version = $cfg.LastSeenVersion; Sha256 = (Get-FileHash $copy).Hash
        LogicalProcessors = $cores; RenderTier = [Windows.Media.RenderCapability]::Tier -shr 16
        Width = $window.ActualWidth; Height = $window.ActualHeight; Samples = $samples
    }
    $result | ConvertTo-Json -Depth 4 | Set-Content -Encoding UTF8 (Join-Path $out 'results.json')
} finally {
    (Read-Field 'tray').Visible = $false
}
exit 0
