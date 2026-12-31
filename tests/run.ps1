param([string]$Exe = (Join-Path $PSScriptRoot '..\dist\ZapretLauncher.exe'),
      [string]$Setup = (Join-Path (Split-Path $Exe) 'ZapretLauncherSetup.exe'),
      [Parameter(DontShow)][string]$TestRoot)
# Тесты логики лаунчера: вызывают чистые функции собранного exe через reflection.
# Окно не открывается, лаунчер не запускается, winws, VPN, hosts и настройки не трогаются — поэтому тесты безопасно
# запускать и в GitHub Actions, и на компьютере с работающим лаунчером. Не добавляйте сюда вызовы, которые что-то меняют в системе.
# Запуск: powershell -ExecutionPolicy Bypass -File tests\run.ps1   (сначала build.ps1)
$ErrorActionPreference = 'Stop'
if (!$TestRoot) {
    & "$PSScriptRoot\isolated.ps1" -TestScript $PSCommandPath -TestArgs @('-Exe', $Exe, '-Setup', $Setup)
    exit $LASTEXITCODE
}
# Все вспомогательные файлы, включая соседнюю папку для проверки установщика, остаются в одном прогоне.
$env:TEMP = $env:TMP = $TestRoot
Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase, System.Xaml

# exe копируется во временную папку: Paths.Root — папка exe, и всё, что лаунчер мог бы туда записать, останется там.
$work = (New-Item -ItemType Directory -Path (Join-Path $TestRoot 'app')).FullName
Copy-Item -LiteralPath $Exe -Destination (Join-Path $work 'ZapretLauncher.exe')
$asm = [Reflection.Assembly]::LoadFile((Join-Path $work 'ZapretLauncher.exe'))

$script:fails = 0; $script:passed = 0
$all = [Reflection.BindingFlags]'Static, Public, NonPublic'
function TypeOf([string]$name) { $asm.GetType("ZapretLauncher.$name", $true) }
function Call([string]$type, [string]$method) {
    $argv = New-Object object[] $args.Count   # без обёрток PowerShell, иначе reflection не примет List<string>
    for ($i = 0; $i -lt $args.Count; $i++) { if ($null -ne $args[$i]) { $argv[$i] = $args[$i].PSObject.BaseObject } }
    $m = (TypeOf $type).GetMethods($all) | Where-Object { $_.Name -eq $method -and $_.GetParameters().Count -eq $argv.Count } | Select-Object -First 1
    if (-not $m) { throw "$type.$method($($argv.Count)) not found" }
    try { $m.Invoke($null, $argv) } catch { throw (Inner $_.Exception) }
}
function Field([string]$type, [string]$name) { $f = (TypeOf $type).GetField($name, $all); if ($f) { $f.GetValue($null) } else { (TypeOf $type).GetProperty($name, $all).GetValue($null) } }
function Inner([Exception]$e) { while ($e.InnerException) { $e = $e.InnerException }; $e }
function Ok([string]$name) { $script:passed++ }
function Fail([string]$name, [string]$detail) { $script:fails++; "  FAIL $name"; if ($detail) { "       $detail" } }
function Check([string]$name, $got, $want) { if ("$got" -ceq "$want") { Ok $name } else { Fail $name "got:  $got`n       want: $want" } }
function Throws([string]$name, [scriptblock]$code, [string]$part) {
    try { & $code | Out-Null; Fail $name 'no exception' }
    catch { $m = (Inner $_.Exception).Message; if ($m.Contains($part)) { Ok $name } else { Fail $name "message: $m" } }
}
# каждый раздел — отдельно: если в одном что-то упало, остальные всё равно проверяются
function Section([string]$name, [scriptblock]$code) {
    "== $name"
    try { . $code } catch { Fail "$name — раздел прервался" ((Inner $_.Exception).Message + "`n       " + $_.InvocationInfo.PositionMessage) }
}
function B64([string]$s) { [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($s)) }
function List([string[]]$items) { $l = New-Object 'System.Collections.Generic.List[string]'; foreach ($i in $items) { $l.Add($i) }; , $l }

Section 'Снимок сбоя' {
    $queue = (TypeOf Log).GetField('recent', $all).GetValue($null)
    $queue.Clear()
    $now = [Diagnostics.Stopwatch]::GetTimestamp()
    $old = [long]($now - 61 * [Diagnostics.Stopwatch]::Frequency)
    try {
        $queue.Enqueue([System.Collections.Generic.KeyValuePair[long,string]]::new($old, 'старое событие'))
        Call Log Write 'свежее событие'
        Check 'в снимке только свежая запись' ((Call Log Recent) -match '^\[[^\]]+\] свежее событие$') $true
        for ($i = 1; $i -le 513; $i++) {
            $queue.Enqueue([System.Collections.Generic.KeyValuePair[long,string]]::new($now, "событие $i"))
        }
        $lines = (Call Log Recent) -split '\r?\n'
        Check 'снимок ограничен 512 событиями' $lines.Count 512
        Check 'последнее событие сохранено' $lines[-1] 'событие 513'
    }
    finally { $queue.Clear() }
}

