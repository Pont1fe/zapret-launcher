param(
    [string]$Exe = (Join-Path $PSScriptRoot '..\dist\ZapretLauncher.exe'),
    [Parameter(Mandatory)][string]$VpnCore
)

$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or
    !(New-Object Security.Principal.WindowsPrincipal ([Security.Principal.WindowsIdentity]::GetCurrent())).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'This test requires a disposable GitHub-hosted Windows runner with administrator access.'
}
$assembly = [Reflection.Assembly]::LoadFile((Resolve-Path -LiteralPath $Exe).Path)
$vpn = $assembly.GetType('ZapretLauncher.Vpn', $true)
$interface = $vpn.GetField('InterfaceName').GetRawConstantValue()
if (Get-NetAdapter -Name $interface,ZapretTestDirect,ZapretTestReplacement -ErrorAction SilentlyContinue) {
    throw 'A test adapter already exists.'
}

$work = Join-Path $env:RUNNER_TEMP ('wfp-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
$processes = [Collections.Generic.List[Diagnostics.Process]]::new()
$core = (Resolve-Path -LiteralPath $VpnCore).Path
$protected = Join-Path $work 'Protected.exe'
$ordinary = Join-Path $work 'Ordinary.exe'
$directPort = 31811
$tunnelPort = 31812
$peerPort = 31813
$directLog = Join-Path $work 'direct.log'
$tunnelLog = Join-Path $work 'tunnel.log'
$firewall = $assembly.GetType('ZapretLauncher.VpnFirewall', $true)
$apply = $firewall.GetMethod('ApplyScoped')
$holds = $firewall.GetMethod('ApplyWithHolds', [Reflection.BindingFlags]'Static,NonPublic,Public')
if (!$holds) { throw 'Per-app hold API missing.' }
$luid = $firewall.GetMethod('TunnelLuid')
$policyApplied = $false

function Wait-For([string]$what, [scriptblock]$condition) {
    for ($i = 0; $i -lt 100; $i++) {
        if (& $condition) { return }
        Start-Sleep -Milliseconds 150
    }
    throw "Timed out waiting for $what."
}

function Start-TestProcess([string]$file, [string[]]$arguments, [string]$stderr) {
    $argsQuoted = $arguments | ForEach-Object { '"' + $_ + '"' }
    $redirect = @{}
    if ($stderr) { $redirect.RedirectStandardError = $stderr }
    $p = Start-Process -FilePath $file -ArgumentList $argsQuoted -WorkingDirectory $work -WindowStyle Hidden -PassThru @redirect
    $processes.Add($p)
    return $p
}

function Stop-TestProcess($p) {
    if (!$p.HasExited) { Stop-Process -Id $p.Id }
    if (!$p.WaitForExit(5000)) { throw "Test process did not exit: $($p.Id)." }
}

function Start-Tunnel([string]$alias, [string[]]$addresses, [string[]]$routes, [int]$port) {
    $config = Join-Path $work "$alias.json"
    $log = Join-Path $work "$alias.log"
    @{
        log = @{ level = 'info'; output = $log }
        inbounds = @(@{ type = 'tun'; interface_name = $alias; address = $addresses; auto_route = $true; route_address = $routes; stack = 'system' })
        outbounds = @(@{ type = 'direct'; tag = 'direct' })
        route = @{ rules = @(@{ action = 'route'; outbound = 'direct'; override_address = '127.0.0.1'; override_port = $port }) }
    } | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $config -Encoding utf8NoBOM
    & $core check -c $config
    if ($LASTEXITCODE -ne 0) { throw "Invalid test tunnel config for $alias." }
    $p = Start-TestProcess $core @('run','-c',$config)
    foreach ($route in $routes) {
        Wait-For "$alias route $route" {
            if ($p.HasExited) { throw "$alias exited: $(Get-Content -LiteralPath $log -Tail 10 -ErrorAction SilentlyContinue)" }
            Get-NetRoute -InterfaceAlias $alias -DestinationPrefix $route -ErrorAction SilentlyContinue
        }
    }
    return $p
}

function Start-ProfileTunnel([bool]$missing) {
    $flags = [Reflection.BindingFlags]'Static,Public,NonPublic'
    $serverType = $assembly.GetType('ZapretLauncher.VpnServer', $true)
    $profileType = $assembly.GetType('ZapretLauncher.VpnAppProfile', $true)
    $main = [Activator]::CreateInstance($serverType)
    $main.Link = 'vless://11111111-1111-1111-1111-111111111111@192.0.2.1:443?security=tls'
    $pin = [Activator]::CreateInstance($serverType)
    $pin.Link = 'vless://22222222-2222-2222-2222-222222222222@192.0.2.2:443?security=tls'
    $profile = [Activator]::CreateInstance($profileType)
    $profile.App = $protected
    $profile.Server = $profileType.GetMethod('ServerId', $flags).Invoke($null, [object[]]@($pin.Link))
    $profiles = [Array]::CreateInstance($profileType, 1)
    $profiles[0] = $profile
    $available = [Array]::CreateInstance($serverType, [int](!$missing))
    if (!$missing) { $available[0] = $pin }
    $argsForConfig = [object[]]@($main, 'split', [string[]]@(), [string[]]@(), $null, $null, 0, $null, $null)
    $argsForConfig[4] = $profiles; $argsForConfig[5] = $available
    $config = $vpn.GetMethod('BuildProfileConfig', $flags).Invoke($null, $argsForConfig) | ConvertFrom-Json -AsHashtable
    $config.log.output = Join-Path $work "app-profiles-$missing.log"
    $config.inbounds[0].route_address = $hostRoutes
    # Local echo peers stand in for external routes. Keep the generated match, order and reject rules.
    # The fixture probes IP literals and replaces the VPN with local echo peers.
    $config.dns.servers = @($config.dns.servers | Where-Object tag -eq 'local')
    $config.outbounds = @(@{ type = 'direct'; tag = 'direct' }, @{ type = 'direct'; tag = 'proxy' })
    if (!$missing) {
        $config.outbounds += @{ type = 'direct'; tag = 'app-out-0' }
        $rule = $config.route.rules | Where-Object { $_.outbound -eq 'app-out-0' } | Select-Object -First 1
        if (!$rule) { throw 'Pinned outcome missing from launcher-generated rules' }
        $rule.override_address = '127.0.0.1'
        $rule.override_port = $tunnelPort
    }
    $config.route.rules += @{ ip_cidr = $hostRoutes; action = 'route'; outbound = 'direct'; override_address = '127.0.0.1'; override_port = $directPort }
    $file = Join-Path $work "app-profiles-$missing.json"
    $config | ConvertTo-Json -Depth 25 | Set-Content -LiteralPath $file -Encoding utf8NoBOM
    & $core check -c $file
    if ($LASTEXITCODE -ne 0) { throw 'Invalid launcher-generated app profile configuration' }
    $stderr = Join-Path $work "app-profiles-$missing.stderr"
    $p = Start-TestProcess $core @('run','-c',$file) $stderr
    foreach ($route in $hostRoutes) {
        Wait-For "$interface profile route $route" {
            if ($p.HasExited) {
                $detail = Get-Content -LiteralPath $stderr,$config.log.output -Tail 15 -ErrorAction SilentlyContinue
                throw "Profile core exited with code $($p.ExitCode): $($detail -join [Environment]::NewLine)"
            }
            Get-NetRoute -InterfaceAlias $interface -DestinationPrefix $route -ErrorAction SilentlyContinue
        }
    }
    return $p
}

function Wait-TunnelTraffic([string]$expectedLog) {
    foreach ($address in $targets) {
        Wait-For "$address routing to the test peer" {
            $token = [guid]::NewGuid().ToString('N')
            & $ordinary $address $peerPort 'tcp' $token
            ($LASTEXITCODE -eq 0) -and ((Get-Content -LiteralPath $expectedLog -ErrorAction SilentlyContinue) -contains $token)
        }
    }
}

function Check-Traffic([string]$file, [string]$address, [string]$protocol, [string]$expectedLog) {
    $token = [guid]::NewGuid().ToString('N')
    & $file $address $peerPort $protocol $token
    $ok = $LASTEXITCODE -eq 0
    if ($ok -ne [bool]$expectedLog) { throw "$address $protocol $([IO.Path]::GetFileName($file)) expected connectivity $([bool]$expectedLog), got $ok." }
    foreach ($log in $directLog, $tunnelLog) {
        $seen = (Get-Content -LiteralPath $log -ErrorAction SilentlyContinue) -contains $token
        if ($seen -ne ($expectedLog -eq $log)) { throw "$address $protocol unexpected receipt in $log ($seen)." }
    }
}

try {
    $compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
    & $compiler /nologo "/out:$protected" (Join-Path $PSScriptRoot 'VpnFirewallProbe.cs')
    if ($LASTEXITCODE -ne 0) { throw 'Probe build failed.' }
    Copy-Item -LiteralPath $protected -Destination $ordinary
    foreach ($peer in @(@($directPort, $directLog), @($tunnelPort, $tunnelLog))) {
        $ready = "$($peer[1]).ready"
        $listener = Start-TestProcess $ordinary @('listen', $peer[0], $peer[1], $ready)
        Wait-For "peer $($peer[0])" { (Test-Path $ready) -and !$listener.HasExited }
    }

    $targets = @('198.51.100.42', '2001:db8::42')
    $hostRoutes = @('198.51.100.42/32', '2001:db8::42/128')
    $firstAddresses = @('172.31.255.1/30', 'fd42:7a71:4::1/126')
    $direct = Start-Tunnel 'ZapretTestDirect' @('172.31.255.5/30', 'fd42:7a71:5::1/126') @('198.51.100.0/24', '2001:db8::/64') $directPort
    foreach ($address in $targets) {
        foreach ($protocol in 'tcp', 'udp') { Check-Traffic $protected $address $protocol $directLog }
        Write-Host "$address TCP and UDP baseline passed."
    }

    foreach ($missing in $false, $true) {
        $profileCore = Start-ProfileTunnel $missing
        Wait-For 'profile VPN LUID' { $luid.Invoke($null, $null) -ne 0 }
        $policyApplied = $true
        $apply.Invoke($null, [object[]]@($true, $luid.Invoke($null, $null), [string[]]@($protected)))
        Wait-TunnelTraffic $directLog
        foreach ($address in $targets) {
            foreach ($protocol in 'tcp', 'udp') {
                Check-Traffic $ordinary $address $protocol $directLog
                Check-Traffic $protected $address $protocol $(if ($missing) { '' } else { $tunnelLog })
            }
        }
        Stop-TestProcess $profileCore
        Wait-For 'profile VPN adapter cleanup' { $luid.Invoke($null, $null) -eq 0 }
        $apply.Invoke($null, [object[]]@($false, [ulong]0, $null))
        $policyApplied = $false
    }
    Write-Host 'Launcher-generated routing isolated the pinned app for IPv4 and IPv6.'
    $tunnel = Start-Tunnel $interface $firstAddresses $hostRoutes $tunnelPort
    Wait-TunnelTraffic $tunnelLog
    Wait-For 'first VPN LUID' { $luid.Invoke($null, $null) -ne 0 }
    $firstId = $luid.Invoke($null, $null)
    $policyApplied = $true
    $apply.Invoke($null, [object[]]@($true, $firstId, [string[]]@($protected)))
    function Start-EstablishedFlows {
        foreach ($address in $targets) {
            foreach ($protocol in 'tcp', 'udp') { Check-Traffic $protected $address $protocol $tunnelLog }
            $token = [guid]::NewGuid().ToString('N')
            $ready = Join-Path $work "$token.ready"
            $signal = Join-Path $work "$token.send"
            $held = Start-TestProcess $protected @($address, $peerPort, 'hold', $token, $ready, $signal, "$token-after")
            Wait-For "$address established TCP" { (Test-Path $ready) -and !$held.HasExited }
            if ((Get-Content $tunnelLog) -notcontains $token) { throw "$address held TCP did not use the tunnel." }
            @{ address = $address; process = $held; signal = $signal; token = "$token-after" }
        }
    }

    # Both programs are protected. A pending IP check must affect only one.
    $scope42 = [string[]]@($protected, $ordinary)
    $open42 = @(Start-EstablishedFlows)
    $holds.Invoke($null, [object[]]@($true, $firstId, $scope42, [string[]]@($protected)))
    foreach ($session in $open42) { New-Item -ItemType File -Path $session.signal | Out-Null }
    foreach ($session in $open42) {
        if (!$session.process.WaitForExit(5000) -or $session.process.ExitCode -ne 1 -or
            ((Get-Content $directLog,$tunnelLog) -contains $session.token)) {
            throw "$($session.address) already-open TCP sent data during the IP hold or the probe did not complete."
        }
        Write-Host "$($session.address) held TCP stopped during the IP hold."
    }
    foreach ($address in $targets) {
        foreach ($protocol in 'tcp', 'udp') {
            Check-Traffic $protected $address $protocol ''
            Check-Traffic $ordinary $address $protocol $tunnelLog
        }
    }
    $holds.Invoke($null, [object[]]@($true, $firstId, $scope42, [string[]]@()))
    foreach ($address in $targets) {
        foreach ($protocol in 'tcp', 'udp') { Check-Traffic $protected $address $protocol $tunnelLog }
    }
    $holds.Invoke($null, [object[]]@($true, $firstId, $scope42, [string[]]@($protected)))
    foreach ($address in $targets) {
        foreach ($protocol in 'tcp', 'udp') { Check-Traffic $protected $address $protocol '' }
    }
    $apply.Invoke($null, [object[]]@($true, $firstId, [string[]]@($protected)))
    $sessions = @(Start-EstablishedFlows)

    Stop-TestProcess $tunnel
    Wait-For 'crashed VPN to disappear' { $luid.Invoke($null, $null) -eq 0 }
    foreach ($session in $sessions) { New-Item -ItemType File -Path $session.signal | Out-Null }
    foreach ($address in $targets) {
        foreach ($protocol in 'tcp', 'udp') {
            Check-Traffic $protected $address $protocol ''
            Check-Traffic $ordinary $address $protocol $directLog
        }
        Write-Host "$address TCP and UDP scoped protection passed after crash."
    }
    foreach ($session in $sessions) {
        if (!$session.process.WaitForExit(5000) -or $session.process.ExitCode -ne 1 -or
            ((Get-Content $directLog,$tunnelLog) -contains $session.token)) {
            throw "$($session.address) already-open TCP sent data after the crash or the probe did not complete."
        }
        Write-Host "$($session.address) held TCP stopped after crash."
    }

    $replacement = Start-Tunnel 'ZapretTestReplacement' @('172.31.255.9/30', 'fd42:7a71:6::1/126') $hostRoutes $tunnelPort
    # Windows can retain the crashed device name even after the adapter disappears.
    Wait-TunnelTraffic $tunnelLog
    $replacementAdapter = Get-NetAdapter -Name ZapretTestReplacement
    Add-Type -Namespace WfpTest -Name Native -MemberDefinition '[DllImport("iphlpapi.dll")] public static extern uint ConvertInterfaceIndexToLuid(uint index, out ulong luid);'
    [uint64]$secondId = 0
    $errorCode = [WfpTest.Native]::ConvertInterfaceIndexToLuid($replacementAdapter.ifIndex, [ref]$secondId)
    if ($errorCode -ne 0 -or $secondId -eq 0) { throw "Replacement LUID lookup failed: $errorCode." }
    if ($secondId -eq $firstId) { throw 'The replacement reused the original LUID.' }
    Write-Host "VPN adapter LUID changed from $firstId to $secondId."
    foreach ($address in $targets) {
        Check-Traffic $ordinary $address 'tcp' $tunnelLog
        Check-Traffic $protected $address 'tcp' ''
    }
    $apply.Invoke($null, [object[]]@($true, [uint64]0, [string[]]@($protected)))
    foreach ($address in $targets) { Check-Traffic $protected $address 'udp' '' }
    $apply.Invoke($null, [object[]]@($true, $secondId, [string[]]@($protected)))
    foreach ($address in $targets) {
        foreach ($protocol in 'tcp', 'udp') { Check-Traffic $protected $address $protocol $tunnelLog }
        Write-Host "$address TCP and UDP recovered on the replacement adapter."
    }
} catch {
    foreach ($name in $interface, 'ZapretTestDirect', 'ZapretTestReplacement') {
        $log = Join-Path $work "$name.log"
        if (Test-Path $log) { Get-Content -LiteralPath $log -Tail 20 | Out-Host }
    }
    throw
} finally {
    try { if ($policyApplied) { $firewall.GetMethod('Clear').Invoke($null, $null) } }
    finally { foreach ($p in $processes) { Stop-TestProcess $p } }
}
