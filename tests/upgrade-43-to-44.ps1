param(
    [Parameter(Mandatory)][string]$BeforeSetup,
    [Parameter(Mandatory)][string]$AfterSetup,
    [ValidateSet('4.3.0', '4.1.4')][string]$BeforeVersion = '4.3.0'
)

# Disposable hosted runner only. Neither setup starts the launcher in silent mode on a clean machine.
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or
    $env:RUNNER_OS -ne 'Windows' -or $PSVersionTable.PSEdition -ne 'Desktop' -or ![Environment]::Is64BitProcess -or
    !(New-Object Security.Principal.WindowsPrincipal ([Security.Principal.WindowsIdentity]::GetCurrent())).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Use 64-bit Windows PowerShell on a disposable GitHub-hosted Windows runner with administrator access.'
}

$root = 'C:\ZapretLauncher'
$exe = Join-Path $root 'ZapretLauncher.exe'
$key = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\ZapretLauncher'
$links = foreach ($folder in 'DesktopDirectory', 'Programs') {
    Join-Path ([Environment]::GetFolderPath($folder)) 'Zapret Launcher.lnk'
}
foreach ($path in @($root, $key) + $links) {
    if (Test-Path -LiteralPath $path) { throw "Expected a clean runner, found $path." }
}

function Install-AndCheck([string]$setup, [string]$expected) {
    $file = Get-Item -LiteralPath $setup
    if ($file.VersionInfo.ProductVersion -ne $expected) { throw "Expected setup $expected, got $($file.VersionInfo.ProductVersion)." }
    $process = Start-Process -FilePath $file.FullName -ArgumentList '/S' -WindowStyle Hidden -PassThru -Wait
    if ($process.ExitCode -ne 0) { throw "Setup $expected exited with code $($process.ExitCode)." }
    if ((Get-Item -LiteralPath $exe).VersionInfo.ProductVersion -ne $expected) { throw "Expected installed version $expected." }

    $package = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes($file.FullName))
    $payload = $package.GetManifestResourceStream('ZapretLauncher.exe')
    try { $expectedHash = (Get-FileHash -InputStream $payload -Algorithm SHA256).Hash }
    finally { $payload.Dispose() }
    if ((Get-FileHash -LiteralPath $exe).Hash -ne $expectedHash) { throw "Installed EXE differs from setup $expected." }

    $registration = Get-ItemProperty -LiteralPath $key
    if ($registration.DisplayVersion -ne $expected -or $registration.InstallLocation -ne $root) { throw 'Incorrect installation record.' }
    $shell = New-Object -ComObject WScript.Shell
    foreach ($link in $links) {
        if (!(Test-Path -LiteralPath $link) -or $shell.CreateShortcut($link).TargetPath -ne $exe) { throw "Invalid shortcut $link." }
    }
    Write-Output "OK: $expected installed to $root, payload, registry and both shortcuts verified."
}

Install-AndCheck $BeforeSetup $BeforeVersion
$oldHash = (Get-FileHash -LiteralPath $exe).Hash

# Use the previous version's serializer in a separate process to release its EXE before upgrading.
& "$PSHOME\powershell.exe" -NoProfile -NonInteractive -Command {
    $ErrorActionPreference = 'Stop'
    $assembly = [Reflection.Assembly]::LoadFile('C:\ZapretLauncher\ZapretLauncher.exe')
    $config = $assembly.CreateInstance('ZapretLauncher.Config')
    $config.Theme = 'light'
    $config.Scale = 115
    $config.MySites.Add('upgrade.example.org')
    $config.Save()
}
if ($LASTEXITCODE -ne 0) { throw "Failed to save settings using $BeforeVersion." }
$settings = Join-Path $root 'launcher.json'
$list = Join-Path $root 'zapret\lists\list-general-user.txt'
[IO.Directory]::CreateDirectory((Split-Path -Parent $list)) | Out-Null
Set-Content -LiteralPath $list -Value 'preserved.example.org' -Encoding Ascii
$settingsHash = (Get-FileHash -LiteralPath $settings).Hash
$listHash = (Get-FileHash -LiteralPath $list).Hash

Install-AndCheck $AfterSetup '4.4.0'
if ((Get-FileHash -LiteralPath "$exe.setup-prev").Hash -ne $oldHash) { throw 'Previous EXE was not retained.' }
if ((Get-FileHash -LiteralPath $settings).Hash -ne $settingsHash) { throw 'Settings changed during the upgrade.' }
if ((Get-FileHash -LiteralPath $list).Hash -ne $listHash) { throw 'User list changed during the upgrade.' }
$assembly = [Reflection.Assembly]::LoadFile($exe)
$config = $assembly.GetType('ZapretLauncher.Config', $true).GetMethod('Load').Invoke($null, $null)
if ($config.Theme -ne 'light' -or $config.Scale -ne 115 -or $config.MySites -notcontains 'upgrade.example.org') {
    throw "4.4.0 could not read the $BeforeVersion settings."
}
Write-Output "OK: $BeforeVersion -> 4.4.0 preserved the previous EXE, settings and user list. 4.4.0 loaded the saved settings."