Section 'Списки доменов и приложений' {
    Check 'пробелы, запятые, строки' ((Call SitePresets SplitItems "a.com b.com,c.com;d.com`r`ne.com" $true) -join '|') 'a.com|b.com|c.com|d.com|e.com'
    Check 'комментарии и IP из hosts' ((Call SitePresets SplitItems "# list`n0.0.0.0 x.com # tail`n127.0.0.1 y.com`n::1 z.com" $true) -join '|') 'x.com|y.com|z.com'
    Check 'пути с пробелами' ((Call SitePresets SplitItems "`"C:\Program Files\Spotify\Spotify.exe`"`nDiscord" $false) -join '|') 'C:\Program Files\Spotify\Spotify.exe|Discord'
    Check 'пустой текст' (@(Call SitePresets SplitItems '' $true).Count) '0'
    foreach ($c in @(@('https://www.Example.com/path?x#y', 'example.com'), @('*.site.ru', 'site.ru'), @('пример.рф', 'xn--e1afmkfd.xn--p1ai'), @('192.168.1.20', ''),
                     @('localhost', ''), @('a.b.c.co.uk:443', 'a.b.c.co.uk'), @('t.co', 't.co'), @('x.ai', 'x.ai'), @('site.ru.', 'site.ru'), @('bad_domain.com', ''))) {
        Check ("домен " + $c[0]) (Call Zapret NormalizeDomain $c[0]) $c[1]
    }
    foreach ($c in @(@('"C:\Program Files\Spotify\Spotify.exe"', 'Spotify.exe'), @('discord', 'discord.exe'), @('Telegram.EXE', 'Telegram.EXE'), @('  ', ''), @('a|b', ''))) {
        Check ("приложение " + $c[0]) (Call Routes NormalizeApp $c[0]) $c[1]
    }
}

Section 'Готовые наборы' {
    $presets = Field SitePresets All
    $groups = Field SitePresets Groups
    foreach ($p in $presets) {
        foreach ($d in $p.Domains) { if ((Call Zapret NormalizeDomain $d) -cne $d) { Fail "$($p.Name): домен $d" 'не в нормальной форме' } }
        foreach ($a in $p.Apps) { if ((Call Routes NormalizeApp $a) -cne $a) { Fail "$($p.Name): программа $a" 'не в нормальной форме' } }
        if (-not ($groups -contains $p.Group)) { Fail "$($p.Name): вкладка" "неизвестная вкладка $($p.Group)" }
        try { [Windows.Media.ColorConverter]::ConvertFromString($p.Color) | Out-Null } catch { Fail "$($p.Name): цвет" $p.Color }
        if ($p.Domains.Count -eq 0) { Fail "$($p.Name): домены" 'пустой набор' }
    }
    Check 'имена наборов не повторяются' (@($presets | Group-Object Name | Where-Object Count -gt 1).Count) '0'
    Check 'в каждой вкладке есть наборы' (@($groups | Where-Object { $g = $_; -not ($presets | Where-Object Group -eq $g) }).Count) '0'
    $list = List @()
    foreach ($n in 'Instagram', 'Facebook') { foreach ($d in (Call SitePresets Find $n).Domains) { if (-not $list.Contains($d)) { $list.Add($d) } } }
    $insta = Call SitePresets Find 'Instagram'
    Check 'набор включён, если все его домены в списке' (Call SitePresets IsOn $insta $list) 'True'
    $removal = Call SitePresets RemovalSet $insta $list $false
    Check 'при удалении набора общие домены остаются' $removal.Contains('fbcdn.net') 'False'
    Check 'при удалении набора убираются только его домены' $removal.Count '4'
    $list.Remove('instagram.com') | Out-Null
    Check 'без одного домена набор выключен' (Call SitePresets IsOn $insta $list) 'False'
}

Section 'Наборы из репозитория' {
    function Parse([string]$json) { $err = $null; $m = (TypeOf SitePresets).GetMethod('Parse'); $a = [object[]]@($json, $null); $f = $m.Invoke($null, $a); @{ File = $f; Error = $a[1] } }
    function Json($sets, $groups = @('Общение', 'ИИ'), $format = 1) { @{ format = $format; updated = '2026-11-06'; groups = $groups; sets = @($sets) } | ConvertTo-Json -Depth 5 }
    $good = @{ name = 'Test'; group = 'ИИ'; mark = 'T'; color = '#10A37F'; domains = @('test.com', 'cdn-test.net'); apps = @('Test App.exe'); vpnOnly = $true }

    # файл в репозитории — тот, что скачают все лаунчеры: он должен читаться целиком, без пропущенных наборов
    $repoFile = Join-Path $PSScriptRoot '..\presets\sites.json'
    $r = Parse ([IO.File]::ReadAllText($repoFile, [Text.Encoding]::UTF8))
    Check 'presets/sites.json читается' $r.Error ''
    Check 'presets/sites.json: все наборы правильные' ($r.File.Skipped -join ', ') ''
    $builtIn = Field SitePresets BuiltIn
    Check 'presets/sites.json: встроенные наборы на месте' (@($builtIn | Where-Object { $n = $_.Name; -not ($r.File.Sets | Where-Object Name -eq $n) }).Count) '0'
    $rt = Parse (Call SitePresets BuiltInJson '2026-11-06')
    Check 'встроенные наборы → файл → наборы' ("{0} {1} {2}" -f $rt.File.Sets.Count, $rt.File.Skipped.Count, (($rt.File.Groups) -join ',')) "$($builtIn.Count) 0 $((Field SitePresets BuiltInGroups) -join ',')"
    $chat = $rt.File.Sets | Where-Object Name -eq 'ChatGPT'
    Check 'набор переносится полностью' ("{0}|{1}|{2}|{3}|{4}" -f $chat.Group, $chat.Color, ($chat.Domains -join ','), ($chat.Apps -join ','), $chat.VpnOnly) 'ИИ|#10A37F|chatgpt.com,openai.com,oaistatic.com,oaiusercontent.com,chat.com|ChatGPT.exe|True'

    $r = Parse (Json $good)
    Check 'правильный набор' ("{0} {1} {2}" -f $r.File.Sets[0].Name, ($r.File.Sets[0].Apps -join ','), $r.File.Sets[0].VpnOnly) 'Test Test App.exe True'
    Check 'пустая вкладка не показывается' ($r.File.Groups -join ',') 'ИИ'
    Check 'файл новее лаунчера не принимается' ("{0} {1}" -f ($null -eq $r.File), (Parse (Json $good -format 2)).Error) 'False format 2 — новее, чем понимает эта версия лаунчера'
    Check 'не JSON' ((Parse '<html>rate limit</html>').Error.StartsWith('не JSON')) 'True'
    Check 'пустой файл' (Parse '').Error 'пустой или слишком большой файл'
    Check 'без наборов' (Parse (Json @())).Error 'нет вкладок или наборов'
    $bad = @(
        @{ name = 'Домен'; group = 'ИИ'; mark = 'D'; color = '#000000'; domains = @('Https://Bad.com/x') },
        @{ name = 'Вкладка'; group = 'Нет такой'; mark = 'V'; color = '#000000'; domains = @('ok.com') },
        @{ name = 'Цвет'; group = 'ИИ'; mark = 'C'; color = 'red'; domains = @('ok.com') },
        @{ name = 'Программа'; group = 'ИИ'; mark = 'P'; color = '#000000'; domains = @('ok.com'); apps = @('C:\Windows\cmd.exe') },
        @{ name = 'Пусто'; group = 'ИИ'; mark = 'E'; color = '#000000'; domains = @() },
        @{ name = 'Test'; group = 'ИИ'; mark = 'T'; color = '#000000'; domains = @('dup.com') })
    $r = Parse (Json (@($good) + $bad))
    Check 'наборы с ошибками пропускаются, остальные работают' ("{0} | {1}" -f (($r.File.Sets | ForEach-Object Name) -join ','), ($r.File.Skipped -join ',')) 'Test | Домен,Вкладка,Цвет,Программа,Пусто,Test'
    Check 'одни ошибки — файл не принимается' (Parse (Json $bad[0..4])).Error 'ни одного правильного набора'

    # обновление: новые домены включённых наборов дописываются, выключенные наборы не трогаются
    $old = (Parse (Json $good)).File.Sets
    $newer = $good.Clone(); $newer.domains = @('test.com', 'cdn-test.net', 'test.ai'); $newer.apps = @('Test App.exe', 'TestHelper.exe')
    $fresh = (Parse (Json $newer)).File.Sets
    $domains = List 'test.com', 'cdn-test.net', 'other.org'; $apps = List 'test app.exe'
    Check 'новый домен включённого набора' ((Call SitePresets Additions $old $fresh $domains $domains $false) -join ',') 'test.ai'
    Check 'новая программа включённого набора' ((Call SitePresets Additions $old $fresh $domains $apps $true) -join ',') 'TestHelper.exe'
    $domains.Remove('cdn-test.net') | Out-Null
    Check 'выключенный набор не трогается' (@(Call SitePresets Additions $old $fresh $domains $domains $false).Count) '0'
}

Section 'Стратегии' {
    foreach ($c in @(@('general (FAKE TLS AUTO ALT2).bat', 'FAKE TLS AUTO ALT2', 'FA2', '#E0901A', 'FAKE TLS'), @('general.bat', 'Стандартная', 'G', '#3B82F6', 'Основная'),
                     @('general (ALT11).bat', 'ALT11', 'A11', '#7B6CF6', 'ALT'), @('general (SIMPLE FAKE ALT).bat', 'SIMPLE FAKE ALT', 'SA', '#14A37F', 'SIMPLE FAKE'))) {
        Check ("название " + $c[0]) (Call Zapret Title $c[0]) $c[1]
        Check ("значок " + $c[0]) (Call Zapret Badge $c[0]) $c[2]
        Check ("цвет " + $c[0]) (Call Zapret Color $c[0]) $c[3]
        Check ("группа " + $c[0]) (Call Strategies GroupOf $c[0]) $c[4]
    }
}

Section 'Версии' {
    foreach ($c in @(@('1.10.4', '1.10.3', 'True'), @('1.10.3', '1.10.4', 'False'), @('1.10.4', '1.10.4', 'False'), @('1.9.10', '1.9.9', 'True'), @('1.10.4', '', 'True'), @('', '1.0', 'False'))) {
        Check ("новее ли '$($c[0])' чем '$($c[1])'") (Call Util TestNewer $c[0] $c[1]) $c[2]
    }
}

Section 'Ключи VPN' {
    $o = Call Vpn BuildOutbound 'vless://uuid-1@example.com:443?security=reality&sni=www.google.com&pbk=KEY&sid=ab&flow=xtls-rprx-vision&type=tcp#My%20Server'
    Check 'vless reality: тип' $o['type'] 'vless'
    Check 'vless reality: сервер' ("{0}:{1}" -f $o['server'], $o['server_port']) 'example.com:443'
    Check 'vless reality: uuid и flow' ("{0} {1}" -f $o['uuid'], $o['flow']) 'uuid-1 xtls-rprx-vision'
    Check 'vless reality: sni' $o['tls']['server_name'] 'www.google.com'
    Check 'vless reality: ключ' ("{0} {1}" -f $o['tls']['reality']['public_key'], $o['tls']['reality']['short_id']) 'KEY ab'
    Check 'vless reality: отпечаток по умолчанию' $o['tls']['utls']['fingerprint'] 'chrome'
    $o = Call Vpn BuildOutbound 'vless://u@g.example.com:8443?type=grpc&serviceName=svc&security=tls&alpn=h2,http/1.1'
    Check 'vless grpc' ("{0} {1} {2}" -f $o['transport']['type'], $o['transport']['service_name'], ($o['tls']['alpn'] -join ',')) 'grpc svc h2,http/1.1'
    Throws 'неподдерживаемый транспорт' { Call Vpn BuildOutbound 'vless://u@k.example.com:443?type=kcp' } 'не поддерживается'
    $o = Call Vpn BuildOutbound 'trojan://pa%40ss@t.example.com:443?type=ws&path=%2Fws&host=cdn.example.com#T'
    Check 'trojan: пароль' $o['password'] 'pa@ss'
    Check 'trojan: ws' ("{0} {1} {2}" -f $o['transport']['type'], $o['transport']['path'], $o['transport']['headers']['Host']) 'ws /ws cdn.example.com'
    Check 'trojan: TLS всегда' ("{0} {1}" -f $o['tls']['enabled'], $o['tls']['server_name']) 'True cdn.example.com'
    $vm = 'vmess://' + (B64 '{"v":"2","ps":"VM","add":"v.example.com","port":"443","id":"uuid-v","aid":"0","net":"ws","path":"/p","host":"h.example.com","tls":"tls"}')
    $o = Call Vpn BuildOutbound $vm
    Check 'vmess: сервер' ("{0} {1}:{2} {3}" -f $o['type'], $o['server'], $o['server_port'], $o['uuid']) 'vmess v.example.com:443 uuid-v'
    Check 'vmess: ws и TLS' ("{0} {1} {2}" -f $o['transport']['path'], $o['transport']['headers']['Host'], $o['tls']['server_name']) '/p h.example.com h.example.com'
    Check 'vmess: имя из ps' (Call Vpn NameOf $vm) 'VM'
    $o = Call Vpn BuildOutbound ('ss://' + (B64 'aes-256-gcm:secret') + '@1.2.3.4:8388#SS')
    Check 'shadowsocks (SIP002)' ("{0} {1} {2} {3}:{4}" -f $o['type'], $o['method'], $o['password'], $o['server'], $o['server_port']) 'shadowsocks aes-256-gcm secret 1.2.3.4:8388'
    $o = Call Vpn BuildOutbound 'ss://2022-blake3-aes-128-gcm:pass%3D@s.example.com:443'
    Check 'shadowsocks 2022 без base64' ("{0} {1}" -f $o['method'], $o['password']) '2022-blake3-aes-128-gcm pass='
    $o = Call Vpn BuildOutbound ('ss://' + (B64 'chacha20-ietf-poly1305:pw@old.example.net:8443') + '#Old')
    Check 'shadowsocks старого формата' ("{0} {1} {2}:{3}" -f $o['method'], $o['password'], $o['server'], $o['server_port']) 'chacha20-ietf-poly1305 pw old.example.net:8443'
    $o = Call Vpn BuildOutbound 'hy2://pw@h.example.com:8443?sni=s.example.com&obfs=salamander&obfs-password=x#H'
    Check 'hysteria2' ("{0} {1} {2} {3}" -f $o['type'], $o['password'], $o['tls']['server_name'], $o['obfs']['password']) 'hysteria2 pw s.example.com x'
    $o = Call Vpn BuildOutbound 'tuic://uuid-t:pw@tu.example.com:443?congestion_control=cubic&alpn=h3&sni=sn.example.com'
    Check 'tuic' ("{0} {1} {2} {3} {4}" -f $o['type'], $o['uuid'], $o['password'], $o['congestion_control'], ($o['tls']['alpn'] -join ',')) 'tuic uuid-t pw cubic h3'
    Throws 'неизвестная схема' { Call Vpn BuildOutbound 'socks://u@h.example.com:1080' } 'Неизвестный тип ссылки'
    $xh = 'vless://u@x.example.com:443?type=xhttp&security=reality&pbk=K&sid=1&path=%2Fx#X'
    Check 'xhttp идёт через Xray' (Call Vpn NeedsXray $xh) 'True'
    $tcp = 'vless://u@h.example.com:443?type=tcp&security=tls'
    Check 'повтор через Xray доступен для TCP' (Call Vpn AlternateXray $tcp) 'True'
    Check 'повтор не подменяет транспорт XHTTP на TCP' (Call Vpn AlternateXray $xh) 'False'
    Check 'повтор пропускает TCP с HTTP-заголовком' (Call Vpn AlternateXray ($tcp + '&headerType=http')) 'False'
    $probe = (Call Vpn XrayClientConfig $tcp 10809 $true) | ConvertFrom-Json
    Check 'повтор через Xray сохраняет TCP' $probe.outbounds[0].streamSettings.network 'tcp'
    Check 'обычный vless — без Xray' (Call Vpn NeedsXray 'vless://u@h.example.com:443?type=ws') 'False'
    $o = Call Vpn BuildOutbound $xh
    Check 'xhttp: sing-box отдаёт трафик в локальный SOCKS' ("{0} {1}" -f $o['type'], $o['server']) 'socks 127.0.0.1'
    $x = (Call Vpn BuildXrayConfig $xh 10808) | ConvertFrom-Json
    $st = $x.outbounds[0].streamSettings
    Check 'xhttp: настройки Xray' ("{0} {1} {2} {3}" -f $x.inbounds[0].port, $st.network, $st.xhttpSettings.path, $st.realitySettings.publicKey) '10808 xhttp /x K'
    $servers = (Call Vpn Parse "vless://a@h1.example.com:443#One`nмусор`nvless://b@h2.example.com:443").GetAwaiter().GetResult()
    Check 'список ключей: имена' (($servers | ForEach-Object { $_.Name }) -join '|') 'One|h2.example.com:443'
    Throws 'текст без ключей' { (Call Vpn Parse 'просто текст').GetAwaiter().GetResult() } 'Не нашёл ни одной ссылки'
    Throws 'зашифрованная ссылка Happ' { (Call Vpn Parse 'happ://crypt3/abc').GetAwaiter().GetResult() } 'Happ'
    Throws 'ключ AmneziaVPN' { (Call Vpn Parse 'vpn://AAAA_3icabc').GetAwaiter().GetResult() } 'AmneziaVPN'
    Check 'подписка в base64' (Call Vpn DecodeSubscription (B64 "vless://a@h1.example.com:443`nvless://b@h2.example.com:443")) "vless://a@h1.example.com:443`nvless://b@h2.example.com:443"
    Throws 'подписка Clash без серверов' { Call Vpn DecodeSubscription 'proxies: []' } 'нет серверов'
    Throws 'испорченный JSON' { Call Vpn DecodeSubscription '{"outbounds": [' } 'JSON/Clash'
    $info = Call Vpn ParseUserInfo 'upload=1073741824; download=2147483648; total=10737418240; expire=0'
    Check 'сведения о подписке' ("{0} {1} {2}" -f $info.Used, $info.Total, ($null -eq $info.Expire)) '3221225472 10737418240 True'
    $info = Call Vpn ParseUserInfo 'upload=1; download=2; total=0; expire=1795000000000'
    Check 'срок подписки в миллисекундах — без срока, без ошибки' ("{0} {1}" -f $info.Used, ($null -eq $info.Expire)) '3 True'
}

Section 'Подписки с привязкой устройства' {
    Add-Type -AssemblyName System.Net.Http
    $response = [Net.Http.HttpResponseMessage]::new([Net.HttpStatusCode]::OK)
    try {
        $response.Content = [Net.Http.StringContent]::new('ordinary subscription')
        $response.Headers.Add('subscription-userinfo', 'total=1000')
        $receiveInfo = [Action[string]]{ param($value) $script:subscriptionHeader = $value }
        Check 'обычная подписка' ((Call Vpn ReadSubscription $response $receiveInfo).GetAwaiter().GetResult()) 'ordinary subscription'
        Check 'метаданные обычной подписки' $script:subscriptionHeader 'total=1000'
        $response.Headers.Add('x-hwid-not-supported', 'True')
        Check 'заглушка запроса HWID' (Call Vpn SubscriptionFlag $response 'x-hwid-not-supported') $true
        Throws 'заглушка не импортируется' { (Call Vpn ReadSubscription $response $null).GetAwaiter().GetResult() } 'отклонил идентификатор'
        $response.Headers.Add('x-hwid-max-devices-reached', 'true')
        Throws 'лимит устройств' { (Call Vpn ReadSubscription $response $null).GetAwaiter().GetResult() } 'Лимит устройств'
    }
    finally { $response.Dispose() }
}

Section 'Несколько VPN-подписок' {
    $configPath = Field Paths Config
    $legacy = '{"VpnSubscription":"https://first.example/private-a","VpnSubInfo":"total=1000","VpnServers":[{"Name":"Старый","Link":"vless://old"},{"Name":"Ручной","Link":"vless://manual"}],"VpnSelected":1}'
    [IO.File]::WriteAllText($configPath, $legacy)
    try {
        $config = Call Config Load
        Check 'перенос старой подписки' $config.VpnSubscriptions.Count 1
        Check 'перенос сведений о трафике' $config.VpnSubscriptions[0].Info 'total=1000'
        $first = $config.VpnSubscriptions[0]
        $second = [Activator]::CreateInstance((TypeOf VpnSubscription))
        $second.Id = 'second'
        $second.Url = 'https://second.example/private-b#fragment'
        $config.VpnSubscriptions.Add($second)
        $replace = (TypeOf VpnSubscription).GetMethod('ReplaceServers', [Reflection.BindingFlags]'Instance, NonPublic')
        $servers = [Activator]::CreateInstance($config.VpnServers.GetType())
        $config.VpnServers[0].Favorite = $true
        $refreshed = [Activator]::CreateInstance((TypeOf VpnServer))
        $refreshed.Link = $config.VpnServers[0].Link
        $servers.Add($refreshed)
        $replace.Invoke($first, @($config, $servers))
        Check 'при обновлении подписки остаётся отметка избранного' $config.VpnServers[1].Favorite 'True'
        Check 'известный сервер привязан к старой подписке' $config.VpnServers[1].SubscriptionId $first.Id
        $other = [Activator]::CreateInstance((TypeOf VpnServer))
        $other.Name = 'Другой'
        $other.Link = 'vless://other'
        $servers.Clear()
        $servers.Add($other)
        $replace.Invoke($second, @($config, $servers))
        Check 'вторая подписка сохраняет серверы первой и ручной ключ' ($config.VpnServers.Link -join ',') 'vless://manual,vless://old,vless://other'
        Check 'сохраняется текущий ключ' $config.VpnServers[$config.VpnSelected].Link 'vless://manual'
        $servers.Clear()
        $replacement = [Activator]::CreateInstance((TypeOf VpnServer))
        $replacement.Link = 'vless://new'
        $servers.Add($replacement)
        $replace.Invoke($first, @($config, $servers))
        Check 'обновление затрагивает одну подписку' ($config.VpnServers.Link -join ',') 'vless://manual,vless://new,vless://other'
        $safe = Call Report SanitizeVpn 'https://first.example/private-a https://second.example/private-b#fragment' $config
        Check 'в отчёте скрыты ссылки всех подписок' $safe '<подписка> <подписка>'
        $config.VpnSelected = 1
        $config.VpnOn = $true
        $servers.Clear()
        $nextServer = [Activator]::CreateInstance((TypeOf VpnServer))
        $nextServer.Link = 'vless://newest'; $servers.Add($nextServer)
        $replace.Invoke($first, @($config, $servers))
        Check 'активный сервер сохраняется после исчезновения из подписки' $config.VpnServers[$config.VpnSelected].Link 'vless://new'
        Check 'пропавший сервер получает отметку' $config.VpnServers[$config.VpnSelected].MissingFromSubscription 'True'
        $config.VpnServers[2].Favorite = $true
        $config.Save()
        Check 'избранный сервер сохраняется после перезапуска' (Call Config Load).VpnServers[2].Favorite 'True'
        Check 'после перезапуска остаются обе подписки' (Call Config Load).VpnSubscriptions.Count 2
    } finally {
        Remove-Item -LiteralPath $configPath -ErrorAction SilentlyContinue
    }
}

Section 'Подписки Clash и JSON' {
    # каждый сервер становится обычной ссылкой — проверяем, что из неё собирается тот же сервер
    $links = { param($text) $r = Call SubFormats ToLinks $text; if ($null -eq $r) { @() } else { @($r.Split("`n") | Where-Object { $_ }) } }
    $clash = @'
mixed-port: 7890
proxies:
  - name: "🇳🇱 Амстердам"
    type: vless
    server: nl.example.com
    port: 443
    uuid: 11111111-2222-3333-4444-555555555555
    network: tcp
    tls: true
    flow: xtls-rprx-vision
    servername: www.microsoft.com
    client-fingerprint: chrome
    reality-opts:
      public-key: PBKxyz
      short-id: ab12
  - {name: DE ws, type: vmess, server: de.example.com, port: 8443, uuid: 22222222-2222-3333-4444-555555555555, alterId: 0, cipher: auto, tls: true, servername: de.example.com, network: ws, ws-opts: {path: /ray, headers: {Host: cdn.example.com}}}
  - name: trojan-grpc   # комментарий
    type: trojan
    server: tr.example.org
    port: 443
    password: "p@ss:word #1"
    sni: tr.example.org
    network: grpc
    grpc-opts:
      grpc-service-name: gun
  - name: ss
    type: ss
    server: 198.51.100.4
    port: 8388
    cipher: chacha20-ietf-poly1305
    password: secret
  - name: ss-obfs
    type: ss
    server: 198.51.100.5
    port: 8388
    cipher: aes-128-gcm
    password: x
    plugin: obfs
  - name: hy2
    type: hysteria2
    server: hy.example.net
    port: 443
    password: hpw
    sni: hy.example.net
    skip-cert-verify: true
  - name: wg
    type: wireguard
    server: wg.example.net
    port: 51820
proxy-groups:
  - name: auto
    type: url-test
    proxies:
      - "🇳🇱 Амстердам"
'@
    $l = & $links $clash
    Check 'Clash: серверы, которые лаунчер умеет (ss с плагином и wireguard — нет)' $l.Count 5
    $o = Call Vpn BuildOutbound $l[0]
    Check 'Clash vless reality' ("{0} {1}:{2} {3} {4} {5} {6} {7}" -f $o['type'], $o['server'], $o['server_port'], $o['uuid'], $o['flow'], $o['tls']['server_name'], $o['tls']['reality']['public_key'], $o['tls']['reality']['short_id']) 'vless nl.example.com:443 11111111-2222-3333-4444-555555555555 xtls-rprx-vision www.microsoft.com PBKxyz ab12'
    Check 'Clash: имя с флагом и кириллицей' ((Call Vpn Parse $l[0]).GetAwaiter().GetResult()[0].Name) '🇳🇱 Амстердам'
    $o = Call Vpn BuildOutbound $l[1]
    Check 'Clash vmess ws в скобках' ("{0} {1}:{2} {3} {4} {5}" -f $o['type'], $o['server'], $o['server_port'], $o['transport']['path'], $o['transport']['headers']['Host'], $o['tls']['server_name']) 'vmess de.example.com:8443 /ray cdn.example.com de.example.com'
    $o = Call Vpn BuildOutbound $l[2]
    Check 'Clash trojan grpc: пароль со спецзнаками' ("{0} {1} {2} {3}" -f $o['type'], $o['password'], $o['transport']['service_name'], $o['tls']['server_name']) 'trojan p@ss:word #1 gun tr.example.org'
    $o = Call Vpn BuildOutbound $l[3]
    Check 'Clash shadowsocks' ("{0} {1} {2} {3}" -f $o['type'], $o['server'], $o['method'], $o['password']) 'shadowsocks 198.51.100.4 chacha20-ietf-poly1305 secret'
    $o = Call Vpn BuildOutbound $l[4]
    Check 'Clash hysteria2' ("{0} {1} {2} {3}" -f $o['type'], $o['password'], $o['tls']['server_name'], $o['tls']['insecure']) 'hysteria2 hpw hy.example.net True'
    Check 'Clash: прокси списком на том же отступе' (& $links "proxies:`n- {name: a, type: trojan, server: t.example.com, port: 443, password: pw}`n- name: b`n  type: vless`n  server: v.example.com`n  port: 443`n  uuid: u1").Count 2

    $singbox = @'
{"outbounds": [
  {"type": "selector", "tag": "proxy", "outbounds": ["NL"]},
  {"type": "vless", "tag": "NL", "server": "nl.example.com", "server_port": 443, "uuid": "u-nl", "flow": "xtls-rprx-vision",
   "tls": {"enabled": true, "server_name": "www.microsoft.com", "utls": {"enabled": true, "fingerprint": "firefox"}, "reality": {"enabled": true, "public_key": "PBK", "short_id": "01"}}},
  {"type": "trojan", "tag": "TR", "server": "tr.example.org", "server_port": 443, "password": "pw", "tls": {"enabled": true, "server_name": "tr.example.org"},
   "transport": {"type": "ws", "path": "/w", "headers": {"Host": "cdn.example.org"}}},
  {"type": "tuic", "tag": "TU", "server": "tu.example.com", "server_port": 443, "uuid": "u-t", "password": "tp", "congestion_control": "bbr", "tls": {"enabled": true, "server_name": "tu.example.com", "alpn": ["h3"]}},
  {"type": "direct", "tag": "direct"}
]}
'@
    $l = & $links $singbox
    Check 'sing-box: только серверы (selector и direct пропущены)' $l.Count 3
    $o = Call Vpn BuildOutbound $l[0]
    Check 'sing-box vless reality' ("{0} {1} {2} {3} {4}" -f $o['uuid'], $o['flow'], $o['tls']['utls']['fingerprint'], $o['tls']['reality']['public_key'], $o['tls']['reality']['short_id']) 'u-nl xtls-rprx-vision firefox PBK 01'
    $o = Call Vpn BuildOutbound $l[1]
    Check 'sing-box trojan ws' ("{0} {1} {2}" -f $o['password'], $o['transport']['path'], $o['transport']['headers']['Host']) 'pw /w cdn.example.org'
    $o = Call Vpn BuildOutbound $l[2]
    Check 'sing-box tuic' ("{0} {1} {2} {3}" -f $o['uuid'], $o['password'], $o['congestion_control'], ($o['tls']['alpn'] -join ',')) 'u-t tp bbr h3'

    $xray = @'
[{"remarks": "Германия xhttp", "outbounds": [
   {"protocol": "vless", "tag": "proxy", "settings": {"vnext": [{"address": "de.example.com", "port": 443, "users": [{"id": "u-de", "encryption": "none"}]}]},
    "streamSettings": {"network": "xhttp", "security": "reality", "realitySettings": {"serverName": "www.google.com", "fingerprint": "chrome", "publicKey": "XPBK", "shortId": "aa"},
                       "xhttpSettings": {"path": "/x", "mode": "packet-up"}}},
   {"protocol": "freedom", "tag": "direct"}]},
 {"remarks": "SS", "outbounds": [{"protocol": "shadowsocks", "settings": {"servers": [{"address": "203.0.113.9", "port": 8388, "method": "aes-256-gcm", "password": "sp"}]}}]}]
'@
    $l = & $links $xray
    Check 'Xray: по серверу из каждой настройки' $l.Count 2
    $x = (Call Vpn BuildXrayConfig $l[0] 10808) | ConvertFrom-Json
    $st = $x.outbounds[0].streamSettings
    Check 'Xray vless xhttp reality' ("{0} {1} {2} {3} {4}" -f $x.outbounds[0].settings.vnext[0].address, $st.network, $st.xhttpSettings.path, $st.xhttpSettings.mode, $st.realitySettings.publicKey) 'de.example.com xhttp /x packet-up XPBK'
    Check 'Xray: имя из remarks' ((Call Vpn Parse $l[1]).GetAwaiter().GetResult()[0].Name) 'SS'
    Check 'обычная ссылка — не Clash и не JSON' ($null -eq (Call SubFormats ToLinks 'vless://a@h.example.com:443')) 'True'
    Check 'вставленный Clash тоже разбирается' ((Call Vpn Parse $clash).GetAwaiter().GetResult().Count) 5
}

Section 'WireGuard, AnyTLS и проверка VPN' {
    $link = 'anytls://p%40ss@example.com/?sni=tls.example.com&insecure=1#My%20VPN'
    $parsed = (Call Vpn Parse $link).GetAwaiter().GetResult()[0]
    $any = Call Vpn BuildOutbound $parsed.Link
    Check 'AnyTLS: импорт с паролем и TLS' ("{0}|{1}|{2}|{3}|{4}|{5}" -f $parsed.Name,$any['type'],$any['password'],$any['server_port'],$any['tls']['server_name'],$any['tls']['insecure']) 'My VPN|anytls|p@ss|443|tls.example.com|True'
    Throws 'AnyTLS: пустой пароль' { Call Vpn BuildOutbound 'anytls://example.com:443' } 'нужен пароль'
    $anyJson = '{"outbounds":[{"type":"anytls","server":"example.com","server_port":443,"password":"secret","tls":{"enabled":true,"server_name":"tls.example.com","insecure":true}}]}'
    $any = Call Vpn BuildOutbound (Call SubFormats ToLinks $anyJson)
    Check 'AnyTLS: JSON сохраняет TLS из подписки' $any['tls']['insecure'] $true
    $private = [Convert]::ToBase64String([byte[]](1..32))
    $public = [Convert]::ToBase64String([byte[]](33..64))
    $nl = [Environment]::NewLine
    $conf = @('[Interface]', "PrivateKey = $private", 'Address = 10.8.0.2/32, fd00::2/128', 'DNS = 10.8.0.1', '[Peer]', "PublicKey = $public", 'Endpoint = [2001:db8::1]:51820', 'AllowedIPs = 0.0.0.0/0, ::/0', 'PersistentKeepalive = 25') -join $nl
    $wg = (Call Vpn Parse $conf).GetAwaiter().GetResult()[0]
    Check 'обычный файл WireGuard импортируется как WireGuard' (Call WireGuard IsLink $wg.Link) $true
    $cfgJson = (Call Vpn BuildConfig $wg 'split' (List @('example.com')) (List @())) | ConvertFrom-Json
    $ep = $cfgJson.endpoints[0]
    Check 'WireGuard: endpoint, маршрут, DNS через VPN' ("{0}|{1}|{2}|{3}|{4}|{5}" -f $ep.tag,$ep.peers[0].address,$ep.peers[0].port,$ep.peers[0].persistent_keepalive_interval,$cfgJson.dns.servers[0].server,$cfgJson.dns.servers[0].detour) 'proxy|2001:db8::1|51820|25|10.8.0.1|proxy'
    Check 'WireGuard: секреты вычищаются из отчёта' (Call Report Sanitize $wg.Link '') 'wireguard://<ключ>'
    Check 'AnyTLS: пароль вычищается из отчёта' (Call Report Sanitize $link '') 'anytls://<ключ>'
    Throws 'WireGuard: команды из файла запрещены' { Call WireGuard Import ($conf -replace 'DNS = 10.8.0.1','PostUp = cmd.exe') $null } 'неподдерживаемые параметры'
    Throws 'WireGuard: битый ключ отклоняется' { Call WireGuard Import ($conf -replace 'PrivateKey = .*','PrivateKey = x') $null } 'Некорректный ключ'
    Check 'Ошибка TLS предлагает проверить SNI' ((Call VpnHealth Advice 'x509: certificate expired' $false).Contains('SNI')) $true
    Check 'Ошибка запуска адаптера объяснена' ((Call VpnHealth Advice 'Адаптер VPN не появился — подключение отменено' $true).Contains('создать адаптер')) $true
    Check 'Старое ядро предлагает обновить sing-box' ((Call VpnHealth Advice 'unknown endpoint type: wireguard' $true).Contains('Обновите sing-box')) $true
}

Section 'AmneziaWG' {
    # выдуманные ключи и адрес из документационного диапазона 203.0.113.0/24
    $conf = "# AmneziaWG`r`n[Interface]`r`nPrivateKey = cHJpdmF0ZS1rZXktZm9yLXRlc3RzLW9ubHktMDAwMDA=`r`nAddress = 10.8.1.2/32`r`nDNS = 1.1.1.1`r`nJc = 4`r`nJmin = 40`r`nJmax = 70`r`n" +
            "S1 = 15`r`nS2 = 68`r`nH1 = 1185`r`nH2 = 2771`r`nH3 = 3391`r`nH4 = 4087`r`n`r`n[Peer]`r`nPublicKey = cHVibGljLWtleS1mb3ItdGVzdHMtb25seS0wMDAwMDA=`r`n" +
            "AllowedIPs = 0.0.0.0/0, ::/0`r`nEndpoint = 203.0.113.5:51820 # сервер`r`nPersistentKeepalive = 25`r`n"
    Check 'файл настроек распознаётся' (Call Awg LooksLikeConf $conf) 'True'
    Check 'ключ vless — не файл настроек' (Call Awg LooksLikeConf 'vless://u@h.example.com:443') 'False'
    $fields = Call Awg Fields $conf
    Check 'поля без комментариев' ("{0} | {1} | {2}" -f $fields['Peer.Endpoint'], $fields['Interface.Jc'], $fields['Peer.AllowedIPs']) '203.0.113.5:51820 | 4 | 0.0.0.0/0, ::/0'
    $de = Call Awg FromConf $conf 'C:\Users\me\Documents\de.conf'
    Check 'имя по файлу Amnezia (код страны)' $de.Name 'AmneziaWG · DE'
    Check 'по имени виден флаг страны' (Call Vpn CountryCode $de.Name) 'DE'
    Check 'хранится как ключ amneziawg://' ($de.Link.StartsWith('amneziawg://') -and (Call Vpn IsLink $de.Link)) 'True'
    Check 'из ключа возвращается тот же файл' ((Call Awg ConfOf $de.Link) -ceq ($conf.Replace("`r`n", "`n").Trim() + "`n")) 'True'
    Check 'без имени файла — имя по адресу сервера' (Call Awg FromConf $conf $null).Name 'AmneziaWG · 203.0.113.5'
    Check 'длинное имя файла остаётся как есть' (Call Awg FromConf $conf 'Мой сервер.conf').Name 'AmneziaWG · Мой сервер'
    $parsed = (Call Vpn Parse $de.Link).GetAwaiter().GetResult()
    Check 'ключ amneziawg:// добавляется как сервер' ("{0} {1}" -f @($parsed).Count, $parsed[0].Name) '1 AmneziaWG · DE'
    $pasted = (Call Vpn Parse $conf).GetAwaiter().GetResult()
    Check 'вставленный текст файла — тоже сервер' ("{0} {1}" -f @($pasted).Count, (Call Awg IsAwg $pasted[0].Link)) '1 True'
    Throws 'нет адреса сервера' { Call Awg Check ($conf -replace 'Endpoint = .*', '') } 'нет поля Endpoint'
    Throws 'ключ не подставлен' { Call Awg Check ($conf -replace 'PrivateKey = .*', 'PrivateKey = $WIREGUARD_CLIENT_PRIVATE_KEY') } 'нет ключа'
    Throws 'не файл настроек' { Call Awg Check 'просто текст' } 'не файл настроек'
    Throws 'повреждённый ключ' { (Call Vpn Parse 'amneziawg://%%%#x').GetAwaiter().GetResult() } 'повреждён'
    # проверка серверов, где только AmneziaWG: без тестового ядра sing-box (и без его скачивания)
    $servers = [Activator]::CreateInstance([Collections.Generic.List`1].MakeGenericType((TypeOf VpnServer)))
    $servers.Add($de); $servers.Add((Call Awg FromConf $conf 'nl.conf'))
    Check 'проверка серверов AmneziaWG — «без проверки»' (((Call Vpn Delays $servers).GetAwaiter().GetResult()) -join ',') '-2,-2'
    Check 'ядро sing-box для этого не скачивалось' (Test-Path (Join-Path $work 'vpn\sing-box.exe')) 'False'

    # режимы «Только выбранное» и «Россия напрямую»: туннель без маршрутов и DNS — выход для sing-box
    $chain = Call Awg ChainConf $conf
    $cf = Call Awg Fields $chain
    Check 'туннель-выход: без маршрутов' $cf['Interface.Table'] 'off'
    Check 'туннель-выход: без DNS' $cf.ContainsKey('Interface.DNS') 'False'
    Check 'туннель-выход: маскировка и сервер на месте' ("{0} {1} {2}" -f $cf['Interface.Jc'], $cf['Interface.H4'], $cf['Peer.Endpoint']) '4 4087 203.0.113.5:51820'
    Check 'Table = off — в разделе [Interface], до [Peer]' ($chain.IndexOf('Table = off') -lt $chain.IndexOf('[Peer]')) 'True'
    Check 'старый Table заменяется' ([regex]::Matches((Call Awg ChainConf ($conf -replace 'DNS = 1.1.1.1', 'Table = auto')), '(?m)^Table').Count) '1'
    Check '[Interface] последним разделом' ((Call Awg Fields (Call Awg ChainConf "[Peer]`nPublicKey = x`nEndpoint = 1.2.3.4:1`n[Interface]`nPrivateKey = y`nAddress = 10.0.0.2/32"))['Interface.Table']) 'off'
    Check 'файл туннеля-выхода проходит проверку' (@((Call Awg Check $chain).Keys).Count -gt 0) 'True'
    foreach ($mode in 'split', 'ru') {
        $sb = (Call Vpn BuildConfig $de $mode (List 'spotify.com') (List 'Spotify.exe')) | ConvertFrom-Json
        Check "$($mode): трафик VPN — в адаптер AmneziaWG от его адреса" ("{0} {1} {2} {3}" -f $sb.outbounds[0].tag, $sb.outbounds[0].type, $sb.outbounds[0].bind_interface, $sb.outbounds[0].inet4_bind_address) ("proxy direct " + (TypeOf Awg).GetField('ChainTunnel').GetRawConstantValue() + " 10.8.1.2")
        Check "$($mode): сам туннель AmneziaWG — напрямую" (@($sb.route.rules | Where-Object { $_.process_name -contains 'amneziawg.exe' -and $_.outbound -eq 'direct' }).Count) '1'
    }
    $sbRu = (Call Vpn BuildConfig $de 'ru' (List) (List)) | ConvertFrom-Json
    $first = @($sbRu.route.rules | Where-Object { $_.ip_cidr -contains '203.0.113.5/32' })
    Check 'сервер AmneziaWG — напрямую и по адресу' ("{0} {1}" -f $first.Count, $first[0].outbound) '1 direct'
    Check 'правило по адресу — раньше правил VPN' ([array]::IndexOf(@($sbRu.route.rules), $first[0]) -lt [array]::IndexOf(@($sbRu.route.rules), @($sbRu.route.rules | Where-Object { $_.rule_set })[0])) 'True'
    Check 'адрес сервера из файла' ((Call Awg EndpointIps $conf) -join ',') '203.0.113.5'
    Check 'адрес сервера IPv6 в скобках' ((Call Awg EndpointIps "[Interface]`nPrivateKey=a`nAddress=10.0.0.2/32`n[Peer]`nPublicKey=b`nEndpoint = [2001:db8::5]:51820") -join ',') '2001:db8::5'
    $ipv6 = Call Awg FromConf ($conf -replace '203\.0\.113\.5:51820','[2001:db8::7]:51820') 'ipv6.conf'
    $ipv6Config = (Call Vpn BuildConfig $ipv6 'split' (List) (List)) | ConvertFrom-Json
    Check 'IPv6-исключение охватывает только адрес сервера' (($ipv6Config.route.rules | Where-Object ip_cidr).ip_cidr -join ',') '2001:db8::7/128'
    Check 'адрес туннеля из файла' (Call Awg TunnelAddress ($conf -replace 'Address = 10.8.1.2/32', 'Address = 10.8.1.2/32, fd00::2/128')) '10.8.1.2'
    Check 'адрес туннеля: только IPv6 — нет' ($null -eq (Call Awg TunnelAddress ($conf -replace 'Address = 10.8.1.2/32', 'Address = fd00::2/128'))) 'True'
    Check 'sing-box забирает трафик половинами — маршрут «для всего» остаётся у сети' ($sbRu.inbounds[0].route_address -join ',') '0.0.0.0/1,128.0.0.0/1'
    $vl = [Activator]::CreateInstance((TypeOf VpnServer)); $vl.Name = 'V'; $vl.Link = 'vless://u@h.example.com:443?security=tls'
    Check 'с обычным ключом — как раньше' ($null -eq ((Call Vpn BuildConfig $vl 'split' (List) (List)) | ConvertFrom-Json).inbounds[0].route_address) 'True'
    $sbSplit = (Call Vpn BuildConfig $de 'split' (List 'spotify.com') (List)) | ConvertFrom-Json
    Check 'выбранные сайты — через AmneziaWG, остальное напрямую' ("{0} {1}" -f @($sbSplit.route.rules | Where-Object { $_.domain_suffix -contains 'spotify.com' -and $_.outbound -eq 'proxy' }).Count, $sbSplit.route.final) '1 direct'
}

Section 'Страна сервера' {
    foreach ($c in @(@('🇳🇱 Amsterdam #1', 'NL'), @('[FI] Server', 'FI'), @('Германия · Франкфурт', 'DE'), @('USA New York', 'US'), @('Server NL-1', 'NL'),
                     @('Скорее быстрый', ''), @('Server', ''))) {
        Check ("страна '$($c[0])'") (Call Vpn CountryCode $c[0]) $c[1]
    }
    Check 'название без флага' (Call Vpn DisplayName '🇳🇱 Amsterdam #1') 'Amsterdam #1'
    $res = $asm.GetManifestResourceNames()
    foreach ($c in (Field Vpn Countries)) { if (-not ($res -contains ('flag-' + $c[0].ToLowerInvariant() + '.png'))) { Fail "флаг $($c[0])" 'нет картинки в app/flags' } }
}

Section 'Конфигурация VPN' {
    $srv = [Activator]::CreateInstance((TypeOf VpnServer)); $srv.Name = 'S'; $srv.Link = 'vless://u@h.example.com:443?security=tls'
    $split = (Call Vpn BuildConfig $srv 'split' (List 'spotify.com') (List 'Spotify.exe')) | ConvertFrom-Json
    Check 'выбранное: остальное напрямую' ("{0} {1} {2}" -f $split.route.final, $split.dns.final, $split.inbounds[0].strict_route) 'direct local False'
    Check 'выбранное: сайты через VPN' (@($split.route.rules | Where-Object { $_.domain_suffix -contains 'spotify.com' -and $_.outbound -eq 'proxy' }).Count) '1'
    Check 'выбранное: программы через VPN' (@($split.route.rules | Where-Object { $_.process_name -contains 'Spotify.exe' -and $_.outbound -eq 'proxy' }).Count) '1'
    Check 'выбранное: адреса сайтов через DNS VPN' (@($split.dns.rules | Where-Object { $_.domain_suffix -contains 'spotify.com' -and $_.server -eq 'remote' }).Count) '1'
    $allCfg = (Call Vpn BuildConfig $srv 'all' (List 'spotify.com') (List)) | ConvertFrom-Json
    Check 'весь трафик' ("{0} {1} {2}" -f $allCfg.route.final, $allCfg.dns.final, $allCfg.inbounds[0].strict_route) 'proxy remote True'
    Check 'весь трафик: без списков сайтов' (@($allCfg.route.rules | Where-Object { $_.domain_suffix }).Count) '0'
    $ru = (Call Vpn BuildConfig $srv 'ru' (List) (List)) | ConvertFrom-Json
    Check 'Россия напрямую' ("{0} {1}" -f $ru.route.final, (($ru.route.rule_set | ForEach-Object { $_.tag }) -join ',')) 'proxy geosite-ru,geoip-ru'
    Check 'Россия напрямую: .ru и .рф' (@($ru.route.rules | Where-Object { $_.domain_suffix -contains '.xn--p1ai' -and $_.outbound -eq 'direct' }).Count) '1'
    Check 'сервер VPN — первый выход' ("{0} {1}" -f $split.outbounds[0].tag, $split.outbounds[0].server) 'proxy h.example.com'
}

Section 'Telegram в hosts' {
    $hosts = "127.0.0.1 localhost`r`n# моя строка`r`n"
    $on = Call Telegram BuildHosts $hosts $true
    $begin = (TypeOf Consts).GetField('HostsBegin').GetRawConstantValue()
    $end = (TypeOf Consts).GetField('HostsEnd').GetRawConstantValue()
    Check 'блок добавлен в конец' ($on.StartsWith($hosts.TrimEnd() + "`r`n`r`n$begin`r`n") -and $on.EndsWith("$end`r`n")) 'True'
    Check 'повторное включение ничего не меняет' ((Call Telegram BuildHosts $on $true) -ceq $on) 'True'
    Check 'выключение возвращает hosts как был' ((Call Telegram BuildHosts $on $false) -ceq $hosts) 'True'
    Check 'выключение без блока ничего не меняет' ((Call Telegram BuildHosts $hosts $false) -ceq $hosts) 'True'
}

Section 'Журнал' {
    foreach ($c in @(@('[31.10 10:15:58] Сторож: не открывается YouTube (проверка 1 из 5)', 'warn'), @('[31.10 10:16:59] Не удалось показать уведомление', 'err'),
                     @('[31.10 10:17:10] Запущена стратегия: ALT', 'ok'), @('   в ZapretLauncher.Launcher.CreateFlyout()', 'trace'), @('[31.10 10:17:10] Обход остановлен', ''),
                     @('[31.10 10:17:10] Watchdog: not opening: YouTube (check 1 of 5)', 'warn'), @('[31.10 10:17:10] VPN connected: X', 'ok'))) {
        Check ("вид строки '$($c[0].Substring(17, [Math]::Min(30, $c[0].Length - 17)))'") (Call Formats ParseLog $c[0]).Kind $c[1]
    }
    Check 'время отделяется от текста' ("{0}|{1}" -f (Call Formats ParseLog '[31.10 10:17:10] Обход остановлен').Time, (Call Formats ParseLog '[31.10 10:17:10] Обход остановлен').Text) '31.10 10:17:10|Обход остановлен'
}

Section 'Итог добавления' {
    Call I18n Init 'ru'
    Check 'много нераспознанных' (Call Formats AddedInfo 3 3 (List 'a', 'b', 'c', 'd', 'e', 'f', 'g') 'Не похоже на домен' 'dup' 'normal') 'Добавлено: 3. Не похоже на домен: a, b, c, d, e (+2)'
    Check 'только повторы' (Call Formats AddedInfo 0 2 (List) 'bad' 'Этот домен уже есть в списке' 'normal') 'Этот домен уже есть в списке'
}

Section 'Сторож' {
    $wt = TypeOf WatchdogPolicy
    $script:vpnAsked = 0
    $noVpn = [Func[bool]] { $script:vpnAsked++; $false }
    $vpnOn = [Func[bool]] { $true }
    $t0 = [DateTime]'2026-10-31 12:00'
    function New-Watchdog { [Activator]::CreateInstance($wt) }
    function Prop($w, [string]$name) { $wt.GetProperty($name).GetValue($w) }
    # одна проверка: ok из expected открылось, failing не открылось
    function Step($w, [int]$ok, [int]$expected, [int]$failing, [bool]$enabled, $vpn, [DateTime]$now) {
        '' + $wt.GetMethod('Next').Invoke($w, [object[]]@($ok, $expected, $failing, $enabled, $vpn, $now))
    }
    # n неудачных проверок подряд: failing сайтов из failing не открылись
    function Fails($w, [int]$n, [int]$failing = 1, [bool]$enabled = $true, $vpn = $noVpn, [DateTime]$now = $t0) {
        (1..$n | ForEach-Object { Step $w 0 $failing $failing $enabled $vpn $now }) -join ','
    }

    $w = New-Watchdog
    Check 'один сайт: 5 неудач, потом перезапуск' (Fails $w 5) 'Wait,Wait,Wait,Wait,Restart'
    Check 'один сайт: в журнале «проверка 5 из 5»' ("{0} из {1}" -f (Prop $w Attempt), (Prop $w Needed)) '5 из 5'
    Check 'про VPN спрашивает только перед действием' $script:vpnAsked '1'
    Check 'перезапуск не помог — подбор' (Fails $w 1) 'Pick'
    Check 'подбор начинает новую серию' ("{0} {1}" -f (Prop $w Restarted), (Prop $w LastPick).ToString('HH:mm')) 'False 12:00'
    Check 'через 10 минут снова сбой — только уведомление' (Fails $w 6 -now $t0.AddMinutes(10)) 'Wait,Wait,Wait,Wait,Restart,Cooldown'
    Check 'через 31 минуту можно подбирать снова' (Fails $w 6 -now $t0.AddMinutes(31)) 'Wait,Wait,Wait,Wait,Restart,Pick'

    $w = New-Watchdog
    Check 'несколько сайтов: 3 неудачи' (Fails $w 3 -failing 2) 'Wait,Wait,Restart'
    Check 'несколько сайтов: «проверка 3 из 3»' ("{0} из {1}" -f (Prop $w Attempt), (Prop $w Needed)) '3 из 3'

    $w = New-Watchdog
    Fails $w 3 | Out-Null
    Check 'сайты открылись — серия сброшена' (Step $w 1 1 0 $true $noVpn $t0) 'Healthy'
    Check 'после сброса счёт с начала' ((Fails $w 4) + " " + (Prop $w Attempt)) 'Wait,Wait,Wait,Wait 4'
    $w = New-Watchdog
    Fails $w 5 | Out-Null
    Step $w 1 1 0 $true $noVpn $t0 | Out-Null
    Check 'после того как сайты открылись, снова сначала перезапуск' (Fails $w 5) 'Wait,Wait,Wait,Wait,Restart'
    $w = New-Watchdog
    Fails $w 5 | Out-Null
    $wt.GetMethod('Reset').Invoke($w, $null) | Out-Null
    Check 'после сна снова сначала перезапуск' (Fails $w 5) 'Wait,Wait,Wait,Wait,Restart'
    Check 'один постоянно закрытый сайт не в счёт (baseline)' (Step (New-Watchdog) 2 2 1 $true $noVpn $t0) 'Healthy'

    $w = New-Watchdog
    $script:vpnAsked = 0
    Check 'сторож выключен — только уведомление' (Fails $w 5 -enabled $false) 'Wait,Wait,Wait,Wait,NotifyOnly'
    Check 'сторож выключен — VPN не проверяется' $script:vpnAsked '0'
    Check 'после уведомления — новая серия' ((Fails $w 1 -enabled $false) + " " + (Prop $w Attempt)) 'Wait 1'
    $w = New-Watchdog
    Check 'включён сторонний VPN — стратегию не трогает' (Fails $w 5 -vpn $vpnOn) 'Wait,Wait,Wait,Wait,VpnActive'
    Check 'при VPN перезапуска не было' ("{0} {1}" -f (Prop $w Restarted), (Fails $w 1 -vpn $vpnOn)) 'False Wait'
}

Section 'Профили, пробное подключение и защита IP' {
    Check 'меньше половины серверов' (Call Launcher LargeRemoval 559 279) 'False'
    Check 'половина серверов' (Call Launcher LargeRemoval 10 5) 'True'
    Check 'массовое исчезновение' (Call Launcher LargeRemoval 559 500) 'True'
    Check 'сбой контрольного запроса перепроверяется' (Call Launcher TrialExpired 119 1) 'False'
    Check 'истёк срок подтверждения' (Call Launcher TrialExpired 120 0) 'True'
    Check 'повторный сбой завершает пробу' (Call Launcher TrialExpired 12 2) 'True'
    $flags42 = [Reflection.BindingFlags]'Instance,NonPublic,Public'
    $guard42 = [Activator]::CreateInstance((TypeOf VpnAppProfile))
    $guard42.Server = 'test'
    $guard42.ExpectedIp = '203.0.113.4'
    $mustBlock = $guard42.GetType().GetMethod('MustBlock', $flags42)
    Check 'обычный профиль предупреждает без блокировки' $mustBlock.Invoke($guard42,@('203.0.113.5')) 'False'
    $guard42.RequireExpectedIp = $true
    Check 'до подтверждения выход закрыт' $mustBlock.Invoke($guard42,[object[]]::new(1)) 'True'
    Check 'подтверждённый IP разрешён' $mustBlock.Invoke($guard42,@('203.0.113.4')) 'False'
    Check 'после смены IP выход закрыт' $mustBlock.Invoke($guard42,@('203.0.113.5')) 'True'
    $sample42 = [Activator]::CreateInstance((TypeOf Config))
    $sample42.Strategy = 'general.bat'
    $sample42.VpnDomains.Add('first.example.org')
    $saved42 = Call ConnectionPreset Capture $sample42 'Игры'
    $sample42.VpnDomains.Clear()
    Check 'копия не зависит от списка настроек' $saved42.Routes.Domains[0] 'first.example.org'
    $saved42.GetType().GetMethod('Apply',$flags42).Invoke($saved42,@($sample42))
    Check 'восстановление маршрута' $sample42.VpnDomains[0] 'first.example.org'
    Check 'выбор профиля' $sample42.SelectedPreset 'Игры'
    $sample42.TrialBackup = $saved42
    $sample42.VpnMode = 'all'
    $sample42.VpnDomains.Clear()
    $sample42.SelectedPreset = 'Пробный'
    $sample42.Save()
    $after42 = Call Config Load
    Check 'второе чтение не отменяет активную пробу' $after42.SelectedPreset 'Пробный'
    Check 'резервный снимок остаётся на диске' ($null -ne (Call Config Load).TrialBackup) 'True'
    Check 'возврат после захвата мьютекса' $after42.GetType().GetMethod('RecoverTrial',$flags42).Invoke($after42,@()) 'True'
    Check 'после аварийного закрытия возвращается прежний профиль' $after42.SelectedPreset 'Игры'
    Check 'восстановление доменов из файла' $after42.VpnDomains[0] 'first.example.org'
    Check 'проба сброшена' ($null -eq $after42.TrialBackup) 'True'
    Check 'повторное чтение оставляет рабочий профиль' (Call Config Load).SelectedPreset 'Игры'
    $saved42.Server = 'missing-server'
    $sample42.TrialBackup = $saved42
    Check 'нет тихого переключения на первый сервер' $sample42.GetType().GetMethod('RecoverTrial',$flags42).Invoke($sample42,@()) 'False'
    Check 'снимок доступен для ручного выбора замены' ($null -ne $sample42.TrialBackup) 'True'
    $sample42.TrialBackup = $null
    $saved42.Server = $null
    $node42 = [Activator]::CreateInstance((TypeOf VpnServer))
    $node42.Link = 'vless://11111111-2222-3333-4444-555555555555@node.example.org:443#A'
    $node42.Name = 'Finland'
    $node42.SubscriptionId = 'scope-A'
    $sample42.VpnServers.Add($node42)
    $sample42.VpnSelected = 0
    $sample42.VpnAutoBest = $true
    $sample42.VpnAutoFallback = $false
    $sample42.VpnAutoSource = 'scope-B'
    $policy42 = Call ConnectionPreset Capture $sample42 'Работа'
    $allows42 = $policy42.GetType().GetMethod('PermitsServer',$flags42)
    Check 'не подключаем исключённую подписку' $allows42.Invoke($policy42,@($sample42,$node42)) 'False'
    $sample42.VpnAutoSource = 'scope-A'
    Check 'сервер разрешён фильтром' $allows42.Invoke($policy42,@($sample42,$node42)) 'True'
    $same42 = $policy42.GetType().GetMethod('IsCurrent',$flags42)
    Check 'профиль совпадает' $same42.Invoke($policy42,@($sample42)) 'True'
    $sample42.VpnDomains.Add('second.example.org')
    Check 'смена доменов меняет отметку профиля' $same42.Invoke($policy42,@($sample42)) 'False'
    $sample42.VpnDomains.Clear()
    $query42 = Call ConnectionPreset Capture $sample42 'Домены'
    $query42.Routes.Domains.Add('game.example.org')
    $trialType42 = TypeOf 'Launcher+TrialTargets'
    $trial42 = [Activator]::CreateInstance($trialType42,$flags42,$null,[object[]]@($sample42,$query42),$null)
    $probes42 = [Activator]::CreateInstance([Collections.Generic.List`1].MakeGenericType((TypeOf SiteResult)))
    $control42 = [Activator]::CreateInstance((TypeOf SiteResult))
    $control42.Name = (TypeOf Sites).GetField('Control').GetRawConstantValue()
    $control42.Ok = $true
    $probes42.Add($control42)
    $target42 = [Activator]::CreateInstance((TypeOf SiteResult))
    $target42.Name = 'game.example.org'
    $target42.Ok = $true
    $probes42.Add($target42)
    $pass42 = $trialType42.GetMethod('Passed',$flags42)
    Check 'контроль и сайт доступны до пробы' $pass42.Invoke($trial42,@($probes42,$true)) 'True'
    $target42.Ok = $false
    Check 'контроль не скрывает обрыв сайта' $pass42.Invoke($trial42,@($probes42,$false)) 'False'
    $target42.Ok = $true
    $target42.GetType().GetField('StatusCode',$flags42).SetValue($target42,503)
    Check 'HTTP 503 не принимается за успех' $pass42.Invoke($trial42,@($probes42,$false)) 'False'
    $probes42.Reverse()
    Check 'контроль с успешным ответом имеет приоритет над HTTP 503' (Call Sites BestControl ($probes42.ToArray())).Name $control42.Name
    $probes42.Reverse()
    $target42.GetType().GetField('StatusCode',$flags42).SetValue($target42,204)
    Check 'сайт восстановился' $pass42.Invoke($trial42,@($probes42,$false)) 'True'
    $feed42 = [Activator]::CreateInstance((TypeOf VpnSubscription))
    $feed42.Id = 'scope-A'
    $node42.Favorite = $true
    $node42.Alias = 'Работа #1'
    $sample42.VpnOn = $true
    $incoming42 = [Activator]::CreateInstance($sample42.VpnServers.GetType())
    $other42 = [Activator]::CreateInstance((TypeOf VpnServer))
    $other42.Link = 'vless://22222222-2222-3333-4444-555555555555@other.example.org:443'
    $incoming42.Add($other42)
    $rename42 = [Activator]::CreateInstance((TypeOf VpnServer))
    $rename42.Link = $node42.Link.Split('#')[0] + '#B'
    $incoming42.Add($rename42)
    $feed42.GetType().GetMethod('ReplaceServers',$flags42).Invoke($feed42,[object[]]@($sample42,$incoming42))
    Check 'переименование без дубликата' $sample42.VpnServers.Count 2
    Check 'выбор после перестановки' $sample42.VpnSelected 1
    Check 'звёздочка при смене подписи' $sample42.VpnServers[1].Favorite 'True'
    Check 'своё имя при смене подписи' $sample42.VpnServers[1].Alias 'Работа #1'
    Check 'своё имя только у совпавшего сервера' ([string]::IsNullOrEmpty($sample42.VpnServers[0].Alias)) 'True'
    Check 'имя отображается вместо подписи провайдера' (Call Launcher ServerTitle $sample42.VpnServers[1]) 'Работа #1'
    Check 'ссылка в имени не сохраняется' (Call Launcher ValidServerAlias 'https://example.org/key') 'False'
    Check 'многострочное имя не принимается' (Call Launcher ValidServerAlias ("Узел" + [char]10 + "Группа")) 'False'
    Check 'ограничение длины имени' (Call Launcher ValidServerAlias ('д' * 33)) 'False'
    Check 'профиль находит прежний сервер после смены подписи' ($null -ne $policy42.GetType().GetMethod('Resolve',$flags42).Invoke($policy42,@($sample42))) 'True'
    $sample42.VpnAutoSource = $null
    $sample42.VpnAutoCountries = [Collections.Generic.List[string]]::new()
    $sample42.VpnAutoCountries.Add('NO_MATCH')
    Check 'жёсткое исключение страны при смене профиля' $allows42.Invoke($policy42,@($sample42,$rename42)) 'False'
    $sample42.VpnAutoCountries.Clear()
    $copyA42 = [Activator]::CreateInstance((TypeOf VpnServer))
    $copyB42 = [Activator]::CreateInstance((TypeOf VpnServer))
    $copyA42.Link = $node42.Link.Split('#')[0] + '#X'
    $copyB42.Link = $node42.Link.Split('#')[0] + '#Y'
    $oldNames42 = [Activator]::CreateInstance($sample42.VpnServers.GetType())
    $oldNames42.Add($node42)
    $pool42 = [Activator]::CreateInstance($sample42.VpnServers.GetType())
    $pool42.Add($copyA42)
    $pool42.Add($copyB42)
    $match42 = (TypeOf VpnSubscription).GetMethod('MatchServers',[Reflection.BindingFlags]'Static,NonPublic,Public')
    Check 'две равнозначные замены не выбираются случайно' $match42.Invoke($null,@($oldNames42,$pool42)).Count 0
    $copyB42.Link = $node42.Link
    Check 'полная ссылка важнее совпадения имени узла' $match42.Invoke($null,@($oldNames42,$pool42))[$node42].Link $node42.Link
    $unavailable42 = [Activator]::CreateInstance((TypeOf VpnServer))
    $unavailable42.Link = $rename42.Link
    $unavailable42.MissingFromSubscription = $true
    Check 'исчезнувший узел не предлагается для подключения' $allows42.Invoke($policy42,@($sample42,$unavailable42)) 'False'
    $direct42 = [Activator]::CreateInstance((TypeOf VpnAppProfile))
    $direct42.App = 'C:\Game\game.exe'
    $direct42.Server = (TypeOf VpnAppProfile).GetField('Direct',[Reflection.BindingFlags]'Static,NonPublic,Public').GetRawConstantValue()
    Check 'прямой выход и правило по имени конфликтуют' (Call Launcher DirectConflict $direct42 ([string[]]@('game.exe')) $false ([string[]]@())) 'True'
    Check 'прямой выход и защита конфликтуют' (Call Launcher DirectConflict $direct42 ([string[]]@()) $true ([string[]]@($direct42.App))) 'True'
    Check 'отключённая защита не создаёт конфликт' (Call Launcher DirectConflict $direct42 ([string[]]@()) $false ([string[]]@($direct42.App))) 'False'
    $prevTrial42 = Call Config Load
    $prevTrial42.TrialBackup = $saved42
    $prevTrial42.TrialBackup.Server = 'no-server'
    $prevTrial42.Save()
    $pending42 = Call Config Load
    Check 'не найден сервер, сохраняем ручной возврат' $pending42.GetType().GetMethod('RecoverTrial',$flags42).Invoke($pending42,@()) 'False'
    Check 'восстановление не теряется после запуска' ($null -ne (Call Config Load).TrialBackup) 'True'
    $pending42.TrialBackup.Source = $rename42.SubscriptionId
    $pending42.TrialBackup.Server = Call VpnAppProfile ServerId $rename42.Link
    $pending42.VpnServers.Add($rename42)
    Check 'можно восстановить с выбранной заменой' $pending42.GetType().GetMethod('RecoverTrial',$flags42).Invoke($pending42,@()) 'True'
    $saved42.Server = $null
    $saved42.Strategy = '..\other.bat'
    Check 'выход из папки запрещён' $saved42.GetType().GetMethod('Valid',$flags42).Invoke($saved42,@()) 'False'
}

Section 'Проверка IP в двух сеансах' {
    $sessionType = TypeOf 'Launcher+ProfileIpChecks'
    $oldSession = [Activator]::CreateInstance($sessionType,$true)
    $newSession = [Activator]::CreateInstance($sessionType,$true)
    $pending = [Threading.Tasks.TaskCompletionSource[string]]::new()
    $ready = [Threading.Tasks.TaskCompletionSource[string]]::new()
    $ready.SetResult('192.0.2.2')
    $calls = @{ Count = 0 }
    $firstProbe = [Func[Threading.Tasks.Task[string]]]{ $calls.Count++; return $pending.Task }
    $nextProbe = [Func[Threading.Tasks.Task[string]]]{ $calls.Count++; return $ready.Task }
    $one = $oldSession.Check('server',$firstProbe)
    $two = $oldSession.Check('server',$nextProbe)
    Check 'параллельные запросы выхода объединены' $calls.Count 1
    $three = $newSession.Check('server',$nextProbe)
    Check 'новое подключение не ждёт старый запрос' $three.IsCompleted 'True'
    $pending.SetResult('192.0.2.1')
    if (![Threading.Tasks.Task]::WaitAll([Threading.Tasks.Task[]]@($one,$two,$three),3000)) { throw 'Проверка IP не завершилась' }
    Check 'новый сеанс получил свой IP' $three.Result '192.0.2.2'
    Check 'оба старых запроса получили исходный IP' ($one.Result + '/' + $two.Result) '192.0.2.1/192.0.2.1'
    Check 'повторная проверка не использует завершённый запрос' ($oldSession.Check('server',$nextProbe)).Result '192.0.2.2'
}

Section 'Счётчики сети на главной' {
    $before = [Collections.Generic.Dictionary[string,long[]]]::new()
    $after = [Collections.Generic.Dictionary[string,long[]]]::new()
    $before['lan'] = [long[]]@(1,2)
    $after['lan'] = [long[]]@(1000001,1000002)
    Check 'приём и передача в Мбит/с' (Call Launcher HomeNetworkMbps $before $after ([double]2)) 8
    Check 'после долгой паузы нет скачка скорости' ($null -eq (Call Launcher HomeNetworkMbps $before $after ([double]9))) 'True'
    $after['lan'] = [long[]]@(0,3000000)
    Check 'сброс счётчика исключает замер' ($null -eq (Call Launcher HomeNetworkMbps $before $after ([double]2))) 'True'
    $after.Clear()
    $after['wifi'] = [long[]]@(1000001,1000002)
    Check 'смена адаптера начинает новый замер' ($null -eq (Call Launcher HomeNetworkMbps $before $after ([double]2))) 'True'
}

Section 'Локальная история серверов' {
    $journalType = TypeOf ServerJournal
    $instance = [Reflection.BindingFlags]'Instance,NonPublic,Public'
    $file = [IO.Path]::Combine($work,'journal.json')
    $journal = [Activator]::CreateInstance($journalType,$instance,$null,[object[]]@($file),$null)
    $serverID = Call VpnAppProfile ServerId 'vless://fake@sample.example:443#Name'
    $record = $journalType.GetMethod('Record',$instance)
    $save = $journalType.GetMethod('Save',$instance)
    $read = $journalType.GetMethod('Read',$instance)
    foreach ($row in @(@(70,80,0),@(71,170,0),@(93,50,0),@(94,-1,0),@(100,-3,0),@(100,70,0),@(100,-2,35))) {
        $record.Invoke($journal,[object[]]@($serverID,[int]$row[0],[int]$row[1],[double]$row[2]))
    }
    $save.Invoke($journal,[object[]]@(100,$null))
    Check 'ключ и адрес отсутствуют в истории' ((Get-Content $file -Raw) -match 'fake|sample|vless') 'False'
    $journal = [Activator]::CreateInstance($journalType,$instance,$null,[object[]]@($file),$null)
    $days = $read.Invoke($journal,@($serverID,100))
    Check 'оставлены только последние 30 дней' ($days.Day -join ',') '71,93,94,100'
    $week = Call ServerDay Summary $days 94
    $month = Call ServerDay Summary $days 71
    Check 'неделя учитывает только завершённые проверки' $week.Attempts 2
    Check 'проверка без ответа не влияет на задержку' "$($week.Replies)/$($week.TotalMs)" '1/70'
    Check 'скачивание учтено отдельно' "$($week.Downloads)/$($week.TotalMbps)" '1/35'
    Check 'месяц включает первый день окна' $month.Attempts 4
    $current = [Collections.Generic.HashSet[string]]::new()
    $save.Invoke($journal,[object[]]@(100,$current))
    Check 'удалённый сервер удаляется из истории' (Get-Content $file -Raw).Contains($serverID) 'False'
}

Section 'Список серверов' {
    # порядок: работающие по скорости → «без проверки» (UDP) → не проверены → не работают
    $VS = TypeOf VpnServer
    $servers = [Activator]::CreateInstance([Collections.Generic.List`1].MakeGenericType($VS))
    $pingsDict = New-Object 'System.Collections.Generic.Dictionary[string,int]'
    # индекс: 0 dead, 1 slow, 2 udp (AmneziaWG), 3 без проверки, 4 fast
    foreach ($p in @(@('dead', 'vless://a@d.example.com:443', -1), @('slow', 'vless://a@s.example.com:443', 900), @('udp', 'amneziawg://x#udp', -2),
                     @('none', 'vless://a@n.example.com:443', $null), @('fast', 'vless://a@f.example.com:443', 120))) {
        $s = [Activator]::CreateInstance($VS); $s.Name = $p[0]; $s.Link = $p[1]; $servers.Add($s)
        if ($null -ne $p[2]) { $pingsDict[$p[1]] = $p[2] }
    }
    function Names($idx) { (@($idx) | ForEach-Object { $servers[$_].Name }) -join ',' }
    Check 'медиана при выбросе' (Call ConnectionInsights Median ([int[]]@(10,900,20,30))) 25
    Check 'разрыв разделяет замеры' ((Call ConnectionInsights Jumps ([int[]]@(10,18,-1,125,110))) -join ',') '8,15'
    Check 'процесс по имени' (Call ConnectionInsights MatchesApp 'steam' 'C:\Steam\Steam.exe' '') 'True'
    Check 'разные пути к программе' (Call ConnectionInsights MatchesApp 'C:\One\Steam.exe' 'C:\Two\Steam.exe' 'Steam.exe') 'False'
    $domains = New-Object 'System.Collections.Generic.List[string]'
    $domains.Add('example.org')
    Check 'домен включает поддомен' (Call Launcher DomainPlan 'a.example.org' 'selected' $domains) (Call Launcher DomainPlan 'example.org' 'all' $domains)
    Check 'другой домен с тем же окончанием' ((Call Launcher DomainPlan 'myexample.org' 'selected' $domains) -ne (Call Launcher DomainPlan 'example.org' 'all' $domains)) 'True'
    $domains.Add('sub.example.org')
    Check 'предпросмотр оставляет только домен' (Call Launcher PreviewHost 'https://A.SUB.example.org:443/test?private=1#fragment') 'a.sub.example.org'
    Check 'проверка без протокола' (Call Launcher PreviewHost 'Sub.Example.org:8080/a') 'sub.example.org'
    Check 'ссылка в параметре не меняет домен' (Call Launcher PreviewHost 'example.org/?url=https://other.org') 'example.org'
    Check 'сохраняем значимый www' (Call Launcher PreviewHost 'www.ru') 'www.ru'
    foreach ($suffix in 'ru','su','xn--p1ai') {
        Check 'прямой маршрут по российской зоне' ((Call Launcher DomainPlan "site.$suffix" 'ru' $domains) -ne (Call Launcher DomainPlan 'other.net' 'ru' $domains)) 'True'
    }
    $domains.Add('vpn.ru')
    Check 'явное правило имеет приоритет над зоной' (Call Launcher DomainPlan 'site.vpn.ru' 'ru' $domains) (Call Launcher DomainPlan 'x.net' 'all' $domains)
    Check 'предпросмотр IDN' (Call Launcher PreviewHost 'пример.рф') 'xn--e1afmkfd.xn--p1ai'
    foreach ($badHost in 'https://user@example.org','127.0.0.1','file:///c:/path','invalid input','vless://key@example.org') {
        Check 'не показывать маршрут для некорректного адреса или ключа' ($null -eq (Call Launcher PreviewHost $badHost)) 'True'
    }
    Check 'выбрано самое конкретное доменное правило' ((Call Launcher DomainRule 'a.sub.example.org' 'split' $domains) -like '* · sub.example.org') 'True'
    Check 'совпадение должно быть по границе домена' ((Call Launcher DomainRule 'myexample.org' 'split' $domains) -notlike '*example.org*') 'True'
    Check 'при полном туннеле не приписывать маршрут отдельному домену' ((Call Launcher DomainRule 'a.sub.example.org' 'all' $domains) -notlike '*example.org*') 'True'
    $ht = TypeOf ServerHistory
    $histories = [Activator]::CreateInstance([Collections.Generic.Dictionary`2].MakeGenericType([string], $ht))
    $instanceFlags = [Reflection.BindingFlags]'Instance, Public, NonPublic'
    $sample = [Activator]::CreateInstance($ht, $true)
    foreach ($ms in @(-1, -1, 150, 150, 150, 150, 150, 150, 150, 150, 150, 150, -3)) {
        $ht.GetMethod('Record',$instanceFlags).Invoke($sample, [object[]]@([int]$ms))
    }
    Check 'история хранит десять подтверждённых проверок' $ht.GetProperty('Successes',$instanceFlags).GetValue($sample) 10
    $histories.Add($servers[1].Link,$sample)
    $pingsDict[$servers[1].Link] = 150
    Check 'стабильный сервер в пределах 40 мс' (Call ServerHistory Choose $servers $pingsDict $histories) 1
    $pingsDict[$servers[1].Link] = 900
    Check 'далёкий сервер не вытесняет быстрый' (Call ServerHistory Choose $servers $pingsDict $histories) 4
    Check 'работающие наверх, быстрые первыми' (Names (Call ServerList Visible $servers $pingsDict 1 $false)) 'fast,slow,udp,none,dead'
    Check 'скрыть неработающие' (Names (Call ServerList Visible $servers $pingsDict 1 $true)) 'fast,slow,udp,none'
    Check 'выбранный неработающий виден всегда' (Names (Call ServerList Visible $servers $pingsDict 0 $true)) 'fast,slow,udp,none,dead'
    Check 'самый быстрый' (Call ServerList Best $servers $pingsDict (-1)) '4'
    Check 'самый быстрый, кроме текущего' (Call ServerList Best $servers $pingsDict 4) '1'
    $onlyUdp = New-Object 'System.Collections.Generic.Dictionary[string,int]'; $onlyUdp['amneziawg://x#udp'] = -2; $onlyUdp['vless://a@d.example.com:443'] = -1
    Check 'никто не ответил, кроме UDP — берём UDP' (Call ServerList Best $servers $onlyUdp (-1)) '2'
    $pending = New-Object 'System.Collections.Generic.Dictionary[string,int]'
    $pending[$servers[0].Link] = -3
    Check 'неподтверждённый сбой не попадает в автовыбор' (Call ServerList Best $servers $pending (-1)) '-1'
    $policy = [Activator]::CreateInstance((TypeOf Config))
    $servers[0].Name = 'Hiro | Finland'
    $servers[1].Name = 'Hiro | Finland'
    $servers[0].SubscriptionId = 'hiro'
    $servers[1].SubscriptionId = 'hiro'
    $policy.VpnAutoSource = 'hiro'
    $policy.VpnAutoCountries = [Collections.Generic.List[string]]::new()
    $policy.VpnAutoCountries.Add('FI')
    Check 'автовыбор разрешает сервер нужной страны и подписки' (Call ServerList Allowed $policy $servers[0]) 'True'
    $servers[1].SubscriptionId = 'other'
    Check 'автовыбор отклоняет другую подписку той же страны' (Call ServerList Allowed $policy $servers[1]) 'False'
    $policy.VpnAutoFallback = $false
    $pools = @(Call ServerList AutoPools $policy $servers)
    $policy.VpnServers = $servers
    $policy.VpnAutoBest = $true
    Check 'после сбоя проверяем границы у прежнего сервера' (Call ServerList RequiresSelection $policy $servers[1] $false) 'True'
    Check 'разрешённый сервер после сбоя остаётся выбранным' (Call ServerList RequiresSelection $policy $servers[0] $false) 'False'
    Check 'новый старт проходит автовыбор' (Call ServerList RequiresSelection $policy $servers[0] $true) 'True'
    $policy.VpnAutoBest = $false
    Check 'ручной выбор не меняет сервер' (Call ServerList RequiresSelection $policy $servers[1] $false) 'False'
    $large = [Activator]::CreateInstance($servers.GetType())
    for ($i = 0; $i -lt 559; $i++) {
        $node = [Activator]::CreateInstance(($servers[0].GetType()))
        $node.Link = 'vless://test@node-' + $i + '.example.org:443'
        $large.Add($node)
    }
    $large.Add($large[0])
    $history = [Collections.Generic.Dictionary[string,int]]::new()
    $history[$large[558].Link] = 18
    $groups = @(Call ServerList RecoveryBatches $large $history)
    Check '559 профилей без повторных ссылок' (($groups | ForEach-Object { $_.Count } | Measure-Object -Sum).Sum) 559
    Check 'последний ответивший проверяется первой группой' $groups[0][0].Link $large[558].Link
    Check 'в группе максимум десять проверок' (($groups | ForEach-Object { $_.Count } | Measure-Object -Maximum).Maximum) 10
    Check 'последняя группа сохраняет остаток' $groups[-1].Count 9
    Check 'строгий автовыбор проверяет одну группу' $pools.Count 1
    Check 'основная группа содержит только разрешённый сервер' $pools[0].Count 1
    $policy.VpnAutoFallback = $true
    $pools = @(Call ServerList AutoPools $policy $servers)
    Check 'при разрешённом резерве две группы' $pools.Count 2
    Check 'приоритет выбранной подписки' $pools[0][0].SubscriptionId 'hiro'
    Check 'резерв исключает основной сервер' ($pools[1].Contains($servers[0])) 'False'
    Check 'другая подписка доступна в резерве' ($pools[1].Contains($servers[1])) 'True'
    $pending[$servers[0].Link] = -1
    $pending[$servers[1].Link] = -1
    Check 'ошибки разных подписок не объединяются' @(Call ServerList FailedCountries $servers $pending).Count 0
    $servers[1].SubscriptionId = 'hiro'
    Check 'вся страна не ответила — есть выборка для перепроверки' @(Call ServerList FailedCountries $servers $pending).Count 1
    $pending[$servers[1].Link] = 45
    Check 'один ответ исключает массовый сбой' @(Call ServerList FailedCountries $servers $pending).Count 0
    $servers[1].Name = 'Hiro | Austria'
    Check 'автовыбор отклоняет другую страну' (Call ServerList Allowed $policy $servers[1]) 'False'
    $servers[0].Name = 'dead'
    $servers[1].Name = 'slow'
    Check 'никто не ответил' (Call ServerList Best $servers (New-Object 'System.Collections.Generic.Dictionary[string,int]') (-1)) '-1'
    Check 'замер скорости: выбранный первым, без неработающих и AmneziaWG' (Names (Call ServerList SpeedCandidates $servers $pingsDict 1 5)) 'slow,fast,none'
    Check 'замер скорости: не больше max' (Names (Call ServerList SpeedCandidates $servers $pingsDict 3 2)) 'none,fast'
    Check 'замер скорости: выбранный проверяется после сбоя замера задержки' (Names (Call ServerList SpeedCandidates $servers $pingsDict 0 2)) 'dead,fast'
}

Section 'Тестовое ядро: проверка и скорость' {
    function D($h) { $d = New-Object 'System.Collections.Generic.Dictionary[string,object]'; foreach ($k in $h.Keys) { $d[$k] = $h[$k] }; $d }
    function L($items) { $l = New-Object 'System.Collections.Generic.List[object]'; foreach ($x in $items) { $l.Add($x) }; , $l }
    $outs = L @((D @{ type = 'vless'; tag = 's3' }))
    $ping = (Call Vpn TestConfig $outs $null $null 40000 'k') | ConvertFrom-Json
    Check 'проверка: выходы и прямой' (($ping.outbounds | ForEach-Object tag) -join ',') 's3,direct'
    Check 'проверка: без входов и VPN-адаптера' ("{0} {1}" -f ($null -eq $ping.inbounds), $ping.route.final) 'True direct'
    $speed = (Call Vpn TestConfig $outs (L @((D @{ type = 'mixed'; tag = 'in3'; listen = '127.0.0.1'; listen_port = 41000 }))) (L @((D @{ inbound = [string[]]@('in3'); outbound = 's3' }))) 40000 'k') | ConvertFrom-Json
    Check 'скорость: свой прокси на сервер' ("{0} {1} {2}" -f $speed.inbounds[0].listen, $speed.route.rules[0].inbound[0], $speed.route.rules[0].outbound) '127.0.0.1 in3 s3'
    Check 'скорость: тестовый файл не больше 50 МБ' ([int64](([regex]'bytes=(\d+)').Match((Field Vpn SpeedUrl)).Groups[1].Value) -le 50000000) 'True'
}

Section 'Экспорт и импорт маршрутов' {
    $file = Call Routes RoutesFile (List 'deepl.com', 'chatgpt.com') (List 'Spotify.exe')
    $d = List @(); $a = List @(); $bad = List @()
    Call Routes SplitRoutes $file $d $a $bad
    Check 'файл → те же сайты' ($d -join ',') 'deepl.com,chatgpt.com'
    Check 'файл → те же программы' ($a -join ',') 'Spotify.exe'
    Check 'комментарии в файле не мешают' $bad.Count '0'
    $d = List @(); $a = List @(); $bad = List @()
    Call Routes SplitRoutes "https://www.DeepL.com/translator`n`"C:\Program Files\Spotify\Spotify.exe`"`ndiscord.exe`nsite.com/path`ndeepl.com`n<плохо>`n# коммент" $d $a $bad
    Check 'чужой список: сайты' ($d -join ',') 'deepl.com,site.com'
    Check 'чужой список: сохраняется полный путь программы' ($a -join ',') 'C:\Program Files\Spotify\Spotify.exe,discord.exe'
    Check 'чужой список: мусор отдельно' ($bad -join ',') '<плохо>'
}

Section 'Кольцо «За сутки»' {
    $ring = { param($share) Call Launcher RingArc ([double]$share) ([double]22) ([double]25) }
    Check 'кольцо: пусто — ничего не рисуем' ((& $ring 0).IsEmpty()) 'True'
    Check 'кольцо: 100% — полный круг' ((& $ring 1).GetType().Name) 'EllipseGeometry'
    $g = & $ring 0.25; $seg = $g.Figures[0].Segments[0]
    Check 'кольцо: четверть — от верха вправо' ("{0},{1} -> {2},{3} large={4}" -f $g.Figures[0].StartPoint.X, $g.Figures[0].StartPoint.Y, [Math]::Round($seg.Point.X, 3), [Math]::Round($seg.Point.Y, 3), $seg.IsLargeArc) '25,3 -> 47,25 large=False'
    Check 'кольцо: больше половины — большая дуга' ((& $ring 0.75).Figures[0].Segments[0].IsLargeArc) 'True'
    $e = { param($p) [Math]::Round((Call Launcher EaseOut ([double]$p)), 3).ToString([Globalization.CultureInfo]::InvariantCulture) }
    Check 'плавные числа: начало, середина, конец' ('{0} {1} {2}' -f (& $e 0), (& $e 0.5), (& $e 1)) '0 0.875 1'
    $wave = { param($x, $y) Call Launcher WaveRadius (New-Object Windows.Point $x, $y) (New-Object Windows.Size 300, 400) }
    Check 'волна темы: из угла — до противоположного угла, из центра — до любого' ("{0} {1} {2}" -f (& $wave 0 0), (& $wave 150 200), (& $wave 300 0)) '500 250 500'
}
Section 'Мои сайты на главной' {
    $parse = { param($text) $m = (TypeOf Home).GetMethod('ParseMySites', $all); $a = [object[]]@($text, $null); $r = $m.Invoke($null, $a); @{ List = $(if ($r) { $r -join ',' } else { $null }); Error = $a[1] } }
    Check 'адреса через запятую и с новой строки' ((& $parse "https://www.RuTracker.org/forum, steamcommunity.com`nkinozal.tv").List) 'rutracker.org,steamcommunity.com,kinozal.tv'
    Check 'повтор не считается' ((& $parse 'a.com, a.com, https://a.com/x').List) 'a.com'
    Check 'пусто — убрать свои сайты' ((& $parse '  ').List -eq $null -and (& $parse '  ').Error -eq $null) 'True'
    $r = & $parse 'a.com, b.com, c.com, d.com'
    Check 'больше трёх — ошибка' ("{0}|{1}" -f ($null -eq $r.List), $r.Error) 'True|Не больше 3 сайтов'
    $r = & $parse 'a.com, не сайт'
    Check 'не адрес — ошибка с этим словом' ("{0}|{1}" -f ($null -eq $r.List), $r.Error) 'True|Не похоже на адрес сайта: не'
    # сетка карточек: зазор 14, у краёв ноль, между рядами 14
    $m = { param($n, $cols, $count) $t = Call Home SiteCardMargin $n $cols $count; [string]::Format([Globalization.CultureInfo]::InvariantCulture, "{0} {1} {2} {3}", [Math]::Round($t.Left, 2), $t.Top, [Math]::Round($t.Right, 2), $t.Bottom) }
    Check 'первая карточка в ряду' (& $m 0 3 6) '0 0 9.33 14'
    Check 'средняя: зазор с соседями по 14' ("{0}+{1}" -f (& $m 0 3 3).Split(' ')[2], (& $m 1 3 3).Split(' ')[0]) '9.33+4.67'
    Check 'последняя в последнем ряду' (& $m 5 3 6) '9.33 0 0 0'
    Check 'одна карточка — без отступов' (& $m 0 1 1) '0 0 0 0'
    # значки своих сайтов: favicon в .ico или .png читается, мусор — нет; в имя файла идёт только похожее на домен
    Add-Type -AssemblyName System.Drawing, PresentationCore
    $bmp = New-Object Drawing.Bitmap 32, 32
    $png = New-Object IO.MemoryStream; $bmp.Save($png, [Drawing.Imaging.ImageFormat]::Png)
    $ico = New-Object IO.MemoryStream; [Drawing.Icon]::FromHandle($bmp.GetHicon()).Save($ico)
    Check 'favicon .png' ((Call Launcher DecodeIcon $png.ToArray()).PixelWidth) '32'
    Check 'favicon .ico' ($null -ne (Call Launcher DecodeIcon $ico.ToArray())) 'True'
    Check 'не картинка — глобус' ($null -eq (Call Launcher DecodeIcon ([Text.Encoding]::UTF8.GetBytes('<html>404</html>')))) 'True'
    Check 'домен годится в имя файла' (Call Home SafeHost 'rutracker.org') 'True'
    Check 'путь вместо домена — нет' ("{0}{1}{2}" -f (Call Home SafeHost '..\..\x.org'), (Call Home SafeHost 'localhost'), (Call Home SafeHost $null)) 'FalseFalseFalse'
}
Section 'Приветствие и плашка скорости' {
    $res = [Activator]::CreateInstance([Collections.Generic.List``1].MakeGenericType((TypeOf 'SiteResult')))
    foreach ($n in @(@('Discord', $true), @('YouTube', $false))) { $r = [Activator]::CreateInstance((TypeOf 'SiteResult')); $r.Name = $n[0]; $r.Ok = $n[1]; $res.Add($r) }
    $g = { param($state, $checking) (Call Home GreetingTitle $state $checking $res) -replace "`n", ' | ' }
    Check 'приветствие: выключен' (& $g 'off' $false) 'Обход выключен. | Включить — один клик.'
    Check 'приветствие: пауза из-за VPN' (& $g 'pause' $false) 'Обход на паузе. | Работает VPN.'
    Check 'приветствие: идёт проверка' (& $g 'on' $true) 'Обход работает. | Проверяю сайты…'
    Check 'приветствие: один сайт не открывается' (& $g 'on' $false) 'Обход работает. | Не открывается: YouTube.'
    $res[1].Ok = $true
    Check 'приветствие: всё открывается' (& $g 'on' $false) 'Обход работает. | Всё открывается.'
    $long = [Activator]::CreateInstance((TypeOf 'SiteResult')); $long.Name = 'steamcommunity.com'; $long.Ok = $false; $res.Add($long)
    Check 'длинный адрес — не в крупный заголовок' (& $g 'on' $false) 'Обход работает. | Не всё открывается.'
    # запасная стратегия на главной
    $list = { param([string[]]$items) $l = New-Object 'Collections.Generic.List[string]'; foreach ($i in $items) { $l.Add($i) }; ,$l }
    $scores = New-Object 'Collections.Generic.Dictionary[string,string]'
    $scores['b.bat'] = '3/3/700'; $scores['c.bat'] = '3/3/500'; $scores['d.bat'] = '0/3/0'; $scores['gone.bat'] = '3/3/100'
    $strats = & $list @('a.bat', 'b.bat', 'c.bat', 'd.bat')
    Check 'запасная: избранная важнее подбора' (Call Strategies BackupStrategy 'a.bat' $strats (& $list @('a.bat', 'd.bat')) $scores) 'd.bat'
    Check 'запасная: без избранных — лучшая по подбору' (Call Strategies BackupStrategy 'a.bat' $strats (& $list @()) $scores) 'c.bat'
    Check 'запасная: текущую и удалённую не предлагаем' ([string](Call Strategies BackupStrategy 'c.bat' (& $list @('c.bat', 'd.bat')) (& $list @()) $scores)) ''
    $d = { param([int[]]$h) $l = New-Object 'Collections.Generic.List[int]'; foreach ($v in $h) { $l.Add($v) }; [string](Call Home SpeedDelta $l) }
    Check 'скорость: быстрее обычного' (& $d @(500, 480, 470, 495, 455)) '-6'
    Check 'скорость: медленнее обычного' (& $d @(400, 400, 480)) '20'
    Check 'скорость: последняя не удалась — нет плашки' (& $d @(400, 400, (-1))) ''
    Check 'скорость: мало данных — нет плашки' (& $d @(400, 380)) ''
}
Section 'Напоминание о подписке' {
    $now = [DateTime]'2026-11-06 12:00'
    function Info($days, [long]$usedGb = 0, [long]$totalGb = 0) {
        $i = [Activator]::CreateInstance((TypeOf 'Vpn+SubscriptionInfo')); $i.Used = $usedGb * 1GB; $i.Total = $totalGb * 1GB
        if ($null -ne $days) { $i.Expire = $now.AddDays($days) }; $i
    }
    function Warn($info) { $w = Call VpnInfo SubscriptionWarnings $info $now; ($w.GetEnumerator() | Sort-Object Key | ForEach-Object { $_.Key -replace '^expire \d{12}', 'expire' -replace '^traffic \d+', 'traffic' }) -join ',' }
    Check 'нет сведений — молчим' (Warn $null) ''
    Check 'больше трёх дней — молчим' (Warn (Info 5)) ''
    Check 'бессрочная без лимита — молчим' (Warn (Info $null 500 0)) ''
    Check 'за три дня' (Warn (Info 2.5)) 'expire 3'
    Check 'за сутки' (Warn (Info 0.5)) 'expire 1'
    Check 'закончилась' (Warn (Info -0.1)) 'expire 0'
    $text = (Call VpnInfo SubscriptionWarnings (Info 2.5) $now).Values | Select-Object -First 1
    Check 'текст: дата и сколько дней' ($text.Contains('09.11.2026') -and $text.Contains('осталось дней: 3')) 'True'
    Check 'трафик 95%' (Warn (Info 30 95 100)) 'traffic 90'
    Check 'трафик кончился, и срок подходит' (Warn (Info 1.5 100 100)) 'expire 3,traffic 100'
    Check 'трафик 50% — молчим' (Warn (Info 30 50 100)) ''
    $a = (Call VpnInfo SubscriptionWarnings (Info 2) $now).Keys | Select-Object -First 1
    $b = (Call VpnInfo SubscriptionWarnings (Info 32) ($now.AddDays(30))).Keys | Select-Object -First 1
    Check 'после продления — новое напоминание' ($a -ne $b -and $null -ne $b) 'True'
}

Section 'Отчёт без секретов' {
    $sub = 'https://sub.example.com/api/sub/abcDEF123secretToken'
    $raw = "VPN: ключ vless://11111111-2222-3333-4444-555555555555@h.example.com:443?security=reality&pbk=KEY#S`n" +
           "файл amneziawg://W0ludGVyZmFjZV0KUHJpdmF0ZUtleSA9IGFhYQ#AmneziaWG`nPrivateKey = cHJpdmF0ZS1rZXktZm9yLXRlc3RzLW9ubHktMDAwMDA=`n" +
           "подписка $sub обновлена`nпапка $env:USERPROFILE\Desktop`nЗапущена стратегия: ALT9"
    $clean = Call Report Sanitize $raw $sub
    Check 'ключ vless скрыт' ($clean.Contains('11111111-2222') -or $clean.Contains('pbk=KEY')) 'False'
    Check 'ключ AmneziaWG скрыт' $clean.Contains('W0ludGVyZmFj') 'False'
    Check 'закрытый ключ скрыт' $clean.Contains('cHJpdmF0ZS1r') 'False'
    Check 'адрес подписки скрыт' $clean.Contains('secretToken') 'False'
    Check 'имя пользователя Windows скрыто' $clean.Contains($env:USERPROFILE) 'False'
    Check 'обычный текст на месте' ($clean.Contains('Запущена стратегия: ALT9') -and $clean.Contains('vless://<ключ>')) 'True'

    $cfg = [Activator]::CreateInstance((TypeOf Config))
    $s1 = [Activator]::CreateInstance((TypeOf VpnServer)); $s1.Name = 'Германия 3'; $s1.Link = 'vless://11111111-2222-3333-4444-555555555555@h.example.com:443?pbk=KEY#G3'
    $s2 = [Activator]::CreateInstance((TypeOf VpnServer)); $s2.Name = 'AmneziaWG · DE'; $s2.Link = 'amneziawg://W0ludGVyZmFjZV0KUHJpdmF0ZUtleSA9IGFhYQ#DE'
    $cfg.VpnServers.Add($s1); $cfg.VpnServers.Add($s2); $cfg.VpnSubscription = $sub; $cfg.VpnDomains.Add('deepl.com')
    $summary = Call Report Summary $cfg
    Check 'сводка: сервер и тип ключа видны' ($summary.Contains('Германия 3 (vless)') -and $summary.Contains('amneziawg 1')) 'True'
    Check 'сводка: без ключей и подписки' ($summary.Contains('11111111') -or $summary.Contains('W0ludGVy') -or $summary.Contains('secretToken')) 'False'
    Check 'сводка: сайты через VPN видны' $summary.Contains('deepl.com') 'True'
    $zip = Join-Path $work 'report-test.zip'
    Call Report Create $cfg $zip
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $z = [IO.Compression.ZipFile]::OpenRead($zip)
    $names = ($z.Entries | ForEach-Object { $_.FullName }) -join ','
    $text = ($z.Entries | ForEach-Object { (New-Object IO.StreamReader($_.Open())).ReadToEnd() }) -join "`n"
    $z.Dispose()
    Check 'архив: сводка и маршруты' ($names.Contains('report.txt') -and $names.Contains('routes.txt')) 'True'
    Check 'архив: без ключей и подписки' ($text.Contains('11111111') -or $text.Contains('secretToken')) 'False'

    # адреса серверов: отчёт может уйти в открытую заявку на GitHub
    $vmess = 'vmess://' + (B64 '{"v":"2","ps":"V","add":"vm.example.net","port":"443","id":"11111111-2222-3333-4444-555555555555","net":"ws"}')
    $ssOld = 'ss://' + (B64 'aes-256-gcm:pass@198.51.100.4:8388') + '#old'
    $awg = 'amneziawg://' + ((B64 "[Interface]`nPrivateKey = aaa`nAddress = 10.8.1.2/32`n[Peer]`nPublicKey = bbb`nEndpoint = 203.0.113.7:51820") -replace '\+', '-' -replace '/', '_' -replace '=+$', '') + '#DE'
    foreach ($c in @(@($s1.Link, 'h.example.com'), @($vmess, 'vm.example.net'), @($ssOld, '198.51.100.4'), @($awg, '203.0.113.7'),
                     @('hysteria2://pw@[2001:db8::5]:443#h', '2001:db8::5'), @('trojan://pw@tr.example.org:443#t', 'tr.example.org'))) {
        Check ("адрес сервера " + $c[0].Substring(0, $c[0].IndexOf('://'))) (Call Report ServerHost $c[0]) $c[1]
    }
    $hosts = List 'h.example.com', '203.0.113.7'
    $clean = Call Report Sanitize "к h.example.com:443 и 203.0.113.7:51820; чужие sub.h.example.com, 203.0.113.70, h.example.com.au" $null $hosts
    Check 'адреса серверов скрыты' $clean 'к <сервер>:443 и <сервер>:51820; чужие sub.h.example.com, 203.0.113.70, h.example.com.au'

    # заявка на GitHub: только версии и режимы
    $cfg.Strategy = 'ALT9'
    $system = Call Report IssueSystem $cfg
    Check 'заявка: версии и режимы' ($system.Contains('strategy: ALT9') -and $system.Contains('VPN: off') -and $system.Contains('vless') -and $system.Contains('(subscription)')) 'True'
    Check 'заявка: без сайтов, серверов и ключей' ($system.Contains('deepl.com') -or $system.Contains('Германия') -or $system.Contains('example') -or $system.Contains('11111111') -or $system.Contains('secretToken')) 'False'
    $url = Call Report IssueUrl 'Pont1fe/zapret-launcher' '4.0.5' "Windows: 10`nzapret: 1.9 & co" $null
    Check 'заявка: адрес формы' $url 'https://github.com/Pont1fe/zapret-launcher/issues/new?template=bug.yml&version=4.0.5&system=Windows%3A%2010%0Azapret%3A%201.9%20%26%20co'
    $urlP = Call Report IssueUrl 'Pont1fe/zapret-launcher' '4.0.8' 'W' "сбой: a & b"
    Check 'заявка: описание проблемы — отдельным полем' ($urlP.EndsWith('&system=W&problem=' + [Uri]::EscapeDataString('сбой: a & b'))) 'True'
    # падение: время, версия и ошибка — без ключей и адресов серверов; в заявку идёт только начало
    $ex = New-Object Exception ('Не подключился к h.example.com: ' + $s1.Link)
    $crash = Call Report CrashText $ex $cfg (Get-Date '2026-11-12T18:00:00')
    Check 'падение: время, версия, тип ошибки' ($crash.StartsWith('12.11.2026 18:00:00 · ') -and $crash.Contains('System.Exception')) 'True'
    Check 'падение: без ключа и адреса сервера' ($crash.Contains('11111111') -or $crash.Contains('h.example.com')) 'False'
    $long = (1..40 | ForEach-Object { "строка $_" }) -join "`n"
    Check 'падение: в заявку — первые 14 строк' ((Call Report CrashSummary $long).Split("`n").Count) '14'
    Check 'падение: длинная строка обрезается' ((Call Report CrashSummary ('x' * 3000)).Length) '1501'
}

Section 'Не пускать мимо VPN' {
    $appPath = (Join-Path $work 'ZapretLauncher.exe')
    $appRules = List 'Discord.exe', 'ZapretLauncher.exe'
    Check 'выбор .exe уточняет правило по имени' (Call Routes AddAppPaths $appRules ([string[]]@($appPath))) $true
    Check 'остаются путь выбранной программы и остальные правила' ($appRules -join '|') ('Discord.exe|' + $appPath)
    Check 'повторный выбор не дублирует правило' (Call Routes AddAppPaths $appRules ([string[]]@($appPath))) $false
    $scope = Call VpnFirewall AppScope (List $appPath, $appPath, 'Claude.exe', (Join-Path $work 'missing.exe'))
    Check 'защита выбирает только действительные полные пути без дублей' ($scope -join ',') $appPath
    Check 'нет выбранных приложений — область защиты пуста' @(Call VpnFirewall AppScope (List)).Count '0'
    # Только снимок в памяти тестового процесса. В Windows правила не отправляются.
    $snapshot = TypeOf 'VpnFirewall+AppliedPolicy'
    $state = (TypeOf VpnFirewall).GetField('applied',$all)
    $oldPolicy = $state.GetValue($null)
    try {
        $held = [string[]]@($appPath.ToUpperInvariant(),'C:\test\outside.exe')
        $policy = [Activator]::CreateInstance($snapshot,[object[]]@('sample',[string[]]@($appPath),[uint64]1,$held))
        $state.SetValue($null,$policy)
        Check 'ожидание IP считается только в области защиты' (Field VpnFirewall IpHoldCount) 1
        Check 'путь ожидает IP независимо от регистра' (Call VpnFirewall HeldForIp $appPath) 'True'
        Check 'у сторонней программы нет отметки об ожидании IP' (Call VpnFirewall HeldForIp 'C:\test\outside.exe') 'False'
    } finally { $state.SetValue($null,$oldPolicy) }
    $rejected = $false
    try { Call VpnFirewall ApplyScoped $true ([uint64]0) $null }
    catch [ArgumentException] { $rejected = $true }
    Check 'WFP не допускает включение общей блокировки' $rejected 'True'
    $vl = [Activator]::CreateInstance((TypeOf VpnServer)); $vl.Name = 'V'; $vl.Link = 'vless://u@h.example.com:443?security=tls'
    $normal = (Call Vpn BuildConfig $vl 'split' (List 'deepl.com') (List)) | ConvertFrom-Json
    Check 'без блокировки — как раньше, через VPN' (@($normal.route.rules | Where-Object { $_.domain_suffix -contains 'deepl.com' -and $_.outbound -eq 'proxy' }).Count) '1'
    $byPath = (Call Vpn BuildConfig $vl 'split' (List) (List $appPath)) | ConvertFrom-Json
    Check 'точный путь совпадает в маршрутизации и блокировке Windows' (@($byPath.route.rules | Where-Object { $_.process_path -contains $appPath -and $_.outbound -eq 'proxy' }).Count) '1'
}

Section 'Атомарная замена VPN-ядра' {
    $base = Join-Path $work 'core-slot'
    $source = Join-Path $base 'source'
    New-Item -ItemType Directory -Force -Path $source | Out-Null
    $old = Join-Path $base 'test-core.exe'
    $sourceExe = Join-Path $source 'test-core.exe'
    $versionFile = Join-Path $base 'version.txt'
    Copy-Item -LiteralPath $Exe -Destination $old
    $ctor = [Reflection.BindingFlags]'Instance,Public,NonPublic'
    $slotType = TypeOf VpnCoreSlot
    $constructor = $slotType.GetConstructor($ctor,$null,[type[]]@([string],[string]),$null)
    $slot = $constructor.Invoke([object[]]@([string]$old,[string]$versionFile))
    Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;

public static class CoreInstallRace
{
    public static bool SingleDownload(MethodInfo method, object slot, string versionFile)
    {
        var finishDownload = new TaskCompletionSource<bool>();
        int attempts = 0;
        Func<string, bool> missing = version => version == null;
        Func<Task> download = async () =>
        {
            attempts++;
            await finishDownload.Task;
            File.WriteAllText(versionFile, "installed");
        };
        var args = new object[] { missing, download };
        var first = (Task)method.Invoke(slot, args);
        var second = (Task)method.Invoke(slot, args);
        bool waited = attempts == 1 && !first.IsCompleted && !second.IsCompleted;
        finishDownload.SetResult(true);
        return Task.WhenAll(first, second).Wait(5000) && waited && attempts == 1;
    }
}
'@
    $installIfNeeded = $slotType.GetMethod('InstallIfNeeded',$ctor)
    Check 'параллельные запросы ждут одну загрузку ядра' ([CoreInstallRace]::SingleDownload($installIfNeeded,$slot,$versionFile)) $true
    Set-Content -LiteralPath $versionFile -Value 'old' -Encoding ASCII
    $publish = $slotType.GetMethod('Publish',$ctor)
    $current = $slotType.GetProperty('Version',$ctor)
    $script:stops = 0
    $stop = [Func[Threading.Tasks.Task]]{ $script:stops++; [Threading.Tasks.Task]::CompletedTask }
    Set-Content -LiteralPath $sourceExe -Value 'invalid' -Encoding ASCII
    Throws 'битый образ проверяется до остановки' { $publish.Invoke($slot,[object[]]@([string]$source,'next',$stop,$null)).GetAwaiter().GetResult() } 'Invalid VPN core executable'
    Check 'рабочее ядро не останавливалось' $script:stops 0
    Copy-Item -LiteralPath $Exe -Destination $sourceExe -Force
    $script:starts = 0
    $start = [Func[Threading.Tasks.Task]]{
        $script:starts++
        if ($script:starts -eq 1) { throw 'activation failure' }
        [Threading.Tasks.Task]::CompletedTask
    }
    Throws 'ошибка запуска возвращает предыдущую сборку' { $publish.Invoke($slot,[object[]]@([string]$source,'next',$stop,$start)).GetAwaiter().GetResult() } 'activation failure'
    Check 'указатель восстановлен' $current.GetValue($slot) 'old'
    Check 'старое ядро запущено снова' $script:starts 2
    $publish.Invoke($slot,[object[]]@([string]$source,'next',$null,$null)).GetAwaiter().GetResult() | Out-Null
    Check 'полная новая сборка опубликована' $current.GetValue($slot) 'next'
    $reloaded = $constructor.Invoke([object[]]@([string]$old,[string]$versionFile))
    Check 'новый процесс читает опубликованный указатель' $current.GetValue($reloaded) 'next'
}

Section 'Восстановление в чистую папку и конфиденциальность' {
    $folder = Join-Path $work 'clean-restore'
    New-Item -ItemType Directory -Path $folder | Out-Null
    $instance = Join-Path $folder 'ZapretLauncher.exe'
    Copy-Item -LiteralPath $Exe -Destination $instance
    $copy = [Reflection.Assembly]::LoadFile($instance)
    $relative = @(Field Consts UserFiles)[0]
    $content = @{app='ZapretLauncher';config='{}';files=@{}}
    $content.files[$relative] = 'restore.example.com'
    $file = Join-Path $folder 'sample.zlbackup'
    Set-Content -LiteralPath $file -Encoding UTF8 -Value ($content | ConvertTo-Json -Compress)
    $copy.GetType('ZapretLauncher.SettingsBackup',$true).GetMethod('Restore',$all).Invoke($null,[object[]]@([string]$file))
    $domainFile = Join-Path (Join-Path $folder 'zapret') $relative
    Check 'на чистой установке восстановлен список сайтов' ([IO.File]::ReadAllText($domainFile)) 'restore.example.com'
    $secret = Join-Path $folder 'launcher.json'
    $acl = Get-Acl -LiteralPath $secret
    Check 'настройки не наследуют доступ от папки' $acl.AreAccessRulesProtected 'True'
    $rules = $acl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier])
    Check 'нет доступа групп Users, Everyone и Authenticated Users' @($rules | Where-Object { $_.IdentityReference.Value -in 'S-1-5-32-545','S-1-1-0','S-1-5-11' }).Count '0'
}

Section 'Маршруты в журнале соединений' {
    Check 'неизвестная цепочка не считается прямой' (Call Vpn ConnectionRoute $null) 'unknown'
    Check 'цепочка прямого соединения' (Call Vpn ConnectionRoute ([object[]]@('direct'))) 'direct'
    Check 'цепочка VPN имеет приоритет для туннеля поверх прямого выхода' (Call Vpn ConnectionRoute ([object[]]@('direct','proxy'))) 'proxy'
    $connectionType = $asm.GetType('ZapretLauncher.Vpn+Connection',$true)
    $rows = [Array]::CreateInstance($connectionType,2)
    $one = [Activator]::CreateInstance($connectionType); $one.Route = 'direct'; $rows.SetValue($one,0)
    $two = [Activator]::CreateInstance($connectionType); $two.Route = 'proxy'; $rows.SetValue($two,1)
    Check 'один хост с двумя маршрутами помечается смешанным' (Call Launcher GroupConnectionRoute $rows) 'mixed'
}

Section 'Временный маршрут и недавние ошибки VPN' {
    $saved = List 'Existing.exe'
    $trial = 'C:\Program Files\Steam\steamwebhelper.exe'
    $now = [DateTime]::UtcNow
    Check 'полный путь временно добавляется к маршрутам' ((Call Launcher EffectiveVpnApps $saved $trial ($now.AddMinutes(5)) $now 'split') -join '|') ('Existing.exe|' + $trial)
    Check 'путь не записывается в список' ($saved -join '|') 'Existing.exe'
    Check 'при истечении маршрут возвращается' ((Call Launcher EffectiveVpnApps $saved $trial $now $now 'split') -join '|') 'Existing.exe'
    Check 'в другом режиме пробный маршрут не применяется' ((Call Launcher EffectiveVpnApps $saved $trial ($now.AddMinutes(5)) $now 'ru') -join '|') 'Existing.exe'
    Check 'сбой DNS определяется отдельно от тайм-аута' (Call VpnFailureLog Kind 'ERROR dns: exchange failed for store.steampowered.com. IN A: i/o timeout') 'DNS'
    Check 'определяется тайм-аут' (Call VpnFailureLog Kind 'ERROR dial tcp 192.0.2.7:443: i/o timeout') 'Тайм-аут'
    Check 'определяется сброс' (Call VpnFailureLog Kind 'ERROR connection to store.steampowered.com:443: connection reset by peer') 'Сброс соединения'
    Check 'штатная запись игнорируется' ($null -eq (Call VpnFailureLog Kind 'INFO connection to store.steampowered.com:443')) 'True'
    $sample = '18:30:42 ERROR connection to store.steampowered.com:443: connection reset by peer (vless://secret)'
    Check 'в журнале видны время и домен без сырого сообщения' (Call VpnFailureLog Format $sample) '18:30:42 · Сброс соединения · store.steampowered.com'
}

Section 'Профили приложений и маршруты Steam' {
    $type = TypeOf VpnAppProfile
    $serverType = TypeOf VpnServer
    $main = [Activator]::CreateInstance($serverType)
    $main.Link = 'vless://11111111-1111-1111-1111-111111111111@main.example.org:443?security=tls'
    $exit = [Activator]::CreateInstance($serverType)
    $exit.Link = 'vless://22222222-2222-2222-2222-222222222222@dedicated.example.org:443?security=tls#Primary'
    $id = Call VpnAppProfile ServerId $exit.Link
    Check 'переименование сервера не сбрасывает закрепление' (Call VpnAppProfile ServerId ($exit.Link.Replace('#Primary', '#Renamed'))) $id
    Check 'нормализация IPv4-mapped IPv6' (Call VpnAppProfile NormalizeIp '::ffff:203.0.113.5') '203.0.113.5'
    Check 'некорректный IP отклоняется' (Call VpnAppProfile NormalizeIp 'not-an-ip') ''
    $pin = [Activator]::CreateInstance($type); $pin.App = 'C:\Apps\Steam\steam.exe'; $pin.Server = $id
    $direct = [Activator]::CreateInstance($type); $direct.App = 'C:\Apps\Steam\steam.exe'; $direct.Server = 'direct'; $direct.Network = 'home'
    $missing = [Activator]::CreateInstance($type); $missing.App = 'C:\Apps\Steam\steamwebhelper.exe'; $missing.Server = 'removed'
    $allProfiles = [Array]::CreateInstance($type, 3)
    $allProfiles[0] = $pin; $allProfiles[1] = $direct; $allProfiles[2] = $missing
    $servers = [Array]::CreateInstance($serverType, 1); $servers[0] = $exit
    $global = Call VpnAppProfile Active $allProfiles 'other'
    $local = Call VpnAppProfile Active $allProfiles 'home'
    Check 'закрепление действует в другой сети' $global[0].Server $id
    Check 'сетевое правило заменяет общее для того же приложения' (($local | Where-Object App -eq $pin.App).Server) 'direct'
    $method = (TypeOf Vpn).GetMethod('BuildProfileConfig', $all)
    $argsGlobal = [object[]]@($main, 'split', [string[]]@('store.steampowered.com'), [string[]]@('steam.exe'), $null, $null, 18888, 'test-secret', $null)
    $argsGlobal[5] = $servers
    $globalArray = [Array]::CreateInstance($type, $global.Count)
    $localArray = [Array]::CreateInstance($type, $local.Count)
    for ($i = 0; $i -lt $global.Count; $i++) { $globalArray[$i] = $global[$i]; $localArray[$i] = $local[$i] }
    $argsGlobal[4] = $globalArray
    $config = $method.Invoke($null, $argsGlobal) | ConvertFrom-Json
    $rules = $config.route.rules
    Check 'Steam закреплён за своим выходом' (($rules | Where-Object process_path -Contains $pin.App).outbound) 'app-out-0'
    Check 'отсутствующий выход блокируется' (($rules | Where-Object process_path -Contains $missing.App).action) 'reject'
    Check 'в режиме «Только выбранное» остальной трафик идёт напрямую' $config.route.final 'direct'
    Check 'проверка выхода требует авторизации' $config.inbounds[-1].users[0].username 'app-out-0'
    Check 'проверка привязана к нужному выходу' $rules[0].auth_user[0] 'app-out-0'
    $unknown = $rules | Where-Object { $_.type -eq 'logical' -and $_.action -eq 'reject' }
    Check 'защита неизвестного процесса работает только на TUN' ($unknown.rules[0].inbound -join ',') 'tun-in'
    Check 'неопределённый путь блокируется' ($unknown.rules[1].invert -and $unknown.rules[1].process_path_regex -eq '.+') $true
    Check 'TUN с закреплением содержит IPv6' (@($config.inbounds[0].address | Where-Object { $_ -like '*:*' }).Count) 1
    $previousBehavior = (Call Vpn BuildConfig $main 'split' (List 'selected.example.org') (List 'Selected.exe')) | ConvertFrom-Json
    Check 'без закреплений незнакомые сайты и игры сохраняют прямой маршрут' $previousBehavior.route.final 'direct'
    Check 'без закреплений не добавляется блокировка неопределённых процессов' (@($previousBehavior.route.rules | Where-Object action -eq 'reject').Count) 0
    Check 'без закреплений TUN сохраняет предыдущий IPv4-режим' ($previousBehavior.inbounds[0].address -join ',') '172.19.0.1/30'
    Check 'без закреплений список выбранных сайтов сохраняется' (($previousBehavior.route.rules | Where-Object domain_suffix).domain_suffix -join ',') 'selected.example.org'
    Check 'разные шлюзы с одним SSID получают разные ключи' ((Call Networks WifiId 'Guest' 'AA') -ne (Call Networks WifiId 'Guest' 'BB')) $true
    Check 'старый Wi-Fi ключ нельзя применить к новой сети автоматически' ((Call Networks WifiId 'Guest' 'AA') -ne 'wifi:Guest') $true
    Check 'неизвестный шлюз не создаёт общий профиль' (Call Networks WifiId 'Guest' $null) ''
    $argsGlobal[4] = $localArray
    $byNetwork = $method.Invoke($null, $argsGlobal) | ConvertFrom-Json
    $directRule = $byNetwork.route.rules | Where-Object process_path -Contains $direct.App
    $domainRule = $byNetwork.route.rules | Where-Object domain_suffix -Contains 'store.steampowered.com'
    Check 'прямой профиль обрабатывается раньше правила домена' ([Array]::IndexOf($byNetwork.route.rules, $directRule) -lt [Array]::IndexOf($byNetwork.route.rules, $domainRule)) $true
    Check 'прямой профиль использует прямой выход' $directRule.outbound 'direct'
    $exit.MissingFromSubscription = $true; $argsGlobal[4] = $globalArray
    $removed = $method.Invoke($null, $argsGlobal) | ConvertFrom-Json
    Check 'отмеченный как отсутствующий сервер не используется' (($removed.route.rules | Where-Object process_path -Contains $pin.App).action) 'reject'
    $assets = Call Vpn SteamAssets '<link href="https://store.fastly.steamstatic.com/a.css?v=1&amp;z=2"><script src="//store.fastly.steamstatic.com/b.js"></script><script src="https://steamstatic.com.example.org/c.js"></script>'
    Check 'выбираются CSS и JS с CDN Steam' ($assets -join '|') 'https://store.fastly.steamstatic.com/a.css?v=1&z=2|https://store.fastly.steamstatic.com/b.js'
    Check 'чужой хост исключается' (@(Call Vpn SteamAssets '<script src="https://steamstatic.com.example.org/c.js"></script>').Count) 0
}
Section 'Установщик: куда ставить' {
    # только проверки пути — сама установка (права папки, реестр) не вызывается
    Copy-Item -LiteralPath $Setup (Join-Path $work 'ZapretLauncherSetup.exe') -Force
    $inst = [Reflection.Assembly]::LoadFile((Join-Path $work 'ZapretLauncherSetup.exe')).GetType('Installer', $true)
    $bad = { param($d) $inst.GetMethod('IsBadPath').Invoke($null, @([string]$d)) }
    $foreign = { param($d) $inst.GetMethod('IsForeignFolder').Invoke($null, @([string]$d)) }
    Check 'корень диска — нельзя' (& $bad 'D:\') 'True'
    Check 'корень без слеша — нельзя' (& $bad 'D:') 'True'
    Check 'относительный путь — нельзя' (& $bad 'ZapretLauncher') 'True'
    Check 'сетевая папка-корень — нельзя' (& $bad '\\server\share') 'True'
    Check 'обычная папка — можно' (& $bad 'C:\ZapretLauncher') 'False'
    Check 'вложенная папка существующей установки отвергается' (& $foreign (Join-Path $work 'nested-target')) 'True'
    $tmp = Join-Path (Split-Path $work -Parent) ('install-target-'+[Guid]::NewGuid().ToString('N'))
    Check 'папки ещё нет — можно' (& $foreign $tmp) 'False'
    New-Item -ItemType Directory $tmp | Out-Null
    Check 'пустая папка — можно' (& $foreign $tmp) 'False'
    Set-Content (Join-Path $tmp 'photo.jpg') 'x'
    Check 'чужие файлы — нельзя' (& $foreign $tmp) 'True'
    Set-Content (Join-Path $tmp 'ZapretLauncher.exe') 'x'
    Check 'повреждённый лаунчер не разрешает перезапись' (& $foreign $tmp) 'True'
    Copy-Item -LiteralPath $Exe (Join-Path $tmp 'ZapretLauncher.exe') -Force
    Check 'папка со сборкой того же канала — обновление можно' (& $foreign $tmp) 'False'
    Check 'повторная проверка не объявляет установленный лаунчер чужим' (& $foreign $tmp) 'False'
    Copy-Item -LiteralPath $Setup (Join-Path $tmp 'ZapretLauncher.exe') -Force
    Check 'другой управляемый exe с именем лаунчера не подтверждает установку' (& $foreign $tmp) 'True'
    Copy-Item -LiteralPath $Exe (Join-Path $tmp 'ZapretLauncher.exe') -Force
    $match = $inst.GetMethod('MatchesChannel', $all)
    $testChannel = [Diagnostics.FileVersionInfo]::GetVersionInfo((Resolve-Path $Exe).Path).ProductVersion.EndsWith('-test')
    Check 'канал установщика совпадает с каналом лаунчера' $inst.GetField('Channel').GetRawConstantValue() (Field Consts TaskName)
    Check 'установщик создаёт ярлык своего канала' $inst.GetField('ShortcutName').GetRawConstantValue() (Field Consts Shortcut)
    Check 'версия установщика с учётом канала совпадает с лаунчером' $inst.GetProperty('DisplayVersion').GetValue($null) (Field AppVersion Display)
    Check 'доступность стабильных обновлений соответствует каналу' (Field AppVersion IsTest) $testChannel
    $payload = $inst.Assembly.GetManifestResourceStream('ZapretLauncher.exe')
    try {
        Check 'установщик содержит проверяемый лаунчер' (Get-FileHash -InputStream $payload -Algorithm SHA256).Hash (Get-FileHash -LiteralPath $Exe -Algorithm SHA256).Hash
    } finally { $payload.Dispose() }
    $helperStream = $asm.GetManifestResourceStream('ZapretLauncherCmd.exe')
    $helperBuffer = New-Object IO.MemoryStream
    try {
        $helperStream.CopyTo($helperBuffer)
        $helperAssembly = [Reflection.Assembly]::ReflectionOnlyLoad($helperBuffer.ToArray())
        $channel = $helperAssembly.GetType('Cmd',$true).GetField('TaskName',$all).GetRawConstantValue()
        Check 'помощник из ресурса совпадает с версией продукта' $channel $(if ($testChannel) { 'ZapretLauncherTest' } else { 'ZapretLauncher' })
        Check 'помощник и лаунчер используют одну очередь команд' $channel (Field Consts TaskName)
    }
    finally {
        $helperStream.Dispose()
        $helperBuffer.Dispose()
    }
    Check 'установщик сохраняет полный номер версии' ($inst.GetProperty('Version').GetValue($null)) (Field AppVersion Value)
    Check 'версия уже установленного exe сохраняет четвёртую цифру' ($inst.GetMethod('InstalledVersion').Invoke($null, [object[]]@([string]$tmp))) (Field AppVersion Value)
    Check 'файловая версия установщика совпадает с версией лаунчера' ([Diagnostics.FileVersionInfo]::GetVersionInfo((Resolve-Path $Setup).Path).FileVersion) ([Diagnostics.FileVersionInfo]::GetVersionInfo((Resolve-Path $Exe).Path).FileVersion)
    Check 'папка установки соответствует каналу' $inst.GetField('DefaultDirectory').GetRawConstantValue() $(if ($testChannel) {'C:\ZapretLauncher-Test'} else {'C:\ZapretLauncher'})
    Check 'тестовый установщик отвергает стабильную сборку' ($match.Invoke($null,[object[]]@('4.1.1'))) (!$testChannel)
    Check 'стабильный установщик отвергает тестовую сборку' ($match.Invoke($null,[object[]]@('4.1.2-test'))) $testChannel
}
Section 'Надёжность и защита' {
    # список ключей: сервер с неподдерживаемым транспортом пропускается, один такой ключ — понятная ошибка
    $list = (Call Vpn Parse "vless://u@a.example.com:443?type=kcp#Bad`nvless://u@b.example.com:443?security=tls#Good").Result
    Check 'список ключей: плохой сервер не ломает остальные' (($list | ForEach-Object Name) -join ',') 'Good'
    Throws 'один плохой ключ — понятная ошибка' { (Call Vpn Parse 'vless://u@a.example.com:443?type=kcp').GetAwaiter().GetResult() } 'не поддерживается'

    # самообновление ставит только лаунчер нужной версии; подмену удаляет
    $exe = Join-Path $work 'ZapretLauncher.exe'
    $fake = Join-Path $work 'fake.exe'; [IO.File]::WriteAllText($fake, 'not an exe')
    Throws 'самообновление: не exe' { Call SelfUpdate Verify $fake '4.0.5' $false } 'повреждён'
    Check 'самообновление: подмена удалена' (Test-Path $fake) 'False'
    $old = Join-Path $work 'old.exe'; Copy-Item $exe $old
    Throws 'самообновление: версия старее нужной' { Call SelfUpdate Verify $old '99.0.0' $false } 'не похож'
    $ok = Join-Path $work 'ok.exe'; Copy-Item $exe $ok
    Call SelfUpdate Verify $ok (Field AppVersion Value) $true
    Check 'самообновление: нужная версия принимается' (Test-Path $ok) 'True'
    Check 'четырёхкомпонентная версия новее базовой' (Call Util TestNewer '4.1.3.1' '4.1.3') 'True'
    Check 'после исправления базовая версия считается старой' (Call Util TestNewer '4.1.3' '4.1.3.1') 'False'

    # испорченный launcher.json не затирается настройками по умолчанию молча
    $cfgFile = Join-Path $work 'launcher.json'
    [IO.File]::WriteAllText($cfgFile, '{"VpnServers":[{"Name":"x"')
    $c = Call Config Load
    Check 'испорченный launcher.json: как новая установка, копия отложена' ("{0} {1} {2}" -f (Field Config Broken), (Field Config Fresh), (Test-Path "$cfgFile.broken")) 'True True True'
    $c.Save()
    Check 'сохранение: файл читается, временного не осталось' ("{0} {1}" -f ($null -ne ((Get-Content $cfgFile -Raw) | ConvertFrom-Json)), (Test-Path "$cfgFile.tmp")) 'True False'
    Remove-Item $cfgFile, "$cfgFile.broken" -ErrorAction SilentlyContinue

    # удаление стирает только свои файлы — и знает их все
    $own = @(Field Uninstaller OwnFiles) + @(Field Uninstaller OwnDirs)
    Check 'удаление убирает замеры VPN' ($own -contains 'vpn-measurements.json') 'True'
    Check 'удаление убирает историю VPN' ($own -contains 'vpn-history.json') 'True'
    Check 'удаление убирает предыдущую копию установщика' ($own -contains 'ZapretLauncher.exe.setup-prev') 'True'
    $mine = @((Field Paths Config), (Field Paths Log), (Field Paths History), (Field Paths HostsCache), (Field Paths HostsBackup), (Field Paths Zapret),
              (Field Paths Backup), (Field Paths Temp), (Field Paths TgDir), (Field Vpn Dir), (Field SitePresets Cache), (Field SelfUpdate PrevFile), (Field TaskbarMenu Helper)) |
            ForEach-Object { Split-Path $_ -Leaf }
    Check 'удаление знает все файлы лаунчера' (@($mine | Where-Object { $own -notcontains $_ }) -join ',') ''

    # запуск утилит: зависшая снимается по таймауту, а много текста в потоке ошибок не вешает лаунчер
    $run = (TypeOf Util).GetMethods($all) | Where-Object { $_.Name -eq 'Run' -and $_.GetParameters().Count -eq 6 }
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $a = [object[]]@('powershell.exe', '-NoProfile -Command Start-Sleep 10', $null, 700, $null, $null)
    $rc = $run.Invoke($null, $a)
    Check 'утилита: зависшая снимается по таймауту' ("{0} {1}" -f $rc, ($sw.Elapsed.TotalSeconds -lt 5)) '-1 True'
    $a = [object[]]@('cmd.exe', '/c for /L %i in (1,1,4000) do @echo stderr-line-with-some-text-to-fill-the-pipe 1>&2', $null, 30000, $null, $null)
    $rc = $run.Invoke($null, $a)
    Check 'утилита: много текста в потоке ошибок не вешает' ("{0} {1}" -f $rc, ($a[2].Length -gt 100000)) '0 True'

    # папка, которую может менять любой пользователь, распознаётся
    $d = Join-Path $work 'acl'; New-Item -ItemType Directory $d -Force | Out-Null
    $admin = New-Object Security.Principal.SecurityIdentifier 'S-1-5-32-544'
    $acl = New-Object Security.AccessControl.DirectorySecurity
    $acl.SetOwner($admin)
    $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($admin, 'FullControl', 'Allow')))
    Check 'папка: только администраторы могут менять' (Call InstallDirectorySecurity NeedsLock $acl) 'False'
    $namedUser = New-Object Security.Principal.SecurityIdentifier 'S-1-5-21-100-101-102-1050'
    $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($namedUser, 'Modify', 'Allow')))
    Check 'папка: явное право записи отдельного пользователя распознаётся' (Call InstallDirectorySecurity OthersCanWrite $acl) 'True'
    # владелец — сам пользователь (в GitHub Actions тесты идут от администратора, и владельцем новой папки сразу были бы «Администраторы»)
    $acl = Get-Acl $d; $acl.SetOwner([Security.Principal.WindowsIdentity]::GetCurrent().User); Set-Acl $d $acl
    Check 'папка: владелец — обычный пользователь, значит закрывать' (Call Shell NeedsLock $d) 'True'
    $acl = Get-Acl $d
    $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule((New-Object Security.Principal.SecurityIdentifier 'S-1-5-11'), 'Modify', 'ContainerInherit,ObjectInherit', 'None', 'Allow')))
    Set-Acl $d $acl
    Check 'папка: «Прошедшие проверку» могут менять' (Call Shell OthersCanWrite $d) 'True'
}

