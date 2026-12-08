param(
    [Parameter(Mandatory)][switch]$DedicatedVm,
    [Parameter(Mandatory)][string]$LegacyZip,
    [Parameter(Mandatory)][string]$NewZip,
    [Parameter(Mandatory)][uri]$ProbeUrl,
    [string]$Exe = (Join-Path $PSScriptRoot '..\dist\ZapretLauncher.exe')
)

$ErrorActionPreference = 'Stop'
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = New-Object Security.Principal.WindowsPrincipal $identity
if (!$DedicatedVm -or !$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run this test as administrator on a dedicated Windows test VM.'
}
if ($ProbeUrl.Scheme -ne 'https' -or !$ProbeUrl.IsAbsoluteUri) { throw 'Supply an absolute HTTPS probe URL.' }
if ((Get-Process winws, winws2 -ErrorAction SilentlyContinue) -or
    (Get-Service zapret, WinDivert, WinDivert14 -ErrorAction SilentlyContinue)) {
    throw 'The VM must have no active bypass engines or registered zapret/WinDivert services.'
}

Add-Type -AssemblyName System.IO.Compression.FileSystem, PresentationFramework, PresentationCore, WindowsBase, System.Xaml
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
$root = [IO.Directory]::CreateDirectory((Join-Path ([IO.Path]::GetTempPath()) ('flowseal-live-' + [guid]::NewGuid().ToString('N')))).FullName
$launcher = Join-Path $root 'ZapretLauncher.exe'
Copy-Item -LiteralPath $Exe -Destination $launcher
$assembly = [Reflection.Assembly]::LoadFile($launcher)
$zapret = $assembly.GetType('ZapretLauncher.Zapret', $true)
$paths = $assembly.GetType('ZapretLauncher.Paths', $true)
$flags = [Reflection.BindingFlags]'Public, NonPublic, Static'

function Call-Zapret([string]$name) {
    $values = New-Object object[] $args.Count
    for ($i = 0; $i -lt $args.Count; $i++) {
        if ($null -ne $args[$i]) { $values[$i] = $args[$i].PSObject.BaseObject }
    }
    $zapret.GetMethod($name, $flags).Invoke($null, $values)
}

function Get-Package([string]$zip, [string]$expectedVersion) {
    $staging = Join-Path $root ('unpack-' + $expectedVersion)
    [IO.Compression.ZipFile]::ExtractToDirectory((Resolve-Path -LiteralPath $zip).Path, $staging)
    $dir = Call-Zapret DistributionDirectory $staging
    if (!$dir -or (Call-Zapret VersionOf $dir) -ne $expectedVersion) {
        throw "Expected a complete Flowseal $expectedVersion archive."
    }
    $dir
}

function Test-Engine([string]$engine, [string]$phase) {
    if (@(Call-Zapret Winws | Where-Object ProcessName -eq $engine).Count -ne 1) {
        throw "Expected one launcher-owned $engine process."
    }
    $request = [Net.WebRequest]::Create($ProbeUrl)
    $request.Proxy = $null
    $request.Timeout = 15000
    $response = $request.GetResponse()
    try { Write-Host "$phase - $engine - HTTP $([int]$response.StatusCode)" }
    finally { $response.Dispose() }
}

function Stop-Engine {
    (Call-Zapret Stop $true).GetAwaiter().GetResult()
    if (@(Call-Zapret Winws).Count -ne 0) { throw 'The launcher-owned engine remained running after stop.' }
}

$current = $paths.GetField('Zapret', $flags).GetValue($null)
Add-Type -TypeDefinition @'
using System;
using System.Reflection;
using System.Threading.Tasks;

public static class FlowsealActivation
{
    public static Func<string, Task> Create(Type zapret, bool injectFailure)
    {
        const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        var start = zapret.GetMethod("Start", flags);
        var version = zapret.GetProperty("LocalVersion", flags);
        return async strategy =>
        {
            await ((Task)start.Invoke(null, new object[] { strategy, false }));
            if (injectFailure && (string)version.GetValue(null, null) == "2.0.0")
                throw new InvalidOperationException("Injected activation failure.");
        };
    }
}
'@
try {
    $legacy = Get-Package $LegacyZip '1.10.4'
    $new = Get-Package $NewZip '2.0.0'
    $cfg = [Activator]::CreateInstance($assembly.GetType('ZapretLauncher.Config', $true))
    $activate = [FlowsealActivation]::Create($zapret, $false)
    $failActivation = [FlowsealActivation]::Create($zapret, $true)
    (Call-Zapret InstallPrepared $legacy '1.10.4' $cfg $activate).GetAwaiter().GetResult()
    (Call-Zapret Start 'general.bat' $false).GetAwaiter().GetResult()
    Test-Engine 'winws' 'Legacy'
    $failed = $false
    try {
        (Call-Zapret InstallPrepared $new '2.0.0' $cfg $failActivation).GetAwaiter().GetResult()
    }
    catch {
        if ($_.Exception.GetBaseException().Message -ne 'Injected activation failure.') { throw }
        $failed = $true
    }
    if (!$failed -or (Call-Zapret VersionOf $current) -ne '1.10.4') {
        throw 'A failed upgrade did not restore Flowseal 1.10.4.'
    }
    Test-Engine 'winws' 'Recovered from failed upgrade'
    (Call-Zapret InstallPrepared $new '2.0.0' $cfg $activate).GetAwaiter().GetResult()
    Test-Engine 'winws2' 'Upgrade while running'

    Stop-Engine
    (Call-Zapret Start 'general.bat' $false).GetAwaiter().GetResult()
    Test-Engine 'winws2' 'Restart'
    (Call-Zapret Rollback $cfg $activate).GetAwaiter().GetResult()
    if ((Call-Zapret VersionOf $current) -ne '1.10.4') { throw 'Rollback did not restore Flowseal 1.10.4.' }
    Test-Engine 'winws' 'Rollback while running'
    Stop-Engine
}
finally {
    (Call-Zapret Stop $true).GetAwaiter().GetResult()
    Write-Host "Test files and logs: $root"
}