Section 'Перетаскивание в окно' {
    $drop = { param($files, $text) $a = New-Object 'System.Collections.Generic.List[string]'; $s = New-Object 'System.Collections.Generic.List[string]'; Call Routes ParseDrop (List @($files)) $text $a $s; @{ Apps = ($a -join '|'); Sites = ($s -join '|') } }
    $r = & $drop @('C:\Program Files\Spotify\Spotify.exe', 'C:\docs\readme.txt', 'C:\Program Files\Spotify\Spotify.exe', 'C:\Games\My Game.exe') ''
    Check 'программы: только .exe, пути целиком, без повторов' $r.Apps 'C:\Program Files\Spotify\Spotify.exe|C:\Games\My Game.exe'
    $r = & $drop @() "https://www.YouTube.com/watch?v=1 и discord.gg/abc`nпросто текст"
    Check 'сайты из ссылки и текста' $r.Sites 'youtube.com|discord.gg'
    $r = & $drop @() ((1..25 | ForEach-Object { "site$_.com" }) -join ' ')
    Check 'сайтов не больше 20' ($r.Sites.Split('|').Count) (Field Routes DropSitesMax)
    $hint = { param($apps, $sites, $page) Call Launcher DropHintText (List @($apps)) (List @($sites)) $page }
    Check 'подсказка: программа — через VPN' (& $hint @('C:\Program Files\Spotify\Spotify.exe') @() '') 'Отпустите: Spotify.exe — через VPN'
    Check 'подсказка: на «Доменах» — в обход, длинный список сокращён' (& $hint @() @('a.com', 'b.com', 'c.com') 'Domains') 'Отпустите: a.com, b.com и ещё 1 — в обход'
    Check 'подсказка: вкладка «Не трогать»' (& $hint @() @('a.com') 'Exclude') 'Отпустите: a.com — в «Не трогать»'
    Check 'подсказка: сайт вместе с программой — туда же, в VPN' (& $hint @('C:\x\Spotify.exe') @('a.com') '') 'Отпустите: Spotify.exe — через VPN; a.com — через VPN'
    Check 'подсказка: вне «Доменов» и VPN — спрошу' (& $hint @() @('a.com') '') 'Отпустите: a.com — спрошу: в обход или через VPN'
}

Section 'Темы и картинка на фоне' {
    $pal = { param($theme, $dark, $transparent, $accent, $wallpaper) Call Theme Palette $theme $dark $transparent $accent $wallpaper }
    Check 'Ночь: чёрный фон' ((& $pal 'night' $true $false 'violet' $false)['WindowBg']) '#000000'
    $ocean = & $pal 'ocean' $true $false 'teal' $false
    Check 'Океан: свой фон и бирюзовый акцент' ("{0} {1}" -f $ocean['MidBg'], $ocean['Accent']) '#0A1B25 #1FB89A'
    Check 'Океан: мягкий акцент посчитан под синий фон, а не взят из тёмной темы' ($ocean['AccentSoft'] -ne '#1A2F2B') 'True'
    Check 'Закат: тёплые подписи' ((& $pal 'sunset' $true $false 'orange' $false)['Muted']) '#A58A98'
    Check 'готовые темы — с акцентом из списка' ((Field Theme PresetAccents).Values | Where-Object { -not (Field Theme Accents).ContainsKey($_) }).Count 0
    $wp = & $pal 'dark' $true $false 'teal' $true
    Check 'картинка: панели и карточки полупрозрачные' ("{0} {1}" -f $wp['MidBg'], $wp['CardRaised']) '#99121317 #D9191B20'
    Check 'картинка: фон окна остаётся плотным' $wp['WindowBg'] '#0D0E11'
    Check 'с Mica картинка не учитывается' ((& $pal 'dark' $true $true 'teal' $true)['MidBg']) '#33000000'
    Check 'светлая тема без изменений' ((& $pal 'light' $false $false 'teal' $false)['WindowBg']) '#F3F2FA'
    Add-Type -AssemblyName System.Drawing
    $dir = Join-Path $env:TEMP ('zl-wp-' + [guid]::NewGuid().ToString('N')); New-Item -ItemType Directory $dir | Out-Null
    $bmp = New-Object Drawing.Bitmap 2400, 1200; $bmp.Save("$dir\big.png", [Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
    [IO.File]::WriteAllText("$dir\bad.png", 'not a picture')
    $img = Call Launcher LoadWallpaper "$dir\big.png"
    Check 'картинка: крупная уменьшается до 1600 по ширине' $img.PixelWidth 1600
    Check 'картинка: битый файл — не загружается' ($null -eq (Call Launcher LoadWallpaper "$dir\bad.png")) 'True'
    Remove-Item $dir -Recurse -Force
}

Section 'Гонка стратегий' {
    $fill = { param($ok, $total) [string]::Format([Globalization.CultureInfo]::InvariantCulture, '{0}', (Call Launcher RaceFill $ok $total)) }
    Check 'дорожка: доля открытых сайтов' (& $fill 3 4) '0.75'
    Check 'дорожка: ни одного — короткий отрезок, а не пусто' ("{0} {1}" -f (& $fill 0 4), (& $fill 0 0)) '0.04 0.04'
    Check 'дорожка: не длиннее финиша' (& $fill 5 4) '1'
    Check 'лидер: стратегия, сайты и скорость' (Call Launcher RaceLeaderText 'ALT2' 3 4 420) 'Лидер: ALT2 · 3/4 · 420 мс'
    Check 'лидер без скорости — без «мс»' (Call Launcher RaceLeaderText 'ALT2' 0 4 0) 'Лидер: ALT2 · 0/4'
}
Section 'Талисман' {
    $srType = TypeOf SiteResult
    function Res([bool[]]$ok) { $l = [Activator]::CreateInstance([System.Collections.Generic.List`1].MakeGenericType($srType)); foreach ($o in $ok) { $r = [Activator]::CreateInstance($srType); $r.Name = 'x'; $r.Ok = $o; $l.Add($r) }; , $l }
    $mood = { param($state, $checking, $busy, $res) Call Launcher MascotMood $state $checking $busy $res }
    Check 'выключен — спит' (& $mood 'off' $false $false $null) 'sleep'
    Check 'включается — занят, а не спит' (& $mood 'off' $false $true $null) 'busy'
    Check 'проверка сайтов — занят' (& $mood 'on' $true $false (Res @($true))) 'busy'
    Check 'всё открывается — радуется' (& $mood 'on' $false $false (Res @($true, $true, $true))) 'happy'
    Check 'что-то не открывается — хмурится' (& $mood 'on' $false $false (Res @($true, $false))) 'sad'
    Check 'сбой обхода — хмурится' (& $mood 'error' $false $false $null) 'sad'
    Check 'пауза на время VPN — спокоен' (& $mood 'pause' $false $false (Res @($false))) 'calm'
    Check 'ещё не проверял — спокоен' (& $mood 'on' $false $false $null) 'calm'
    Check 'подсказка у каждого настроения своя' ((@('sleep', 'busy', 'sad', 'happy', 'calm') | ForEach-Object { Call Launcher MascotTip $_ } | Select-Object -Unique).Count) 5
}
Section 'Перевод' {
    Call I18n Init 'en'
    $cyr = New-Object Text.RegularExpressions.Regex '[А-Яа-яЁё]'
    $map = Field I18n Map
    foreach ($kv in $map.GetEnumerator()) { if ($kv.Value.Trim().Length -eq 0 -or $cyr.IsMatch($kv.Value)) { Fail "перевод '$($kv.Key)'" "'$($kv.Value)' — пары в I18n.cs сдвинулись?" } }
    # сообщения, собранные из частей, переводятся целиком
    foreach ($m in @('Подписка VPN заканчивается: 09.11.2026 12:00 (осталось дней: 3). Продлите её у своего провайдера',
                     'Трафик подписки VPN почти закончился: использовано 95.0 ГБ из 100.0 ГБ', 'VPN: режим из меню значка — Россия напрямую')) {
        $tr = Call I18n T $m; if ($cyr.IsMatch($tr)) { Fail "перевод сообщения" $tr }
    }
    # вся разметка окна, мини-окна и стилей должна переводиться целиком (название языка в выборе языка — нарочно на своём языке)
    $keep = @('Русский')
    foreach ($r in 'ui.xaml', 'flyout.xaml', 'styles.xaml') {
        $xaml = (New-Object IO.StreamReader ($asm.GetManifestResourceStream($r), [Text.Encoding]::UTF8)).ReadToEnd()
        foreach ($m in [regex]::Matches($xaml, '(Text|Content|ToolTip|Tag)="([^"]*)"')) {
            $v = [Net.WebUtility]::HtmlDecode($m.Groups[2].Value)
            if ($cyr.IsMatch($v) -and $keep -notcontains $v -and $cyr.IsMatch((Call I18n T $v))) { Fail "перевод из ${r}" "'$v' -> '$(Call I18n T $v)'" }
        }
    }
    foreach ($s in 'Общение', 'Медиа', 'Соцсети', 'Работа', 'ИИ', 'Готовые наборы', 'Сторож сменил стратегию', 'Вернуть прежнюю', 'Только важное',
                   'Сторож: не открывается YouTube (проверка 2 из 5)', 'Сторож: перезапускаю текущую стратегию — проверю ещё раз через минуту',
                   'Показаны первые 300 — остальные найдёт поиск', 'Работает 01:24:07', 'Запущена стратегия: ALT11',
                   'Это ключ AmneziaVPN — сам ключ лаунчер открыть не может. В приложении Amnezia откройте подписку → «Файлы конфигурации», скачайте файл нужной страны и добавьте его кнопкой «Файл AmneziaWG…»',
                   'Туннель AmneziaWG не поднялся: handshake did not complete', 'В файле настроек AmneziaWG нет поля Endpoint',
                   'Ядро AmneziaWG обновлено до версии 3.2.0', 'Ядро AmneziaWG: установлена версия 3.1.0, доступна 3.2.0', 'Ядро AmneziaWG: установлена версия 3.1.0 (последняя)') {
        $t = Call I18n T $s
        if ($cyr.IsMatch($t)) { Fail "перевод '$s'" $t } else { Ok $s }
    }
    # пустые состояния: заголовок и подсказка переводятся
    foreach ($s in 'Проверьте написание или сократите запрос', 'Снимите фильтр или измените запрос', 'Своих доменов пока нет', 'Исключений нет',
                   'Сюда добавляют сайты, которые ломаются от обхода', 'Добавьте сайт, который нужно разблокировать, или выберите готовый набор',
                   'Добавьте сайты, которым нужен VPN', 'Добавьте программы, которым нужен VPN', 'Стратегий пока нет', 'Они появятся, когда скачается zapret', 'Список пуст') {
        if ($cyr.IsMatch((Call I18n T $s))) { Fail "перевод '$s'" } else { Ok $s }
    }
    Field SitePresets All | ForEach-Object { $_.Group } | Select-Object -Unique | ForEach-Object { if ($cyr.IsMatch((Call I18n T $_))) { Fail "перевод вкладки '$_'" } }
    # «Что нового» показывается и на английском — каждый пункт каждой версии должен переводиться
    $whatsNew = Field Launcher WhatsNew
    foreach ($kv in $whatsNew.GetEnumerator()) { foreach ($item in $kv.Value) { if ($cyr.IsMatch((Call I18n T $item))) { Fail "перевод «Что нового» $($kv.Key)" $item } } }
    Check 'в «Что нового» есть текущая версия' ($whatsNew.ContainsKey((Field AppVersion Value))) 'True'
}

Section 'Архивы Flowseal 1.x и 2.x' {
    foreach ($generation in 1, 2) {
        $root = Join-Path $work "flowseal-$generation"
        $release = Join-Path $root "release $generation"
        $engineName = if ($generation -eq 1) { 'winws.exe' } else { 'winws2.exe' }
        $engine = Join-Path $release "bin\$engineName"
        $bat = Join-Path $release 'general.bat'
        New-Item -ItemType Directory -Force (Join-Path $release 'bin'), (Join-Path $release 'lua') | Out-Null
        New-Item -ItemType File $engine | Out-Null
        Set-Content (Join-Path $release 'service.bat') ('set "LOCAL_VERSION=' + $generation + '.0.0"')
        Set-Content $bat ('start "zapret" /min "%BIN%' + $engineName + '" --filter-tcp=443')
        Check "Flowseal $generation без DLL и драйвера отклоняется" (Call Zapret DistributionDirectory $root) $null
        foreach ($binary in 'WinDivert.dll', 'WinDivert64.sys', 'cygwin1.dll') {
            New-Item -ItemType File (Join-Path $release "bin\$binary") | Out-Null
        }
        if ($generation -eq 2) {
            Check 'Flowseal 2 без Lua отклоняется' (Call Zapret DistributionDirectory $root) $null
            foreach ($lua in 'blobs.lua', 'zapret-lib.lua', 'zapret-antidpi.lua', 'wssize-compensate.lua', 'wssize-retry.lua') {
                New-Item -ItemType File (Join-Path $release "lua\$lua") | Out-Null
            }
        }
        Check "Flowseal $generation распознаётся" (Call Zapret DistributionDirectory $root) $release
        Check "Flowseal $generation выбирает своё ядро" (Call Zapret EnginePath $release) $engine
        Check "Flowseal $generation при откате лаунчера до 4.1.2" (Call Zapret NeedsLegacyEngine '4.1.2' $release) ($generation -eq 2)
        Check "Flowseal $generation совместим с 4.1.3" (Call Zapret NeedsLegacyEngine '4.1.3' $release) 'False'
        $psi = Call Zapret StrategyProcess $bat $engine
        if ($generation -eq 1) {
            Check 'Flowseal 1 запускает ядро напрямую' $psi.FileName $engine
            Check 'Flowseal 1 передаёт аргументы стратегии' $psi.Arguments '--filter-tcp=443'
        } else {
            Check 'Flowseal 2 выполняет скрытую копию стратегии' $psi.FileName 'cmd.exe'
            Check 'Flowseal 2 использует имя копии без пути' $psi.Arguments '/d /c ".launcher-strategy.cmd"'
            Check 'Flowseal 2 работает из папки распакованного архива' $psi.WorkingDirectory $release
            Check 'Flowseal 2 пропускает отдельную проверку обновлений' $psi.EnvironmentVariables['NO_UPDATE_CHECK'] '1'
            Check 'Flowseal 2 сохраняет оригинальную стратегию' (Get-Content $bat) 'start "zapret" /min "%BIN%winws2.exe" --filter-tcp=443'
            Check 'Flowseal 2 запускает ядро в существующей консоли' (Get-Content (Join-Path $release '.launcher-strategy.cmd')) 'start "zapret" /b "%BIN%winws2.exe" --filter-tcp=443'

            $probe = Join-Path $work 'ConsoleProbe.exe'
            Add-Type -OutputAssembly $probe -OutputType ConsoleApplication -TypeDefinition @'
using System;
using System.IO;
using System.Runtime.InteropServices;
public static class ConsoleProbe
{
    [DllImport("kernel32.dll")] static extern IntPtr GetConsoleWindow();
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
    public static void Main(string[] args)
    {
        File.WriteAllText(Environment.GetEnvironmentVariable("ZL_CONSOLE_PROBE"),
            IsWindowVisible(GetConsoleWindow()).ToString() + "|" + string.Join(" ", args));
    }
}
'@
            Copy-Item -LiteralPath $probe -Destination $engine -Force
            Add-Content (Join-Path $release 'service.bat') 'set "TEST_SERVICE=ready"'
            Set-Content $bat @'
@echo off
set "BIN=%~dp0bin\"
call "%~dp0service.bat"
start "zapret" /min "%BIN%winws2.exe" --filter-tcp=443 ^
    %TEST_SERVICE%
'@
            $psi = Call Zapret StrategyProcess $bat $engine
            $result = Join-Path $work 'console-probe.txt'
            $psi.EnvironmentVariables['ZL_CONSOLE_PROBE'] = $result
            $launch = [Diagnostics.Process]::Start($psi)
            try {
                if (!$launch.WaitForExit(5000)) { $launch.Kill(); throw 'The test BAT did not exit.' }
            } finally { $launch.Dispose() }
            for ($attempt = 0; $attempt -lt 50 -and !(Test-Path -LiteralPath $result); $attempt++) { Start-Sleep -Milliseconds 100 }
            Check 'дочернее ядро без видимого окна получает переменные service.bat' $(if (Test-Path -LiteralPath $result) { [IO.File]::ReadAllText($result) }) 'False|--filter-tcp=443 ready'
        }
        $current = Join-Path $root 'restored'
        Call Zapret RecoverInstallation $current $release
        Check "Flowseal $generation восстанавливается из резервной папки" (Call Zapret VersionOf $current) "$generation.0.0"
    }
}

Section 'Прерванный откат ядра и каналы автокопии' {
    foreach ($phase in 1, 2, 3) {
        $root = Join-Path $work "rollback-phase-$phase"
        $current = Join-Path $root 'zapret'
        $old = Join-Path $root 'zapret.old'
        $swap = "$current.swap"
        $incoming = if ($phase -eq 1) { $old } else { $current }
        $outgoing = if ($phase -eq 3) { $old } else { $swap }
        New-Item -ItemType Directory -Force (Join-Path $incoming 'bin'), (Join-Path $outgoing 'bin') | Out-Null
        Set-Content (Join-Path $incoming 'service.bat') 'set "LOCAL_VERSION=1.10.4"'
        Set-Content (Join-Path $outgoing 'service.bat') 'set "LOCAL_VERSION=2.0.0"'
        New-Item -ItemType File (Join-Path $incoming 'bin\winws.exe'), (Join-Path $outgoing 'bin\winws2.exe') | Out-Null
        Call Zapret RecoverInstallation $current $old
        Check "откат $phase сохраняет рабочее ядро" (Call Zapret VersionOf $current) $(if ($phase -eq 1) { '2.0.0' } else { '1.10.4' })
        Check "откат $phase сохраняет резервное ядро" (Call Zapret VersionOf $old) $(if ($phase -eq 1) { '1.10.4' } else { '2.0.0' })
        Check "откат $phase завершает обмен папок" (Test-Path $swap) 'False'
    }
    foreach ($operation in 'install', 'rollback') {
        $root = Join-Path $work "pending-$operation"
        $current = Join-Path $root 'zapret'
        $backup = Join-Path $root 'zapret.old'
        $prior = if ($operation -eq 'install') { $backup } else { "$current.swap" }
        foreach ($entry in @(@($current, '2.0.0', 'winws2.exe'), @($prior, '1.10.4', 'winws.exe'))) {
            New-Item -ItemType Directory -Force (Join-Path $entry[0] 'bin') | Out-Null
            Set-Content (Join-Path $entry[0] 'service.bat') ('set "LOCAL_VERSION=' + $entry[1] + '"')
            New-Item -ItemType File (Join-Path $entry[0] ('bin\' + $entry[2])) | Out-Null
        }
        $pending = if ($operation -eq 'install') { $current } else { $prior }
        New-Item -ItemType File (Join-Path $pending ".launcher-$operation-pending") | Out-Null
        Call Zapret RecoverInstallation $current $backup
        Check "незавершённый $operation восстанавливает проверенное ядро" (Call Zapret VersionOf $current) '1.10.4'
        Check "незавершённый $operation убирает метку" (Test-Path (Join-Path $current ".launcher-$operation-pending")) 'False'
        if ($operation -eq 'rollback') {
            Check 'отменённый откат сохраняет резервное ядро' (Call Zapret VersionOf $backup) '2.0.0'
        }
    }

    $ipset = Join-Path $work 'test-ipset'
    New-Item -ItemType Directory -Force (Join-Path $ipset 'lists') | Out-Null
    $activeFile = Join-Path $ipset 'lists\ipset-all.txt'
    [IO.File]::WriteAllText($activeFile, '')
    $fetchFails = [Func[Threading.Tasks.Task[string]]] { throw 'download failed' }
    Throws 'загрузка списка сообщает об ошибке' { (Call Zapret SetIpsetIn $ipset 'loaded' $fetchFails).GetAwaiter().GetResult() } 'download failed'
    Check 'ошибка загрузки сохраняет режим IPSet' (Call Zapret IpsetMode $ipset) 'any'
    $fetch = [Func[Threading.Tasks.Task[string]]] { [Threading.Tasks.Task]::FromResult('192.0.2.0/24') }
    (Call Zapret SetIpsetIn $ipset 'loaded' $fetch).GetAwaiter().GetResult()
    Check 'первая загрузка сразу включает список IPSet' (Call Zapret IpsetMode $ipset) 'loaded'
    Check 'скачанный список находится в активном файле' ([IO.File]::ReadAllText($activeFile)) '192.0.2.0/24'

    $channelDirectory = if (Field AppVersion IsTest) { 'ZapretLauncherTest' } else { 'ZapretLauncher' }
    Check 'автокопия находится в папке текущего канала' (Split-Path (Split-Path (Field SettingsBackup AutoFile)) -Leaf) $channelDirectory
}

Section 'Исправления аудита: файлы, импорт и откат' {
    Add-Type -Path (Join-Path $PSScriptRoot 'DownloadProbe.cs') -ReferencedAssemblies System.Net.Http
    foreach ($userCancellation in $false,$true) {
        Check "прерванная загрузка: отмена=$userCancellation, файл удалён" ([DownloadProbe]::Run($asm,(Join-Path $work 'interrupted.bin'),$userCancellation).GetAwaiter().GetResult()) 'True'
    }
    foreach ($name in 'general.bat','general (ALT2).bat') { Check "стратегия $name разрешена" (Call Zapret SafeStrategyName $name) 'True' }
    foreach ($name in 'C:\Users\Public\outside.bat','..\outside.bat','service.bat','service (x).bat','x.exe','') { Check "внешняя стратегия $name запрещена" (Call Zapret SafeStrategyName $name) 'False' }
    $configPath = Field Paths Config
    [IO.File]::WriteAllText($configPath,'{"Strategy":"general.bat"}')
    $badBackup = Join-Path $work 'external.zlbackup'
    @{app='ZapretLauncher';config='{"Strategy":"C:\\Users\\Public\\outside.bat"}';files=@{}} | ConvertTo-Json -Compress | Set-Content $badBackup -Encoding UTF8
    Throws 'импорт не принимает внешний bat' { Call SettingsBackup Restore $badBackup } 'небезопасные'
    Check 'небезопасный импорт не изменил настройки' ([IO.File]::ReadAllText($configPath)) '{"Strategy":"general.bat"}'
    $atomic = Join-Path $work 'atomic.txt'; [IO.File]::WriteAllText($atomic,'old')
    $handle = [IO.File]::Open($atomic,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
    $failed=$false
    try { Call Util WriteAtomicText $atomic 'new' } catch { $failed=$true } finally { $handle.Dispose() }
    Check 'ошибка атомарной замены видна вызывающему' $failed 'True'
    Check 'ошибка замены сохранила старый файл' ([IO.File]::ReadAllText($atomic)) 'old'
    Check 'временные файлы убраны' (@(Get-ChildItem $work -Filter 'atomic.txt*.tmp').Count) 0
    Call Util WriteAtomicText $atomic 'new'
    Check 'атомарная замена успешна' ([IO.File]::ReadAllText($atomic)) 'new'

    $cfg = New-Object ZapretLauncher.Config
    $cfg.Strategy='general.bat'; $profile=New-Object ZapretLauncher.NetProfile; $profile.Strategy='general.bat'
    $cfg.NetworkProfiles['home']=$profile; $cfg.BlockedSites.Add('old-site')
    $snapshot=(TypeOf RepairSnapshot).GetConstructor([type[]]@((TypeOf Config))).Invoke([object[]]@($cfg.PSObject.BaseObject))
    $cfg.Strategy='general (ALT).bat'; $cfg.NetworkProfiles.Clear(); $cfg.BlockedSites.Clear()
    $snapshot.GetType().GetMethod('Restore').Invoke($snapshot,[object[]]@($cfg.PSObject.BaseObject)) | Out-Null
    Check 'откат вернул стратегию' $cfg.Strategy 'general.bat'
    Check 'откат вернул профиль сети' $cfg.NetworkProfiles['home'].Strategy 'general.bat'
    Check 'откат вернул список блокировок' ($cfg.BlockedSites -join ',') 'old-site'

    foreach ($scenario in 'activation-fails','staging-missing','success') {
        $root=Join-Path $work ('swap-'+$scenario); $current=Join-Path $root 'current'; $backup=Join-Path $root 'backup'; $stage=Join-Path $root 'stage'
        New-Item -ItemType Directory -Force $current,$backup | Out-Null
        [IO.File]::WriteAllText((Join-Path $current 'version'),'old'); [IO.File]::WriteAllText((Join-Path $backup 'version'),'older')
        if ($scenario -ne 'staging-missing') { New-Item -ItemType Directory $stage | Out-Null; [IO.File]::WriteAllText((Join-Path $stage 'version'),'new') }
        $script:failActivation=$scenario -eq 'activation-fails'
        $activate=[Func[Threading.Tasks.Task]] { if ($script:failActivation) { throw 'activation failure' }; $completed=New-Object 'Threading.Tasks.TaskCompletionSource[int]'; $completed.SetResult(0); $completed.Task }
        $task=Call Zapret InstallDirectory $stage $current $backup $activate
        try { $task.GetAwaiter().GetResult() | Out-Null } catch { }
        Check "замена ${scenario}: состояние задачи" $task.IsFaulted ($scenario -ne 'success')
        Check "замена ${scenario}: рабочая версия" ([IO.File]::ReadAllText((Join-Path $current 'version'))) $(if($scenario -eq 'success') {'new'} else {'old'})
        Check "замена ${scenario}: сохранён откат" ([IO.File]::ReadAllText((Join-Path $backup 'version'))) $(if($scenario -eq 'success') {'old'} else {'older'})
    }
    $recovery = Join-Path $work 'interrupted-zapret'
    $live = Join-Path $recovery 'zapret'; $old = Join-Path $recovery 'zapret.old'; $held = "$old.previous"
    foreach ($candidate in $old, $held) {
        New-Item -ItemType Directory -Force (Join-Path $candidate 'bin') | Out-Null
        Set-Content (Join-Path $candidate 'service.bat') ('set "LOCAL_VERSION=' + (Split-Path $candidate -Leaf) + '"')
        New-Item -ItemType File (Join-Path $candidate 'bin\winws.exe') | Out-Null
    }
    Call Zapret RecoverInstallation $live $old
    Check 'после прерывания вернулась предыдущая рабочая папка' (Call Zapret VersionOf $live) 'zapret.old'
    Check 'предыдущий откат остался доступен' (Call Zapret VersionOf $old) 'zapret.old.previous'
    $clash="proxies:`n  - name: demo`n    type: vmess`n    server: example.com`n    port: 443`n    uuid: 11111111-1111-1111-1111-111111111111`n    tls: true`n    skip-cert-verify: true"
    $outbound=Call Vpn BuildOutbound (Call SubFormats ToLinks $clash)
    Check 'Clash VMess сохраняет явное разрешение своего сертификата' $outbound['tls']['insecure'] 'True'
    $runner=[Func[string,Tuple[int,string]]] {param($arguments) [Tuple]::Create(5,'access denied')}
    Throws 'ошибка netsh не считается успехом' {Call SecureDns RunChecked 'test' $runner} 'access denied'
    if ([IntPtr]::Size -eq 8) { Check 'структуры WFP совпадают с ABI Windows x64' (Call VpnFirewall Layout) '16/40/200/72' }
    $vpnDir=Field Vpn Dir; New-Item -ItemType Directory -Force $vpnDir | Out-Null
    Add-Type -Path (Join-Path $PSScriptRoot 'FakeVpnCore.cs') -OutputAssembly (Field Vpn Exe) -OutputType ConsoleApplication
    $process=[Diagnostics.Process]::Start((New-Object Diagnostics.ProcessStartInfo -Property @{FileName=(Field Vpn Exe);Arguments='run';UseShellExecute=$false;CreateNoWindow=$true}))
    $started=Call Vpn WaitForAdapter $process ('ZapretLauncher-Test-'+[Guid]::NewGuid().ToString('N'))
    try { $started.GetAwaiter().GetResult() | Out-Null } catch { }
    Check 'живое ядро без адаптера — ошибка подключения' $started.IsFaulted 'True'
    Check 'ядро без адаптера остановлено после таймаута' $process.HasExited 'True'
    $process.Dispose()
    $owned = [Diagnostics.Process]::Start((New-Object Diagnostics.ProcessStartInfo -Property @{FileName=(Field Vpn Exe);Arguments='run';UseShellExecute=$false;CreateNoWindow=$true}))
    try {
        Call Vpn StopProcesses ([Diagnostics.Process[]]@($owned)) 3000
        Check 'тестовый процесс действительно остановлен' $owned.HasExited 'True'
    } finally { if (!$owned.HasExited) { $owned.Kill() }; $owned.Dispose() }
    [IO.File]::WriteAllText((Join-Path $vpnDir 'version.txt'), '1.0.0')
    $probes = [Activator]::CreateInstance([Collections.Generic.List`1].MakeGenericType((TypeOf VpnServer)))
    $node = [Activator]::CreateInstance((TypeOf VpnServer))
    $node.Link = 'vless://11111111-1111-1111-1111-111111111111@127.0.0.1:443?security=tls'
    $probes.Add($node)
    $delays = (Call Vpn Delays $probes).GetAwaiter().GetResult()
    Check 'сбой тестового ядра не выдаёт задержку VPN' $delays[0] (Field ServerList Unconfirmed)
    Check 'после ошибки тестовое ядро остановлено' (Field Vpn testCores).Count 0
    [IO.File]::Copy((Field Vpn Exe), (Field Vpn XrayExe), $true)
    [IO.File]::WriteAllText((Join-Path $vpnDir 'xray-version.txt'), '1.0.0')
    $node.Link = 'vless://11111111-1111-1111-1111-111111111111@127.0.0.1:443?security=tls&type=xhttp&path=%2Fprobe'
    [void][IO.Directory]::CreateDirectory((Join-Path $vpnDir 'speed.json'))
    $failedSpeed = Call Vpn Speeds $probes 1 $null 1
    try { $failedSpeed.GetAwaiter().GetResult() | Out-Null } catch { }
    Check 'отказ записи speed.json прерывает запуск замера' $failedSpeed.IsFaulted 'True'
    Check 'подготовка замера успела запустить Xray' (Test-Path (Join-Path $vpnDir 'xray-test-0.json')) 'True'
    Check 'после сбоя подготовки замера не осталось процессов' (Field Vpn testCores).Count 0
    $stop = [Diagnostics.Process]::Start((New-Object Diagnostics.ProcessStartInfo -Property @{FileName=(Field Vpn Exe);Arguments='run';UseShellExecute=$false;CreateNoWindow=$true}))
    try {
        $ready = (Call Vpn WaitTestCore $stop 0 'offline').GetAwaiter().GetResult()
        Check 'живое ядро без ответа API не готово' $ready 'False'
    } finally { if (!$stop.HasExited) { $stop.Kill() }; $stop.Dispose() }
}

Section 'Очередь команд' {
    $q = Join-Path $work 'commands'
    [void][IO.Directory]::CreateDirectory($q)
    $a = 'command-0000000000000000001-' + ('a' * 32) + '.txt'
    $b = 'command-0000000000000000002-' + ('b' * 32) + '.txt'
    foreach ($item in @($b,'command.txt',$a,'command-other.txt',($b+'.tmp'))) {
        [IO.File]::WriteAllText((Join-Path $q $item), 'stop')
    }
    Check 'меню читает старый формат и две команды по очереди' ((Call Launcher PendingCommands $q | ForEach-Object { Split-Path $_ -Leaf }) -join ',') ("command.txt,$a,$b")
}

Section 'Единое исправление соединения' {
    $script:repairActions = New-Object 'Collections.Generic.List[string]'
    $script:repairVerdicts = New-Object 'Collections.Generic.Queue[ZapretLauncher.Verdict]'
    $script:repairCancelled = $false
    $script:repairAccepted = $true
    $script:repairCancelAfterCheck = $false
    $script:repairCancelAfterFix = $false
    $script:repairChecks = 0
    $diagnose = [Func[Threading.Tasks.Task[ZapretLauncher.Verdict]]] {
        $script:repairChecks++
        $v = $script:repairVerdicts.Dequeue()
        if ($script:repairCancelAfterCheck) { $script:repairCancelled = $true }
        $completion = New-Object 'Threading.Tasks.TaskCompletionSource[ZapretLauncher.Verdict]'
        $completion.SetResult($v); $completion.Task
    }
    $fix = [Func[string, Threading.Tasks.Task[bool]]] {
        param($action)
        $script:repairActions.Add($action)
        if ($script:repairCancelAfterFix) { $script:repairCancelled = $true }
        $completion = New-Object 'Threading.Tasks.TaskCompletionSource[bool]'
        $completion.SetResult($script:repairAccepted); $completion.Task
    }
    $cancel = [Func[bool]] { $script:repairCancelled }
    function RepairVerdicts([string[]]$actions) {
        $script:repairActions.Clear(); $script:repairVerdicts.Clear(); $script:repairChecks = 0
        $script:repairCancelled = $false; $script:repairAccepted = $true
        $script:repairCancelAfterCheck = $false; $script:repairCancelAfterFix = $false
        foreach ($a in $actions) {
            $v = New-Object ZapretLauncher.Verdict
            $v.Fix = $a; $v.Title = $(if ($a -eq 'ok') { $v.Fix = ''; 'Всё работает' } else { 'Проблема' })
            $script:repairVerdicts.Enqueue($v)
        }
    }
    $runRepair = { $task = Call ConnectionRepair Run $diagnose $fix $cancel; $task.GetAwaiter().GetResult() }
    RepairVerdicts 'install', 'start', 'dns', 'pick', 'ok'
    Check 'после каждого исправления — новая проверка' (& $runRepair).Title 'Всё работает'
    Check 'действия выполняются в порядке диагностики' ($script:repairActions -join ',') 'install,start,dns,pick'
    Check 'финальный успех подтверждён пятой проверкой' $script:repairChecks 5
    RepairVerdicts 'pick', 'pick'
    & $runRepair | Out-Null
    Check 'одна неисправность не зацикливает исправление' ($script:repairActions -join ',') 'pick'
    foreach ($stop in 'vpn', '', 'ok') {
        RepairVerdicts @($stop)
        & $runRepair | Out-Null
        Check "итог '$stop' не вызывает исправлений" $script:repairActions.Count 0
    }
    RepairVerdicts @('conflicts'); $script:repairAccepted = $false
    & $runRepair | Out-Null
    Check 'отказ пользователя прекращает сценарий' $script:repairChecks 1
    RepairVerdicts @('start'); $script:repairCancelled = $true
    Check 'отмена до проверки' (Call ConnectionRepair Run $diagnose $fix $cancel).IsCanceled 'True'
    Check 'при отмене проверка не начинается' $script:repairChecks 0
    RepairVerdicts @('start'); $script:repairCancelAfterCheck = $true
    Check 'отмена во время проверки' (Call ConnectionRepair Run $diagnose $fix $cancel).IsCanceled 'True'
    Check 'после отмены настройки не меняются' $script:repairActions.Count 0
    RepairVerdicts @('start'); $script:repairCancelAfterFix = $true
    Check 'отмена после действия' (Call ConnectionRepair Run $diagnose $fix $cancel).IsCanceled 'True'
    Check 'после отмены нет следующей проверки' $script:repairChecks 1
}

Section 'Почему не работает?' {
    $cyr = New-Object Text.RegularExpressions.Regex '[А-Яа-яЁё]'   # после раздела «Перевод» язык — английский
    function Cf([string]$kind, [string]$text) { $c = [Activator]::CreateInstance((TypeOf Conflict)); $c.Kind = $kind; $c.Text = $text; $c }
    function Why($internet = $true, $dns = $true, $secure = $false, $installed = $true, $conflicts = @(), $running = $true, $paused = $false, $failing = @(), $blocked = @()) {
        $cl = [Activator]::CreateInstance([System.Collections.Generic.List`1].MakeGenericType((TypeOf Conflict)))
        foreach ($c in $conflicts) { $cl.Add($c) }
        $v = Call Diagnosis Diagnose $internet $dns $secure $installed $cl $running $paused (List @($failing)) (List @($blocked))
        "{0}|{1}" -f $v.Title, $v.Fix
    }
    Check 'нет интернета — дальше не проверяем' (Why -internet $false -failing 'Discord') 'Нет интернета|'
    Check 'zapret не скачан' (Why -installed $false -failing 'Discord') 'zapret не установлен|install'
    Check 'мешает GoodbyeDPI — закрыть' (Why -conflicts @(Cf 'dpi' 'Запущен GoodbyeDPI') -failing 'YouTube') 'Мешает другая программа обхода|conflicts'
    Check 'чужой драйвер мешает, даже когда сайты открываются' (Why -conflicts @(Cf 'driver' 'Драйвер WinDivert из другой папки')) 'Мешает другая программа обхода|conflicts'
    Check 'всё открывается' (Why) 'Всё работает|'
    Check 'всё открывается, хотя обход выключен' (Why -running $false) 'Всё работает|'
    Check 'обход выключен' (Why -running $false -failing 'Discord') 'Обход выключен|start'
    Check 'пауза на время VPN — не «выключен»' (Why -running $false -paused $true -failing 'Discord') 'Стратегия не подходит|pick'
    Check 'чужой VPN — решает пользователь' (Why -conflicts @(Cf 'vpn' 'Интернет идёт через VPN «WireGuard»') -failing 'Discord') 'Включён другой VPN|'
    Check 'DNS подменён — защищённый DNS' (Why -dns $false -failing 'YouTube') 'Провайдер подменяет адреса сайтов|dns'
    Check 'DNS подменён, но защищённый уже включён — дальше' (Why -dns $false -secure $true -failing 'YouTube') 'Стратегия не подходит|pick'
    Check 'режут по адресу — VPN' (Why -failing 'Telegram' -blocked 'Telegram') 'Сайт заблокирован по адресу|vpn'
    Check 'по адресу только часть — подбор' (Why -failing 'Telegram', 'Discord' -blocked 'Telegram') 'Стратегия не подходит|pick'
    $ip = { param([string[]]$a) Call Diagnosis BadDnsAnswer ([Net.IPAddress[]]@($a | ForEach-Object { [Net.IPAddress]::Parse($_) })) }
    Check 'DNS: обычный адрес — верно' (& $ip '162.159.135.232') 'False'
    Check 'DNS: заглушки и домашние адреса — подмена' ("{0}{1}{2}{3}{4}" -f (& $ip '0.0.0.0'), (& $ip '127.0.0.1'), (& $ip '10.10.34.36'), (& $ip '192.168.1.1'), (& $ip '172.20.0.5')) 'TrueTrueTrueTrueTrue'
    Check 'DNS: пустой ответ — подмена' (Call Diagnosis BadDnsAnswer ([Net.IPAddress[]]@())) 'True'
    foreach ($s in 'Нет интернета', 'Мешает другая программа обхода', 'Нажмите «Исправить» — лаунчер уберёт помеху и перезапустит обход.', 'Всё работает', 'Включён другой VPN', 'Провайдер подменяет адреса сайтов', 'Сайт заблокирован по адресу', 'Стратегия не подходит',
                   'Лаунчер подберёт стратегию, которая работает у вашего провайдера.', 'Проверяю по шагам — это займёт несколько секунд', 'Мешающие программы и драйвер WinDivert') {
        if ($cyr.IsMatch((Call I18n T $s))) { Fail "перевод '$s'" } else { Ok $s }
    }
}

''
if ($script:fails) { "FAILED: $($script:fails), passed: $($script:passed)"; exit 1 }
"OK: $($script:passed) checks passed"
