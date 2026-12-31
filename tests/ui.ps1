param([string]$Exe = (Join-Path $PSScriptRoot '..\dist\ZapretLauncher.exe'),
      [switch]$RequireDesktop,
      [Parameter(DontShow)][string]$TestRoot)
# Живая проверка окна: копия лаунчера в демо-режиме (ZAPRETLAUNCHER_DEMO=1) открывает настоящее окно, а скрипт
# нажимает кнопки, переходит по страницам, спрашивает у Windows, за какие места окно перетаскивается, и меняет масштаб.
# Демо-режим не запускает обход, VPN, обновления и таймеры; всё, что лаунчер пишет, остаётся во временной папке.
# Запуск: powershell -STA -File tests\ui.ps1 (сначала build.ps1). С -RequireDesktop пропуск считается ошибкой.
$ErrorActionPreference = 'Stop'
if (!$TestRoot) {
    $options = @('-Exe', $Exe)
    if ($RequireDesktop) { $options += '-RequireDesktop' }
    & "$PSScriptRoot\isolated.ps1" -TestScript $PSCommandPath -TestArgs $options
    exit $LASTEXITCODE
}
$env:TEMP = $env:TMP = $TestRoot
$env:ZAPRETLAUNCHER_DEMO = '1'   # до первого обращения к классу Launcher
Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase, System.Windows.Forms
if ([Threading.Thread]::CurrentThread.ApartmentState -ne 'STA') { 'FAILED: запускайте с ключом -STA (окнам WPF нужен STA-поток)'; exit 1 }

# своя папка: exe, пустой config и несколько файлов стратегий — установленный zapret не нужен и не трогается
$work = (New-Item -ItemType Directory -Path (Join-Path $TestRoot 'app')).FullName
Copy-Item -LiteralPath $Exe -Destination (Join-Path $work 'ZapretLauncher.exe')
New-Item -ItemType Directory (Join-Path $work 'zapret') -Force | Out-Null
foreach ($s in 'general.bat', 'general (ALT).bat', 'general (ALT2).bat', 'general (ALT7).bat') { Set-Content (Join-Path $work "zapret\$s") '@echo off' }

$asm = [Reflection.Assembly]::LoadFile((Join-Path $work 'ZapretLauncher.exe'))
function T([string]$n) { $asm.GetType("ZapretLauncher.$n", $true) }
$SF = [Reflection.BindingFlags]'Static, Public, NonPublic'
$IF = [Reflection.BindingFlags]'Instance, Public, NonPublic'
$script:fails = 0; $script:passed = 0
function Check([string]$name, $got, $want) { if ("$got" -ceq "$want") { $script:passed++ } else { $script:fails++; "  FAIL $name"; "       got:  $got"; "       want: $want" } }

$app = New-Object Windows.Application
$app.ShutdownMode = 'OnExplicitShutdown'
$app.Resources.MergedDictionaries.Add([Windows.Markup.XamlReader]::Load($asm.GetManifestResourceStream('styles.xaml')))
$cfg = (T 'Config').GetMethod('Load', $SF).Invoke($null, $null)
$cfg.Language = 'ru'; $cfg.Theme = 'light'; $cfg.Transparent = $false; $cfg.Telegram = $true; $cfg.OnboardingDone = $true; $cfg.Scale = 100
$cfg.Strategy = 'general (ALT2).bat'; $cfg.WindowWidth = 1240; $cfg.WindowHeight = 760; $cfg.WindowMaximized = $false; $cfg.Watchdog = $true
$cfg.PickScores['general (ALT2).bat'] = '3/3/628'; $cfg.PickScores['general (ALT7).bat'] = '3/3/702'
$VS = T 'VpnServer'
foreach ($n in 'Amsterdam #1', 'Amsterdam #2') { $s = [Activator]::CreateInstance($VS); $s.Name = $n; $s.Link = "vless://x@$($n[-1]).example.com:443"; $cfg.VpnServers.Add($s) }
$cfg.VpnSelected = 1; $cfg.VpnHelpDone = $true; $cfg.LastSeenVersion = (T 'AppVersion').GetField('Value').GetValue($null)
(T 'I18n').GetMethod('Init', $SF).Invoke($null, @('ru'))
(T 'Theme').GetMethod('Apply', $SF).Invoke($null, @('light', $false, 'violet', $false))

$lt = T 'Launcher'
$l = [Activator]::CreateInstance($lt, $IF, $null, @($false, $cfg), $null)
$w = $lt.GetField('window', $IF).GetValue($l)
function Call([string]$m) { $lt.GetMethod($m, $IF).Invoke($l, [object[]]$args) }
function Pump([int]$ms) {
    $f = [Windows.Threading.DispatcherFrame]::new()
    # При программном рендеринге очередь Render может непрерывно опережать Background.
    $t = [Windows.Threading.DispatcherTimer]::new([Windows.Threading.DispatcherPriority]::Normal)
    $t.Interval = [TimeSpan]::FromMilliseconds($ms)
    $t.Add_Tick({ $t.Stop(); $f.Continue = $false }.GetNewClosure())
    $t.Start()
    try { [Windows.Threading.Dispatcher]::PushFrame($f) } finally { $t.Stop() }
}
function Page { foreach ($p in 'Home', 'Strategies', 'Vpn', 'Domains', 'Settings', 'Log') { if ($w.FindName("Page$p").Visibility -eq 'Visible') { return $p } } }
function Nav([string]$name) { $w.FindName("Nav$name").IsChecked = $true; Pump 300 }
function Click([string]$el) { $b = $w.FindName($el); $b.RaiseEvent((New-Object Windows.RoutedEventArgs ([Windows.Controls.Primitives.ButtonBase]::ClickEvent, $b))); Pump 300 }
function Up([string]$el) { $e = $w.FindName($el); $a = New-Object Windows.Input.MouseButtonEventArgs ([Windows.Input.Mouse]::PrimaryDevice, 0, [Windows.Input.MouseButton]::Left); $a.RoutedEvent = [Windows.UIElement]::MouseLeftButtonUpEvent; $e.RaiseEvent($a); Pump 300 }
function State([string]$card, [bool]$on) {
    Write-Host "Home state: $card, active=$on"
    $lt.GetField('cardState', $IF).SetValue($l, $null); $lt.GetField('visualActive', $IF).SetValue($l, $null)
    Call 'UpdateCardState' $card | Out-Null; Call 'SetActive' $on | Out-Null; Call 'UpdateGreeting' | Out-Null; Pump 200
    $w.FindName('PowerStatus').Text = $(if ($card -eq 'on') { 'Включён' } elseif ($card -eq 'pause') { 'Пауза' } else { 'Выключен' })
    $w.FindName('PowerTimer').Text = $(if ($card -eq 'on') { 'Работает 01:24:07 · ALT2' } else { '' })
    $w.FindName('GreetTitle').Text -replace "`n", ' | '
}
function Capture([string]$name, $target = $w) {
    if (-not $env:ZL_SCREENSHOTS) { return }
    New-Item -ItemType Directory -Force $env:ZL_SCREENSHOTS | Out-Null
    $target.UpdateLayout()
    $image = New-Object Windows.Media.Imaging.RenderTargetBitmap ([int]$target.ActualWidth), ([int]$target.ActualHeight), 96, 96, ([Windows.Media.PixelFormats]::Pbgra32)
    $image.Render($target)
    $encoder = New-Object Windows.Media.Imaging.PngBitmapEncoder
    $encoder.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($image))
    $stream = [IO.File]::Create((Join-Path $env:ZL_SCREENSHOTS "$name.png"))
    try { $encoder.Save($stream) } finally { $stream.Dispose() }
}

# Необязательная запись окна в демо-режиме. Только заданные состояния без переключения VPN.
function CaptureMotion([string]$part, [int]$count) {
    if (!$env:ZL_SCREENSHOTS -or $env:ZL_HOME_MOTION -ne '1') { return }
    # Сохраняем PNG после записи серии, чтобы сжатие не тормозило анимацию.
    $frames = [Collections.Generic.List[Windows.Media.Imaging.BitmapFrame]]::new()
    $clock = [Diagnostics.Stopwatch]::StartNew()
    for ($i = 0; $i -lt $count; $i++) {
        Pump ([Math]::Max(1, [int](1000 * $i / 15 - $clock.ElapsedMilliseconds)))
        $image = [Windows.Media.Imaging.RenderTargetBitmap]::new([int]$w.ActualWidth, [int]$w.ActualHeight, 96, 96, [Windows.Media.PixelFormats]::Pbgra32)
        $image.Render($w)
        $image.Freeze()
        $frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($image))
    }
    Write-Output "Motion $part, $count frames in $($clock.ElapsedMilliseconds) ms"
    for ($i = 0; $i -lt $count; $i++) {
        $encoder = [Windows.Media.Imaging.PngBitmapEncoder]::new()
        $encoder.Frames.Add($frames[$i])
        $stream = [IO.File]::Create((Join-Path $env:ZL_SCREENSHOTS ('motion-{0}-{1:D3}.png' -f $part, $i)))
        try { $encoder.Save($stream) } finally { $stream.Dispose() }
    }
}

Pump 2000
$hwnd = (New-Object Windows.Interop.WindowInteropHelper $w).Handle
if (-not $w.IsVisible -or $w.ActualWidth -le 0 -or $hwnd -eq [IntPtr]::Zero) {
    if ($RequireDesktop) { throw 'Окно не открылось. Для этой проверки нужен рабочий стол.' }
    'SKIP: окно не открылось — нет рабочего стола'
    exit 0
}
$w.Left = 40; $w.Top = 20
# демо-данные: обход работает, три сайта открываются, VPN подключён
$lt.GetField('exiting', $IF).SetValue($l, $true)   # таймеры и обновления интерфейса не перезаписывают демо-данные
$res = [Activator]::CreateInstance([Collections.Generic.List``1].MakeGenericType((T 'SiteResult')))
foreach ($n in @(@('Discord', 742), @('YouTube', 688), @('Telegram', 455))) { $r = [Activator]::CreateInstance((T 'SiteResult')); $r.Name = $n[0]; $r.Ok = $true; $r.Ms = $n[1]; $r.TcpMs = 20; $r.CheckedAt = [DateTime]::Now.Date.AddHours(21).AddMinutes(39).ToUniversalTime(); $res.Add($r) }
$lt.GetField('siteResults', $IF).SetValue($l, $res)
$lt.GetField('vpnRunning', $IF).SetValue($l, $true)
$lt.GetField('vpnActive', $IF).SetValue($l, (Call 'VpnKey'))
$lt.GetField('vpnVerifiedMs', $IF).SetValue($l, 125)
$vpnPing = $lt.GetField('vpnPing', $IF).GetValue($l)
$vpnPing[$cfg.VpnServers[0].Link] = 36
$vpnPing[$cfg.VpnServers[1].Link] = 24
Call 'SetConnectionEvent' 'VPN переподключился' 'Amsterdam #2'
Call 'UpdateStrategyList'; Call 'BuildSitePanel'
Pump 500

try {
    "== Перетаскивание за верхнюю панель"
    Add-Type -Namespace ZlUi -Name User32 -MemberDefinition '[DllImport("user32.dll")] public static extern IntPtr SendMessage(IntPtr h, int m, IntPtr w, IntPtr l);'
    # WM_NCHITTEST: Windows спрашивает окно, что под точкой; 2 — заголовок (окно тянется), 1 — содержимое (клик доходит до кнопки)
    function Hit($el, [double]$dx, [double]$dy) {
        $p = $el.PointToScreen((New-Object Windows.Point $dx, $dy))
        [int][ZlUi.User32]::SendMessage($hwnd, 0x84, [IntPtr]::Zero, [IntPtr](([int]$p.Y -shl 16) -bor ([int]$p.X -band 0xFFFF)))
    }
    function Mid([string]$name) { $e = $w.FindName($name); Hit $e ($e.ActualWidth / 2) ($e.ActualHeight / 2) }
    $search = $w.FindName('TopSearch').Parent.Parent
    Check 'пустое место слева от поиска тянет окно' (Hit $search -20 ($search.ActualHeight / 2)) 2
    Check 'поиск — поле, не заголовок' (Mid 'TopSearch') 1
    Check '«Был сбой» нажимается' (Mid 'BtnIncident') 1
    Check '«Отчёт» нажимается' (Mid 'BtnReport') 1
    Check '«Исправить соединение» нажимается' (Mid 'BtnMain') 1
    Check '«Свернуть» нажимается' (Mid 'BtnMinimize') 1
    Check '«Закрыть» нажимается' (Mid 'BtnClose') 1
    Check 'главная под панелью — содержимое' (Mid 'PowerButton') 1

    "== Навигация"
    State 'on' $true | Out-Null; Capture 'home-light'
    Check 'старт — главная' (Page) 'Home'
    Check 'главная: одна кнопка исправления' $w.FindName('BtnMain').Content 'Исправить соединение'
    Check 'расширенные инструменты изначально свёрнуты' $w.FindName('HomeAdvanced').IsExpanded 'False'
    Click 'BtnHomeSites'
    Check 'свои сайты открывают настройки' (Page) 'Settings'
    Check 'поле своих сайтов доступно' $w.FindName('MySitesBox').IsVisible 'True'
    Nav 'Home'
    $cfg.HiddenHomeSections = 31
    Call 'ApplyHomeLayout'
    foreach ($id in 'HomeSitesBlock','HomeEventBlock','HomeStrategiesBlock','HomeHistoryBlock','HomeAdvanced') {
        Check "скрытие блока $id" $w.FindName($id).Visibility 'Collapsed'
    }
    $cfg.HiddenHomeSections = 0
    Call 'ApplyHomeLayout'
    Check 'возврат карточек' $w.FindName('HomeSitesBlock').Visibility 'Visible'
    Check 'старт без профиля' $w.FindName('BtnPresets').Content 'Профили'
    $home42 = (T 'ConnectionPreset').GetMethod('Capture',$SF).Invoke($null,@($cfg,'Музыка'))
    $cfg.ConnectionPresets.Add($home42)
    $cfg.SelectedPreset = $home42.Name
    Call 'RefreshPresetTitle'
    Check 'имя сохранённого подключения видно на главной' $w.FindName('BtnPresets').Content 'Профиль · Музыка'
    $cfg.VpnDomains.Add('changed.example.org')
    Call 'RefreshPresetTitle'
    Check 'после редактирования профиль помечен' ($w.FindName('BtnPresets').Content -like '*Изменён*') 'True'
    $cfg.VpnDomains.Remove('changed.example.org') | Out-Null
    $cfg.ConnectionPresets.Remove($home42) | Out-Null
    $cfg.SelectedPreset = $null
    Call 'RefreshPresetTitle'
    Check 'сброс заголовка профиля' $w.FindName('BtnPresets').Content 'Профили'
    $probePath42 = (Resolve-Path $Exe).Path
    $cfg.VpnKillSwitch = $true
    $cfg.VpnProtectedApps.Add($probePath42)
    $preview42 = (T 'ConnectionPreset').GetMethod('Capture',$SF).Invoke($null,@($cfg,'Проба'))
    $preview42.Protect = $false
    $preview42.Routes.Mode = 'split'
    $preview42.Routes.Apps.Clear()
    $summary42 = Call 'DescribePreset' $preview42
    Check 'предпросмотр видит снятие защиты программы' ($summary42 -like '*Через VPN с защитой*→*Напрямую*') 'True'
    $cfg.VpnProtectedApps.Remove($probePath42) | Out-Null
    $cfg.VpnKillSwitch = $false
    $editorCheck = @{ Open = $false; Games = $false; Ready = $false }
    $closeEditor = [Windows.Threading.DispatcherTimer]::new()
    $closeEditor.Interval = [TimeSpan]::FromMilliseconds(150)
    $closeEditor.Add_Tick({
        $closeEditor.Stop()
        foreach ($popup in @($w.OwnedWindows)) {
            try {
                $body = $popup.Content.Child
                if ($body.Name -ne 'PresetEditor') { continue }
                $editorCheck.Open = $true
                $picker42 = $body.Children | Where-Object Name -eq 'PresetPicker' | Select-Object -First 1
                $editorCheck.Games = $picker42.Items.Contains('Игры')
                $editorCheck.Ready = $picker42.IsEnabled
            }
            finally { $popup.Close() }
        }
    })
    $closeEditor.Start()
    try { Click 'BtnPresets' } finally { $closeEditor.Stop() }
    Check 'открывается редактор профилей' $editorCheck.Open 'True'
    Check 'есть слот Игры' $editorCheck.Games 'True'
    Check 'выбор профиля доступен' $editorCheck.Ready 'True'
    $palette = @{}
    $paletteTimer = New-Object Windows.Threading.DispatcherTimer
    $paletteTimer.Interval = [TimeSpan]::FromMilliseconds(100)
    $paletteTimer.Add_Tick({
        $paletteTimer.Stop()
        $dialog = @($w.OwnedWindows) | Where-Object Title -eq 'Команды' | Select-Object -First 1
        if (!$dialog) { return }
        try {
            $panel = $dialog.Content.Child
            $searchBox = $panel.Children[0].Child
            $list = $panel.Children[1]
            $searchBox.Text = 'команды нет'
            $palette.empty = $list.Items.Count -eq 0
            $searchBox.Text = 'жур отк'
            $palette.matches = $list.Items.Count
            $event = [Windows.Input.KeyEventArgs]::new([Windows.Input.Keyboard]::PrimaryDevice, [Windows.PresentationSource]::FromVisual($dialog), 0, [Windows.Input.Key]::Enter)
            $event.RoutedEvent = [Windows.Input.Keyboard]::PreviewKeyDownEvent
            $searchBox.RaiseEvent($event)
        } finally { if ($dialog.IsVisible) { $dialog.Close() } }
    }.GetNewClosure())
    $paletteTimer.Start()
    try { Click 'BtnCommands' } finally { $paletteTimer.Stop() }
    Check 'поиск показывает отсутствие команд' $palette.empty $true
    Check 'поиск находит команду по двум словам в любом порядке' $palette.matches 1
    Check 'Enter выполняет выбранную команду' (Page) 'Log'
    Nav 'Home'
    Check 'сводка стратегии, VPN и истории видна без раскрытия' $w.FindName('HomeRow3').IsVisible 'True'
    Check 'робот виден без раскрытия инструментов' $w.FindName('Mascot').IsVisible 'True'
    Check 'сторож в расширенных инструментах' $w.FindName('IllWatch').IsVisible 'False'
    Check 'переключатель обхода соответствует карточке' $w.FindName('HomeBypassToggle').IsChecked 'True'
    Check 'переключатель VPN соответствует карточке' $w.FindName('ChipVpn').IsChecked 'True'
    Check 'статус VPN подтверждает подключение' $w.FindName('HomeVpnName').Text 'Подключён'
    Check 'главная показывает замер проверочного запроса' $w.FindName('HomeVpnLatency').Text '125 мс'
    Check 'страница VPN совпадает с главной' $w.FindName('VpnStatus').Text $w.FindName('HomeVpnName').Text
    Check 'без правил список приложений скрыт' $w.FindName('HomeAppRoutes').Visibility 'Collapsed'
    $cfg.VpnApps.Add('Example.exe')
    Call 'UpdateGreeting'
    $w.FindName('HomeAppRoutes').IsExpanded = $true
    Check 'правило программы доступно на главной' $w.FindName('HomeAppList').Children.Count 1
    Check 'правило подписано как маршрут программы' ([Windows.Automation.AutomationProperties]::GetName($w.FindName('HomeAppList').Children[0]) -like '*Example.exe*VPN*') 'True'
    $lt.GetField('vpnTrialPath',$IF).SetValue($l, 'Trial.exe')
    $lt.GetField('vpnTrialUntil',$IF).SetValue($l, [DateTime]::UtcNow.AddMinutes(5))
    Call 'UpdateGreeting'
    Check 'показан временный маршрут' ([Windows.Automation.AutomationProperties]::GetName($w.FindName('HomeAppList').Children[1]) -like 'Trial.exe*Временный маршрут*') 'True'
    $lt.GetField('vpnTrialPath',$IF).SetValue($l, $null)
    $w.FindName('HomeAppRoutes').IsExpanded = $false
    $cfg.VpnApps.Clear()
    Call 'UpdateGreeting'
    Check 'последнее событие показано на главной' ($w.FindName('HomeEventText').Text -like 'VPN переподключился · Amsterdam #2 · *') 'True'
    $siteCard = $w.FindName('SitePanel').Children[0].Children[1].Child
    Check 'доступность показана до задержек' $siteCard.Children[1].Text 'Доступен'
    Check 'время относится к проверке сайта' $siteCard.Children[2].Text 'Проверка в 21:39'
    $details = $siteCard.Children[3]
    Check 'задержки свернуты' $details.IsExpanded 'False'
    $details.IsExpanded = $true
    Check 'HTTPS и TCP доступны в деталях' $details.Content.Children[0].Text 'HTTPS 742 мс  ·  TCP 20 мс'
    $details.IsExpanded = $false
    $httpField = (T 'SiteResult').GetField('StatusCode',$IF)
    $httpField.SetValue($res[0],503)
    Call 'BuildSitePanel'
    Check 'HTTP 503 виден на карточке вместо успешного статуса' $w.FindName('SitePanel').Children[0].Children[1].Child.Children[1].Text 'HTTP 503'
    $httpField.SetValue($res[0],204)
    Call 'BuildSitePanel'
    Click 'BtnHomeEvent'; Check 'последнее событие ведёт в журнал' (Page) 'Log'
    Nav 'Home'
    Check 'ручной подбор скрыт до раскрытия' $w.FindName('BtnAdvancedPick').IsVisible 'False'
    $w.FindName('HomeAdvanced').IsExpanded = $true; Pump 300
    Capture 'advanced-light'
    Check 'сторож доступен после раскрытия' $w.FindName('IllWatch').IsVisible 'True'
    Check 'после раскрытия ручной подбор доступен' $w.FindName('BtnAdvancedPick').IsVisible 'True'
    Check 'диагностика осталась доступна' $w.FindName('BtnWhy').IsVisible 'True'
    "== Отмена настоящего окна исправления"
    $repairState=@{pressed=$false;finished=$false;released=$false;title='';deadline=[DateTime]::UtcNow.AddSeconds(20)}
    $repairTimer=New-Object Windows.Threading.DispatcherTimer
    $repairTimer.Interval=[TimeSpan]::FromMilliseconds(5)
    $repairTimer.Add_Tick({
        $dialog=@($w.OwnedWindows) | Where-Object Title -eq 'Исправить соединение' | Select-Object -First 1
        if ($dialog) {
            $content=$dialog.Content.Child; $stop=$content.Children[4].Children[0]
            if (-not $repairState.pressed -and $stop.Content -eq 'Остановить' -and $lt.GetField('busy',$IF).GetValue($l)) {
                $repairState.pressed=$true
                $stop.RaiseEvent((New-Object Windows.RoutedEventArgs ([Windows.Controls.Primitives.ButtonBase]::ClickEvent,$stop)))
            }
            elseif ($stop.Content -eq 'Закрыть') {
                $repairState.finished=$true; $repairState.released=-not $lt.GetField('busy',$IF).GetValue($l)
                $repairState.title=$content.Children[3].Child.Children[0].Text
                $repairTimer.Stop(); $dialog.Close()
            }
        }
        if ([DateTime]::UtcNow -gt $repairState.deadline) { throw 'Исправление не завершило отмену за 20 секунд' }
    }.GetNewClosure())
    $repairTimer.Start()
    try { $task=Call 'RepairConnectionUi'; $task.GetAwaiter().GetResult() | Out-Null } finally { $repairTimer.Stop() }
    Check 'кнопка остановки была нажата во время работы' $repairState.pressed 'True'
    Check 'отмена завершилась и окно можно закрыть' $repairState.finished 'True'
    Check 'отмена сняла busy' $repairState.released 'True'
    Check 'показан итог отмены' $repairState.title 'Исправление остановлено'
    Click 'HomeAllStrategies'; Check '«все ›» открывает список стратегий' (Page) 'Strategies'
    Click 'NavHome'; Check 'повторный клик «Обход» возвращает на главную' (Page) 'Home'
    Up 'IllStrat'; Check 'карточка «Стратегия» открывает список' (Page) 'Strategies'
    Nav 'Vpn'; Check 'боковое меню → VPN' (Page) 'Vpn'
    $lt.GetField('exiting', $IF).SetValue($l, $false)
    # Имитируем неудачный запуск и повторный сбой при возврате. Реальные службы не вызываются.
    $draft = (T 'VpnRouteDraft').GetMethod('Copy',$SF).Invoke($null,@($cfg))
    $previousMode = $cfg.VpnMode
    $draft.Mode = 'all'
    $restore = $lt.GetMethod('RestoreSavedConnection',$IF)
    foreach ($failCount in 1,2) {
        $starts = @{ N = 0 }
        $start = [Func[Threading.Tasks.Task]]{
            $starts.N++
            if ($starts.N -le $failCount) { throw 'injected startup failure' }
            return [Threading.Tasks.Task]::CompletedTask
        }
        $verify = [Func[Threading.Tasks.Task]]{ return [Threading.Tasks.Task]::CompletedTask }
        $task = $restore.Invoke($l,[object[]]@($null,$cfg.VpnServers[0],$draft,$start,$null,$verify))
        Check 'сбой возвращён в интерфейс' $task.IsFaulted 'True'
        Check 'запуск и ровно одна попытка возврата' $starts.N 2
        Check 'вернулся исходный сервер' $cfg.VpnSelected 1
        Check 'вернулся исходный режим' $cfg.VpnMode $previousMode
        Check 'снимок ожидает повтора только при двойном сбое' ($null -ne $cfg.TrialBackup) ($failCount -eq 2)
        $onDisk = Get-Content -Raw -Encoding UTF8 (Join-Path $work 'launcher.json') | ConvertFrom-Json
        Check 'снимок записан на диск до повтора' ($null -ne $onDisk.TrialBackup) ($failCount -eq 2)
    }
    $cfg.TrialBackup = $null
    $cfg.Save()
    $connType = T 'Vpn+Connection'
    $conns = [Activator]::CreateInstance([Collections.Generic.List`1].MakeGenericType($connType))
    $voice = [Activator]::CreateInstance($connType)
    $voice.Process = 'Discord.exe'; $voice.Protocol = 'TCP'; $voice.Route = 'direct'
    $conns.Add($voice)
    Check 'одного TCP недостаточно для проверки звонка' ((Call 'DescribeApplication' 'Discord.exe' $conns) -like '*нет UDP*') 'True'
    $voice.Protocol = 'UDP'
    Check 'виден маршрут UDP без обещаний о качестве звонка' ((Call 'DescribeApplication' 'Discord.exe' $conns) -like '*Маршрут UDP виден*') 'True'
    $subType = T 'VpnSubscription'
    $first = [Activator]::CreateInstance($subType); $first.Id = 'a'; $first.Url = 'https://first.example.net/demo'
    $second = [Activator]::CreateInstance($subType); $second.Id = 'b'; $second.Url = 'https://second.example.net/demo'
    $cfg.VpnSubscriptions.Add($first); $cfg.VpnSubscriptions.Add($second)
    $cfg.VpnServers[0].SubscriptionId = 'a'; $cfg.VpnServers[1].SubscriptionId = 'b'
    Call 'RefreshVpnUi'
    $sources = $w.FindName('VpnSubscriptionList')
    $servers = $w.FindName('VpnServerList')
    function Find-ServerButton([Windows.DependencyObject]$root, [string]$tag) {
        if ($null -eq $root) { return }
        if ($root -is [Windows.Controls.Button] -and $root.Tag -eq $tag) { return $root }
        for ($c=0; $c -lt [Windows.Media.VisualTreeHelper]::GetChildrenCount($root); $c++) {
            $found = Find-ServerButton ([Windows.Media.VisualTreeHelper]::GetChild($root,$c)) $tag
            if ($found) { return $found }
        }
    }
    function ServerStar {
        $servers.BringIntoView()
        $servers.ScrollIntoView($servers.Items[0])
        $w.UpdateLayout()
        Pump 80
        return Find-ServerButton ($servers.ItemContainerGenerator.ContainerFromIndex(0)) 'star'
    }
    $clickEvent = [Windows.Controls.Primitives.ButtonBase]::ClickEvent
    $source = $sources.Children[1]
    $source.RaiseEvent([Windows.RoutedEventArgs]::new($clickEvent, $source))
    Check 'подписка фильтрует серверы' $servers.Items.Count 1
    Check 'счётчик проверки учитывает подписку' $w.FindName('BtnVpnPing').Content 'Проверить (1)'
    Check 'тест скорости ограничен видимой выборкой' $w.FindName('BtnVpnSpeed').Content 'Скорость (1)'
    Check 'полная проверка подписки доступна отдельно' $w.FindName('BtnVpnAll').IsEnabled 'True'
    Check 'текущий сервер виден вне выбранной подписки' $w.FindName('VpnConnectedServer').Text 'Amsterdam #2'
    ServerStar | Out-Null
    $rename = Find-ServerButton ($servers.ItemContainerGenerator.ContainerFromIndex(0)) 'alias'
    $editor = New-Object Windows.Threading.DispatcherTimer
    $editor.Interval = [TimeSpan]::FromMilliseconds(100)
    $editor.Add_Tick({
        $dialog = @($w.OwnedWindows) | Where-Object Title -eq 'Имя и история сервера' | Select-Object -First 1
        if (!$dialog) { return }
        $editor.Stop()
        try {
            $inputBox = [Windows.LogicalTreeHelper]::FindLogicalNode($dialog,'ServerAlias')
            $inputBox.Text = 'Север'
            $saveAlias = [Windows.LogicalTreeHelper]::FindLogicalNode($dialog,'SaveServerAlias')
            $saveAlias.RaiseEvent([Windows.RoutedEventArgs]::new($clickEvent,$saveAlias))
        } finally { if ($dialog.IsVisible) { $dialog.Close() } }
    })
    $editor.Start()
    try { $rename.RaiseEvent([Windows.RoutedEventArgs]::new($clickEvent,$rename)) } finally { $editor.Stop() }
    Check 'карандаш меняет только имя' $cfg.VpnServers[0].Alias 'Север'
    Check 'переименование не переключает сервер' $cfg.VpnSelected 1
    $journal = $lt.GetField('serverJournal',$IF).GetValue($l)
    $key = (T 'VpnAppProfile').GetMethod('ServerId',$SF).Invoke($null,@($cfg.VpnServers[0].Link))
    $day = $lt.GetMethod('LocalDay',$SF).Invoke($null,@([DateTime]::Today))
    foreach ($i in 0..29) {
        $journal.GetType().GetMethod('Record',$IF).Invoke($journal,@($key,($day-$i),(40+$i),[double]24))
        if ($i % 5 -eq 1) { $journal.GetType().GetMethod('Record',$IF).Invoke($journal,@($key,($day-$i),-1,[double]0)) }
    }
    $chartState = @{ Days = 0; Week = '' }
    $chartTimer = New-Object Windows.Threading.DispatcherTimer
    $chartTimer.Interval = [TimeSpan]::FromMilliseconds(240)
    $chartTimer.Add_Tick({
        $dialog = @($w.OwnedWindows) | Where-Object Title -eq 'История за 30 дней' | Select-Object -First 1
        if (!$dialog) { return }
        $chartTimer.Stop()
        try {
            $chartState.Days = $dialog.Content.Child.Children[4].Children.Count
            $chartState.Week = $dialog.Content.Child.Children[2].Text
            Capture 'server-history' $dialog
        } finally { $dialog.Close() }
    })
    $chartTimer.Start()
    try { Call 'ShowServerHistory' $cfg.VpnServers[0] $w; Pump 600 } finally { $chartTimer.Stop() }
    Check 'график включает 30 дней' $chartState.Days 30
    Check 'неделя учитывает два запроса без ответа' ($chartState.Week -like '*7/9*43 мс*') 'True'
    $w.FindName('VpnSearch').Text = 'Север'; Pump 300
    Check 'поиск работает по своему имени' $servers.Items[0].Title 'Север'
    $w.FindName('VpnSearch').Text = 'Amsterdam #1'; Pump 300
    Check 'исходное имя доступно для поиска' $servers.Items.Count 1
    $cfg.VpnServers[0].Alias = $null
    $w.FindName('VpnSearch').Clear(); Pump 300
    $previousSelection = $cfg.VpnSelected
    $previousVpnRequest = $cfg.VpnOn
    $cfg.VpnOn = $false
    Click 'BtnVpnBest'
    Check 'выбор быстрого сервера ограничен открытой подпиской' $cfg.VpnSelected 0
    Check 'результат выбора виден рядом с кнопками' ($w.FindName('VpnCheckStatus').Text -like '*Amsterdam #1*') 'True'
    Click 'BtnVpnBest'
    Check 'повторный выбор того же сервера сообщает результат' ($w.FindName('VpnCheckStatus').Text -like '*Amsterdam #1*') 'True'
    $cfg.VpnSelected = $previousSelection
    $cfg.VpnOn = $previousVpnRequest
    Call 'RefreshVpnUi'
    $speed = $lt.GetField('vpnSpeed', $IF).GetValue($l)
    $ping = $lt.GetField('vpnPing', $IF).GetValue($l)
    $link = $cfg.VpnServers[0].Link
    $savedPing = $ping[$link]
    $outsideLink = $cfg.VpnServers[1].Link
    $outsidePing = $ping[$outsideLink]
    $ping.Remove($link) | Out-Null
    $ping.Remove($outsideLink) | Out-Null
    $speed[$link] = 24.0
    Call 'RefreshVpnUi'
    $preview = $lt.GetField('vpnPreviewCandidates', $IF).GetValue($l)
    $lt.GetField('vpnAnsweredOnly', $IF).SetValue($l, $true)
    Call 'RefreshVpnUi'
    Check 'фильтр ответивших не отключает проверку страны' ($lt.GetField('vpnPreviewCandidates', $IF).GetValue($l).Link -join ',') $link
    $lt.GetField('vpnAnsweredOnly', $IF).SetValue($l, $false)
    $ping[$link] = (T 'ServerList').GetField('Unconfirmed', $SF).GetRawConstantValue()
    Call 'RefreshVpnUi'
    Check 'скорость показана при неподтверждённой проверке' ($servers.Items[0].Speed -like '*24 Мбит/с*') 'True'
    Check 'статус проверки не склеен со скоростью' ($servers.Items[0].Latency -notlike '*Мбит*') 'True'
    $ping.Remove($link) | Out-Null
    Call 'RefreshVpnUi'
    Check 'автопроверка подбирает только непроверенные серверы открытой подписки' ($preview.Link -join ',') $link
    $ping[$outsideLink] = $outsidePing
    Check 'скорость показана даже без замера задержки' $servers.Items[0].Speed '24 Мбит/с'
    $speed[$link] = -1.0
    Call 'RefreshVpnUi'
    Check 'неудачный замер скорости показан в строке сервера' $servers.Items[0].Speed 'Скорость недоступна'
    $speed.Remove($link) | Out-Null
    if ($null -ne $savedPing) { $ping[$link] = $savedPing }
    $star = ServerStar
    Check 'кнопка избранного создана для видимой строки' ($null -ne $star) 'True'
    $star.RaiseEvent([Windows.RoutedEventArgs]::new($clickEvent, $star))
    Check 'звезда отмечает сервер в настройках' $cfg.VpnServers[0].Favorite 'True'
    $source = $sources.Children[0]
    $source.RaiseEvent([Windows.RoutedEventArgs]::new($clickEvent, $source))
    $savedHideDead = $cfg.VpnHideDead
    $cfg.VpnHideDead = $false
    $ping[$link] = -1
    Call 'RefreshVpnUi'
    Check 'неответивший профиль остаётся внизу с явным статусом' $servers.Items[$servers.Items.Count-1].Latency 'нет ответа'
    Check 'кнопка показывает число неответивших серверов' $w.FindName('VpnHideDead').Content 'Скрыть неработающие (1)'
    $cfg.VpnHideDead = $true
    Call 'RefreshVpnUi'
    Check 'фильтр скрывает неответивший сервер и заголовок' $servers.Items.Count 1
    $tabField = $lt.GetField('vpnTab', $IF)
    $previousCountry = $tabField.GetValue($l)
    $serverName = $cfg.VpnServers[0].Name
    $cfg.VpnServers[0].Name = 'HiroVPN | Finland'
    $tabField.SetValue($l, 'FI')
    Call 'RefreshVpnUi'
    Check 'фильтр не переключает страну, когда все её серверы скрыты' $tabField.GetValue($l) 'FI'
    Check 'пустая после фильтра страна не запускает проверку другой страны' $lt.GetField('vpnPreviewCandidates', $IF).GetValue($l).Count 0
    $cfg.VpnServers[0].Name = $serverName
    $tabField.SetValue($l, $previousCountry)
    $cfg.VpnHideDead = $savedHideDead
    $ping.Remove($link) | Out-Null
    if ($null -ne $savedPing) { $ping[$link] = $savedPing }
    Call 'RefreshVpnUi'
    $w.FindName('VpnFavoritesOnly').IsChecked = $true
    Click 'VpnFavoritesOnly'
    Check 'фильтр оставляет только избранное' $servers.Items.Count 1
    $w.FindName('VpnFavoritesOnly').IsChecked = $false
    Click 'VpnFavoritesOnly'
    $w.FindName('VpnSearch').Text = 'Amsterdam #2'; Pump 300
    Check 'поиск работает для короткого списка' $servers.Items.Count 1
    Check 'поиск ограничивает проверку' $w.FindName('BtnVpnPing').Content 'Проверить (1)'
    Check 'кандидаты после поиска не выходят за фильтр' (Call 'VpnSourceCandidates').Count 1
    $w.FindName('VpnSearch').Clear(); Pump 300
    $times = $lt.GetField('speedChecked', $IF).GetValue($l)
    $lt.GetField('vpnActive', $IF).SetValue($l, (Call 'VpnKey'))
    $lt.GetField('vpnAppliedRevision', $IF).SetValue($l, $lt.GetField('vpnRouteRevision', $IF).GetValue($l))
    $lt.GetField('vpnVerifiedMs', $IF).SetValue($l, 125)
    $speed[$link] = 92.0
    $speed[$outsideLink] = 37.0
    Call 'RefreshVpnUi'
    Check 'цифра без локального замера не включает выбор по скорости' $w.FindName('BtnVpnBestSpeed').IsEnabled 'False'
    $times[$link] = [DateTime]::Now
    $times[$outsideLink] = [DateTime]::Now
    Check 'проверка обновлений допускает свободное окно' (Call 'CanApplyUpdates') 'True'
    # Имитируем отказ одного источника и ответ следующего без HTTP-запросов.
    $read = $lt.GetMethod('ReadRelease',$IF)
    $fetchType = $read.GetParameters()[2].ParameterType
    $failedRead = [Management.Automation.LanguagePrimitives]::ConvertTo([scriptblock]{ throw 'offline demo' }, $fetchType)
    $generation = $lt.GetField('updateGeneration',$IF).GetValue($l)
    $failed = Call 'ReadRelease' $generation 'demo' $failedRead
    Check 'отказ источника не прерывает сбор каталога' ($failed.IsCompleted -and !$failed.IsFaulted -and $null -eq $failed.Result) 'True'
    $relType = T 'Release'
    $demoRelease = [Activator]::CreateInstance($relType)
    $script:demoTask = [Threading.Tasks.Task].GetMethod('FromResult').MakeGenericMethod($relType).Invoke($null, @($demoRelease))
    $script:fetchCount = 0
    $readDemo = [Management.Automation.LanguagePrimitives]::ConvertTo([scriptblock]{ $script:fetchCount++; $script:demoTask }, $fetchType)
    $afterFailure = Call 'ReadRelease' $generation 'demo' $readDemo
    Check 'после отказа читается другой компонент' ($afterFailure.Result -eq $demoRelease) 'True'
    $obsolete = Call 'ReadRelease' ([int]($generation - 1)) 'demo' $readDemo
    Check 'устаревший запрос не начинает загрузку' ($null -eq $obsolete.Result -and $script:fetchCount -eq 1) 'True'
    foreach ($flag in 'picking','vpnSpeedTesting','vpnPinging','vpnConfirming','quitting','busy','applyingPreset') {
        $lt.GetField($flag,$IF).SetValue($l, $true)
        Check "обновление отложено при $flag" (Call 'CanApplyUpdates') 'False'
        $lt.GetField($flag,$IF).SetValue($l, $false)
    }
    Call 'RefreshVpnUi'; Pump 300
    Check 'доступен выбор по реальным замерам' $w.FindName('BtnVpnBestSpeed').IsEnabled 'True'
    Check 'выбранная строка выделена' $servers.Items[0].Current 'True'
    Capture 'vpn-light'
    $cfg.VpnOn = $false
    $ping[$link] = -1
    Check 'не выбирается сервер с неудачной последней проверкой' (Call 'HasLocalSpeed' $cfg.VpnServers[0]) 'False'
    $ping[$link] = -3
    Check 'не выбирается неподтверждённый сервер' (Call 'HasLocalSpeed' $cfg.VpnServers[0]) 'False'
    $ping[$link] = 36
    $ping[$outsideLink] = 24
    Call 'RefreshVpnUi'
    $lt.GetField('previewPaused',$IF).SetValue($l, $true)
    Click 'BtnVpnBestSpeed'
    Check 'выбор по скорости не возобновляет проверки' $lt.GetField('previewPaused',$IF).GetValue($l) 'True'
    $lt.GetField('previewPaused',$IF).SetValue($l, $false)
    Check 'скорость имеет приоритет над задержкой при явном выборе' $cfg.VpnSelected 0
    Check 'показана причина выбора по скорости' ($w.FindName('VpnCheckStatus').Text -like 'Выбор по скорости*92 Мбит/с*') 'True'
    Click 'BtnVpnBest'
    Check 'отклик имеет приоритет над скоростью при явном выборе' $cfg.VpnSelected 1
    $cfg.VpnOn = $previousVpnRequest
    $times.Clear()
    $speed.Clear()
    Call 'RefreshVpnUi'
    Click 'BtnVpnImport'
    Check 'кнопка импорта раскрывает форму' $w.FindName('VpnImport').IsExpanded 'True'
    $w.FindName('VpnImport').IsExpanded = $false
    $lt.GetField('exiting', $IF).SetValue($l, $true)
    $w.FindName('VpnTabConn').IsChecked = $true
    Pump 300
    Check 'недавние ошибки доступны на вкладке соединений' $w.FindName('BtnVpnFailures').IsVisible 'True'
    Check 'сравнение маршрутов Steam доступно на вкладке соединений' $w.FindName('BtnSteamRoutes').IsVisible 'True'
    Check 'профили приложений доступны на вкладке соединений' $w.FindName('BtnVpnAppProfiles').IsVisible 'True'
    Check 'временный маршрут недоступен, когда лаунчер завершает работу' $w.FindName('BtnVpnTrialApp').IsEnabled 'False'
    $trialField = $lt.GetField('vpnTrialPath', $IF)
    $trialField.SetValue($l, 'C:\Steam\steamwebhelper.exe')
    $lt.GetField('vpnTrialUntil', $IF).SetValue($l, [DateTime]::UtcNow.AddMinutes(5))
    Call 'RefreshVpnTrial'
    Check 'при пробном маршруте видны таймер и приложение' ($w.FindName('VpnTrialInfo').Text -like 'steamwebhelper.exe*') 'True'
    Check 'пробный маршрут можно закончить на этой вкладке' $w.FindName('BtnVpnTrialStop').IsVisible 'True'
    $trialField.SetValue($l, $null)
    Call 'RefreshVpnTrial'
    Click 'BtnVpnProtection'
    Check 'кнопка защиты открывает настройки' $w.FindName('VpnTabRoutes').IsChecked 'True'
    Check 'выбор .exe доступен в настройках защиты' $w.FindName('BtnVpnPickApp').IsVisible 'True'
    $lt.GetField('exiting', $IF).SetValue($l, $false)
    $oldAuto = $cfg.VpnAutoBest
    $cfg.VpnAutoBest = $true
    $lt.GetField('vpnPinging', $IF).SetValue($l, $true)
    (Call 'StartVpnCore' $false).GetAwaiter().GetResult() | Out-Null
    $retryAt = $lt.GetField('vpnAutoRetryAt', $IF)
    Check 'занятая проверка ставит подключение в ближайшую очередь' ($retryAt.GetValue($l) -le [DateTime]::UtcNow) 'True'
    $lt.GetField('vpnPinging', $IF).SetValue($l, $false)
    $lt.GetField('vpnSpeedTesting', $IF).SetValue($l, $true)
    (Call 'StartVpnCore' $false).GetAwaiter().GetResult() | Out-Null
    Check 'замер скорости не отменяет подключение' ($null -ne $retryAt.GetValue($l)) 'True'
    $lt.GetField('vpnSpeedTesting', $IF).SetValue($l, $false)
    Call 'RetryAutoSelection' $false
    Check 'после ошибки запланирован повтор' ($retryAt.GetValue($l) -gt [DateTime]::UtcNow) 'True'
    Call 'RestartAutoWait'
    Check 'смена страны сохраняет запрос без задержки' ($retryAt.GetValue($l) -le [DateTime]::UtcNow) 'True'
    Call 'CancelAutoWait'
    Check 'явная отмена очищает повтор' ($null -eq $retryAt.GetValue($l)) 'True'
    $deadCount = $lt.GetField('vpnDeadChecks', $IF)
    $due = $lt.GetField('vpnHealthDue', $IF)
    $deadCount.SetValue($l, [int]1)
    $due.SetValue($l, [DateTime]::MinValue)
    Call 'BeginVpnSession'
    Check 'первый сбой старого профиля не переносится' $deadCount.GetValue($l) 0
    Check 'новое соединение получает собственную минуту проверки' ($due.GetValue($l) -gt [DateTime]::Now) 'True'
    $cfg.VpnAutoBest = $oldAuto
    $modeBeforeDraft = $cfg.VpnMode
    $draftChoice = if ($modeBeforeDraft -eq 'all') { 'split' } else { 'all' }
    Click 'BtnVpnDefer'
    Click $(if ($draftChoice -eq 'all') { 'VpnModeAll' } else { 'VpnModeSplit' })
    Check 'черновик сохраняет действующий режим' $cfg.VpnMode $modeBeforeDraft
    Check 'режим изменился только в черновике' $cfg.PendingVpnRoutes.Mode $draftChoice
    Check 'виден список отложенных изменений' ($w.FindName('VpnDraftSummary').Text -like '*→*') 'True'
    $previewState = @{}
    $routeTimer = New-Object Windows.Threading.DispatcherTimer
    $routeTimer.Interval = [TimeSpan]::FromMilliseconds(150)
    $routeTimer.Add_Tick({
        $dialog = @($w.OwnedWindows) | Where-Object Title -eq 'Предпросмотр маршрутов' | Select-Object -First 1
        if (!$dialog) { return }
        $routeTimer.Stop()
        try {
            $box = [Windows.LogicalTreeHelper]::FindLogicalNode($dialog,'RoutePreviewInput')
            $result = [Windows.LogicalTreeHelper]::FindLogicalNode($dialog,'RoutePreviewResult')
            $box.Text = 'https://service.example.org/path?hidden=secret'
            $previewState.valid = $result.Text
            Capture 'domain-preview' $dialog
            $box.Text = 'invalid domain'
            $previewState.invalid = $result.Text
        } finally { $dialog.Close() }
    })
    $routeTimer.Start()
    try { Click 'BtnVpnPreviewRoutes' } finally { $routeTimer.Stop() }
    Check 'предпросмотр показывает текущие правила и черновик' ($previewState.valid -like 'Сейчас*После применения*') 'True'
    Check 'путь и параметры не попадают в результат' ($previewState.valid -notlike '*secret*') 'True'
    Check 'явная ошибка неверного адреса' $previewState.invalid 'Проверьте адрес сайта.'
    Check 'предпросмотр сохраняет черновик' $cfg.PendingVpnRoutes.Mode $draftChoice
    $savedOn = $cfg.VpnOn
    $cfg.VpnOn = $true
    $script:cleared = $false
    $fakeStop = [Func[Threading.Tasks.Task]] { [Threading.Tasks.Task]::FromException([InvalidOperationException]::new('stop failed')) }
    $fakeClear = [Func[Threading.Tasks.Task]] { $script:cleared = $true; [Threading.Tasks.Task]::CompletedTask }
    $stopping = Call 'StopVpnSafely' $fakeStop $fakeClear
    Check 'ошибка остановки передаётся пользователю' $stopping.IsFaulted 'True'
    Check 'при неудачной остановке защита остаётся' $script:cleared 'False'
    Check 'при неудачной остановке сохраняется запрос на VPN' $cfg.VpnOn 'True'
    Check 'при неудачной остановке правки остаются в очереди' ($null -ne $cfg.PendingVpnRoutes) 'True'
    Check 'ошибка отдельного компонента отмечена при выходе' (Call 'StopComponent' 'demo' $fakeStop).Result 'False'
    Check 'следующий компонент может завершиться' (Call 'StopComponent' 'demo' $fakeClear).Result 'True'
    $cfg.VpnOn = $savedOn
    Click 'BtnVpnDraftCancel'
    Check 'отмена убирает черновик' ($null -eq $cfg.PendingVpnRoutes) 'True'
    $savedDraftRequest = $cfg.VpnOn
    $cfg.VpnOn = $false
    Click 'BtnVpnDefer'
    Call 'AddVpnListItems' 'deferred-route.example' | Out-Null
    Check 'отложенный сайт виден в сводке' ($w.FindName('VpnDraftSummary').Text -like '*deferred-route.example*') 'True'
    Check 'новый сайт отсутствует в действующих маршрутах' $cfg.VpnDomains.Contains('deferred-route.example') 'False'
    Click 'BtnVpnDraftApply'
    Check 'применение переносит сайт в действующие маршруты' $cfg.VpnDomains.Contains('deferred-route.example') 'True'
    Check 'очередь очищается после применения' ($null -eq $cfg.PendingVpnRoutes) 'True'
    $cfg.VpnDomains.Remove('deferred-route.example') | Out-Null
    $cfg.VpnOn = $savedDraftRequest
    $lt.GetField('exiting', $IF).SetValue($l, $true)
    Check 'подсказка при выключенной защите' $w.FindName('VpnKillScope').Text 'Защита выключена.'
    $cfg.VpnKillSwitch = $true
    Call 'RefreshVpnKillScope'
    Check 'пустая защита предлагает выбрать приложения' $w.FindName('VpnKillScope').Text 'Выберите программы для защиты.'
    $missingExe = Join-Path $work 'AppMoved.exe'
    $cfg.VpnProtectedApps.Add($missingExe)
    Check 'отсутствующий exe отображается как недоступный для защиты' (Call 'VpnProtectionStatus') 'Файлы защищённых программ не найдены. Укажите актуальные пути к .exe.'
    $cfg.VpnProtectedApps.Clear()
    $claudePath = Join-Path $work 'Claude.exe'
    Copy-Item -LiteralPath (Join-Path $work 'ZapretLauncher.exe') -Destination $claudePath
    $cfg.VpnProtectedApps.Add($claudePath)
    $cfg.VpnDomains.Add('claude.ai')
    $cfg.VpnMode = 'all'
    Call 'RefreshVpnKillScope'
    Check 'домен и режим всего трафика не расширяют блокировку' $w.FindName('VpnKillScope').Text 'При обрыве остановится трафик выбранных программ.'
    Check 'выбранный .exe виден в отдельном списке' $w.FindName('VpnProtectedApps').Children.Count 1
    $card = $w.FindName('VpnProtectedApps').Children[0]
    Check 'пока Windows не применила фильтр, строка показывает статус' $card.Children[2].Children[1].Text 'Защита не применена'
    Check 'можно уточнить путь из строки программы' $card.Children[1].Content 'Выбрать новый .exe'
    Check 'пресеты видны внутри блока защиты' $w.FindName('VpnProtectPresets').IsVisible 'True'
    $presetPanel = $w.FindName('VpnProtectPresets')
    $ai = $presetPanel.Children[0].Children | Where-Object { $_.Content.Children[0].Text -eq 'ИИ' }
    $ai.RaiseEvent([Windows.RoutedEventArgs]::new($clickEvent, $ai))
    Pump 150
    $chips = $presetPanel.Children[1].Children
    $claude = $chips | Where-Object { $_.Content.Children[1].Text -eq 'Claude' }
    Check 'пресет Claude отмечен, если выбран его путь' $claude.IsChecked 'True'
    $w.FindName('SwVpnKill').IsChecked = $true
    Capture 'vpn-protection'
    $w.FindName('SwVpnKill').IsChecked = $false
    $claude.RaiseEvent([Windows.RoutedEventArgs]::new($clickEvent, $claude))
    Pump 300
    Check 'снятие пресета убирает программу из защиты' $cfg.VpnProtectedApps.Count 0
    Check 'снятие пресета не трогает доменные маршруты' $cfg.VpnDomains.Count 1
    $cfg.VpnDomains.Clear()
    $cfg.VpnMode = 'split'
    $cfg.VpnKillSwitch = $false
    # Новая симуляция. Начинаем с одинаковой редакции правил в настройках и в ядре.
    $lt.GetField('vpnRouteRevision',$IF).SetValue($l, 0)
    $lt.GetField('vpnAppliedRevision',$IF).SetValue($l, 0)
    Call 'RefreshVpnKillScope'
    Call 'RefreshVpnHealthUi'
    Call 'ResetVpnHealth'
    $vpnWasRequested = $cfg.VpnOn
    $vpnWasRunning = $lt.GetField('vpnRunning', $IF).GetValue($l)
    $cfg.VpnOn = $true
    $lt.GetField('vpnRunning', $IF).SetValue($l, $false)
    Call 'RefreshVpnHealthUi'
    Check 'при обрыве показываем переподключение' $w.FindName('HomeVpnName').Text 'VPN переподключается…'
    Check 'при обрыве не предлагаем второй запуск' $w.FindName('BtnVpnToggle').Content 'Отключить'
    Check 'при обрыве сохраняется запрос на VPN' $w.FindName('ChipVpn').IsChecked 'True'
    Check 'при обрыве убираем старый замер' $w.FindName('HomeVpnLatency').Text ''
    Check 'сохранённый профиль не считается применённым при выключенном ядре' (Call 'AppProfileSaveStatus') 'Маршрут сохранён, но пока не применён.'
    $cfg.VpnOn = $false
    Check 'профиль сохранён до ручного старта' (Call 'AppProfileSaveStatus') 'Маршрут сохранён. Он включится при запуске VPN.'
    $cfg.VpnOn = $vpnWasRequested
    $lt.GetField('vpnRunning', $IF).SetValue($l, $vpnWasRunning)
    Check 'VPN без пробы не показывает успех' $w.FindName('VpnHealthText').Text 'Трафик через VPN ещё не проверен'
    $lt.GetField('vpnVerifiedMs',$IF).SetValue($l, 125)
    $lt.GetField('vpnActive',$IF).SetValue($l, (Call 'VpnKey'))
    Call 'RefreshVpnHealthUi'
    Check 'VPN показывает подтверждённый запрос' $w.FindName('VpnHealthText').Text 'Проверочный запрос прошёл через VPN · 125 мс'
    Call 'RecordVpnProbe' ([int]-1)
    Check 'неудачная повторная проба сбрасывает статус' $w.FindName('HomeVpnName').Text 'Нет ответа через VPN'
    Check 'неудачная повторная проба убирает старую задержку' $w.FindName('HomeVpnLatency').Text ''
    Call 'RecordVpnProbe' ([int]47)
    Check 'восстановление возвращает подтверждённый статус' $w.FindName('VpnStatus').Text 'Подключён'
    Check 'восстановление показывает новый отклик' $w.FindName('HomeVpnLatency').Text '47 мс'
    $lt.GetField('vpnRouteRevision',$IF).SetValue($l, 1)
    Call 'RefreshVpnHealthUi'
    Check 'VPN со старыми правилами не показывает подтверждённый маршрут' $w.FindName('VpnHealthText').Text 'Трафик через VPN ещё не проверен'
    Check 'нет зелёного статуса при смене правил' $w.FindName('VpnStatus').Text 'VPN переподключается…'
    $lt.GetField('vpnRouteRevision',$IF).SetValue($l, 0)
    $lt.GetField('vpnRunning',$IF).SetValue($l, $false)
    $lt.GetField('vpnHealthIssue',$IF).SetValue($l, 'Тестовая ошибка')
    Call 'RefreshVpnHealthUi'
    Check 'VPN после ошибки предлагает повторить подключение' $w.FindName('BtnVpnHealth').Content 'Повторить подключение'
    $lt.GetField('vpnRunning',$IF).SetValue($l, $true)
    Call 'ResetVpnHealth'
    Nav 'Home'; Up 'IllVpn'; Check 'карточка «VPN» → страница VPN' (Page) 'Vpn'
    Nav 'Home'; Up 'IllWatch'; Check 'карточка «Сторож» → настройки' (Page) 'Settings'
    Nav 'Home'; Up 'HomeVpnCard'; Check 'верхняя карточка VPN → страница VPN' (Page) 'Vpn'
    Nav 'Home'; Check 'запасная стратегия показана' ($w.FindName('HomeAlt').Visibility) 'Visible'
    Check '«все ›» с числом стратегий' ($w.FindName('HomeAllStrategies').Content) 'все 4 ›'
    $w.FindName('TopSearch').Text = 'ALT7'; Pump 400
    Check 'поиск сверху открывает список' (Page) 'Strategies'
    Check 'поиск сверху фильтрует список' ($w.FindName('StrategyList').Items.Count) 1
    Check 'есть результаты — пустой заглушки нет' ($w.FindName('StrategyEmpty').Visibility) 'Collapsed'
    $w.FindName('TopSearch').Text = 'нет-такой'; Pump 400
    Check 'поиск без результатов — заглушка «Ничего не найдено»' ("{0}|{1}" -f $w.FindName('StrategyEmpty').Visibility, $w.FindName('StrategyEmpty').Content.Children[1].Text) 'Visible|Ничего не найдено'
    $w.FindName('TopSearch').Text = ''; Pump 300
    Check 'очистка поиска возвращает весь список' ($w.FindName('StrategyList').Items.Count) 4
    Nav 'Home'
    $w.FindName('ConflictBar').Visibility = 'Visible'; Nav 'Vpn'
    Check 'предупреждение видно и на странице VPN' ([int]($w.FindName('ConflictBar').IsVisible -and $w.FindName('ConflictBar').ActualHeight -gt 0)) 1
    $w.FindName('ConflictBar').Visibility = 'Collapsed'; Nav 'Home'

    "== Состояния главной"
    Check 'обход работает, всё открывается' (State 'on' $true) 'Обход работает. | Всё открывается.'
    Check 'обход выключен' (State 'off' $false) 'Обход выключен. | Включить — один клик.'
    Check 'пауза из-за VPN' (State 'pause' $false) 'Обход на паузе. | Работает VPN.'
    $saved = @($cfg.VpnServers); $cfg.VpnServers.Clear(); $lt.GetField('vpnRunning', $IF).SetValue($l, $false); State 'on' $true | Out-Null
    Check 'без серверов: карточка VPN' $w.FindName('IllVpnTitle').Text 'VPN не настроен'
    Check 'без серверов: верхняя карточка' $w.FindName('HomeVpnInfo').Text 'Сервер не добавлен'
    foreach ($s in $saved) { $cfg.VpnServers.Add($s) }
    # живые картинки: сторож спит, VPN выключен, идёт подбор
    Write-Host 'Home watchdog and strategy selection'
    $cfg.Watchdog = $false; $lt.GetField('vpnRunning', $IF).SetValue($l, $false); Call 'UpdateGreeting' | Out-Null
    Check 'сторож спит — «zZ» на щите' $w.FindName('IllWatchCheck').Text 'zZ'
    Check 'VPN выключен — круг серый' ([string]$w.FindName('IllVpnCircle').Fill -eq [string]$app.Resources['IconBg']) 'True'
    $lt.GetField('picking', $IF).SetValue($l, $true); $w.FindName('PowerStatus').Text = 'Подбор 5 / 19'; Call 'UpdateGreeting' | Out-Null
    Check 'подбор — заголовок карточки стратегии' $w.FindName('IllStratTitle').Text 'Идёт подбор'
    Check 'подбор — счётчик в подписи' $w.FindName('IllStratSub').Text 'Подбор 5 / 19'
    Check 'при завершении стрелки подбора остановлены' $lt.GetField('illStratSpinning',$IF).GetValue($l) 'False'
    Write-Host 'Home selection motion'
    $lt.GetField('exiting',$IF).SetValue($l,$false)
    Call 'RefreshHomeActivity'
    Check 'подбор на главной учитывает системные эффекты' $lt.GetField('illStratSpinning',$IF).GetValue($l) ([Windows.SystemParameters]::ClientAreaAnimation)
    $lt.GetField('exiting',$IF).SetValue($l,$true)
    Call 'RefreshHomeActivity'
    $lt.GetField('picking', $IF).SetValue($l, $false); $cfg.Watchdog = $true; $lt.GetField('vpnRunning', $IF).SetValue($l, $true); Call 'UpdateGreeting' | Out-Null
    Check 'сторож снова на посту — галочка' ([int][char]$w.FindName('IllWatchCheck').Text[0]) 0xE8FB

    "== Размер окна и масштаб"
    $area = [Windows.SystemParameters]::WorkArea
    Check 'минимальная ширина — 1080 или экран' $w.MinWidth ([Math]::Min(1080, $area.Width))
    $cfg.Scale = 130; Call 'ApplyScale'; Pump 200
    Check 'масштаб 130%: минимум не шире экрана' ([int]($w.MinWidth -le $area.Width)) 1
    Check 'масштаб 130%: минимум не выше экрана' ([int]($w.MinHeight -le $area.Height)) 1
    $w.Width = $w.MinWidth; $w.Height = $w.MinHeight; Pump 400
    Check 'масштаб 130%: кнопка «Закрыть» на экране' ([int]($w.FindName('BtnClose').PointToScreen((New-Object Windows.Point 0, 0)).X -lt ($area.Right * [Windows.PresentationSource]::FromVisual($w).CompositionTarget.TransformToDevice.M11))) 1
    $cfg.Scale = 100; Call 'ApplyScale'
    $w.Width = 1240; $w.Height = 760; $w.FindName('HomeAdvanced').IsExpanded = $false
    $lt.GetField('vpnVerifiedMs', $IF).SetValue($l, 125)
    Call 'RefreshVpnHealthUi'
    $cfg.Theme = 'dark'; Call 'ApplyTheme'; State 'on' $true | Out-Null; Pump 300
    Check 'робот заметен на главной' ($w.FindName('Mascot').ActualWidth -ge 120) 'True'
    Check 'фон использует две группы кривых' $w.FindName('HomeWaves').Children[0].Children.Count 2
    $rates = [Collections.Generic.List[double]]::new()
    Call 'RenderHomeTrace' 'HomeNet' $rates
    Check 'без данных отсутствует график' ($null -eq $w.FindName('HomeNetTrace').Data) 'True'
    Check 'без данных показываем прочерк' $w.FindName('HomeNetRate').Text '—'
    $rates.AddRange([double[]](0.7,1.3,1.1,2.4,1.7,1.2,0.7,2.2,1.9,3.8,2.8,1.5,2.3,2.6,1.9,2.2,3.4))
    Call 'RenderHomeTrace' 'HomeNet' $rates
    $rates.Clear()
    $rates.AddRange([double[]](0.1,0.2,1.1,0.5,0.6,0.3,1.4,0.6,0.3,0.3,1.6,0.7,1.3,1.1,0.5,0.8,0.6))
    Call 'RenderHomeTrace' 'HomeVpn' $rates
    Check 'сетевая кривая готова к отрисовке' $w.FindName('HomeNetTrace').Data.IsFrozen 'True'
    Check 'два независимых замера' ($w.FindName('HomeNetRate').Text -ne $w.FindName('HomeVpnRate').Text) 'True'
    $w.FindName('NetStatus').Text = 'Ethernet'
    Capture 'home-dark'
    $cfg.VpnApps.Add('Example.exe')
    $cfg.VpnApps.Add('Work.exe')
    Call 'UpdateGreeting'
    $w.FindName('HomeAppRoutes').IsExpanded = $true
    Pump 300; Capture 'home-routes-dark'
    Click 'BtnHomeTeal'
    Check 'быстрый акцент на главной' $cfg.Accent 'teal'
    Write-Host 'Home motion and visibility'
    $lt.GetField('exiting',$IF).SetValue($l,$false)
    Call 'RefreshHomeActivity'
    Check 'волны учитывают системную настройку' $lt.GetField('wavesPlaying',$IF).GetValue($l) ([Windows.SystemParameters]::ClientAreaAnimation)
    $pulses = $lt.GetField('routePulses',$IF).GetValue($l)
    Check 'маршруты проверенного туннеля могут показывать импульс' $pulses.Count 2
    Check 'импульсы учитывают настройки Windows' $pulses[0].HasAnimatedProperties ([Windows.SystemParameters]::ClientAreaAnimation)
    Click 'BtnHomeMotion'
    Check 'пауза сохранена' $cfg.ReduceMotion 'True'
    Check 'пауза останавливает волны' $lt.GetField('wavesPlaying',$IF).GetValue($l) 'False'
    Check 'пауза останавливает импульсы' $pulses[0].HasAnimatedProperties 'False'
    Check 'у робота нет активных анимаций' ($null -eq $lt.GetField('mascotPlaying',$IF).GetValue($l)) 'True'
    Click 'BtnHomeMotion'
    Nav 'Log'
    Check 'фоновая вкладка останавливает волны' $lt.GetField('wavesPlaying',$IF).GetValue($l) 'False'
    Nav 'Home'
    Check 'при возвращении на главную движение восстанавливается' $lt.GetField('wavesPlaying',$IF).GetValue($l) ([Windows.SystemParameters]::ClientAreaAnimation)
    $w.WindowState = 'Minimized'; Pump 150
    Check 'свёрнутое окно останавливает движение' $lt.GetField('wavesPlaying',$IF).GetValue($l) 'False'
    Check 'свёрнутое окно останавливает таймер робота' $lt.GetField('mascotBlinkTimer',$IF).GetValue($l).IsEnabled 'False'
    $w.WindowState = 'Normal'; Pump 350
    Check 'после разворачивания анимации учитывают настройки Windows' $lt.GetField('wavesPlaying',$IF).GetValue($l) ([Windows.SystemParameters]::ClientAreaAnimation)
    State 'on' $true | Out-Null
    $w.FindName('NetStatus').Text = 'Ethernet'
    Capture 'home-mint'
    CaptureMotion '1-ok' 40
    $lt.GetField('siteChecking',$IF).SetValue($l,$true)
    Call 'UpdateGreeting'
    Check 'при проверке робот показывает ожидание' $lt.GetField('mascotMood',$IF).GetValue($l) 'busy'
    Check 'заголовок сообщает о проверке' $w.FindName('HomeHeadline').Text 'Проверяю сайты…'
    Check 'под заголовком видны проверяемые сайты' ($w.FindName('HomeAdvice').Text -like 'Discord*YouTube*') 'True'
    CaptureMotion '2-check' 23
    $lt.GetField('siteChecking',$IF).SetValue($l,$false)
    Call 'UpdateGreeting'
    $lostPin = [Activator]::CreateInstance((T 'VpnAppProfile'))
    $lostPin.App = 'C:\Demo\Pinned.exe'; $lostPin.Server = 'no-server'
    $cfg.VpnAppProfiles.Add($lostPin)
    Call 'UpdateGreeting'
    Check 'недоступный профиль виден как заблокированный' ([Windows.Automation.AutomationProperties]::GetName($w.FindName('HomeAppList').Children[0]) -like '*Профиль недоступен*') 'True'
    Check 'нет импульса у недоступного профиля' $pulses.Count 2
    $cfg.VpnAppProfiles.Remove($lostPin) | Out-Null
    Call 'UpdateGreeting'
    # Данные для отрисовки только в памяти демо-процесса. Не вызываем ни Apply, ни Clear.
    $policyField = (T 'VpnFirewall').GetField('applied',$SF)
    $beforePolicy = $policyField.GetValue($null)
    Write-Host 'Home IP hold, drop and recovery'
    $policyArgs = [object[]]@('demo', [string[]]@('C:\Demo\One.exe','C:\Demo\Two.exe'), [uint64]1, [string[]]@('C:\Demo\Two.exe'))
    try {
        $policyField.SetValue($null, [Activator]::CreateInstance($policyField.FieldType, $policyArgs))
        Call 'UpdateGreeting'
        Check 'при ожидании IP показана только удерживаемая программа' ($w.FindName('HomeAdvice').Text -like 'На паузе до подтверждения IP*Two.exe') 'True'
        Check 'при ожидании IP робот не сообщает об обрыве' $w.FindName('Mascot').ToolTip 'Ожидается подтверждение IP'
        Check 'пока ждём IP, программа идёт первой' ([Windows.Automation.AutomationProperties]::GetName($w.FindName('HomeAppList').Children[0]) -like 'Two.exe*На паузе*') 'True'
        CaptureMotion '3-ip' 30
        $lt.GetField('vpnRunning',$IF).SetValue($l, $false)
        Call 'UpdateGreeting'
        Check 'при потере туннеля виден весь применённый список' ($w.FindName('HomeAdvice').Text -like 'На паузе до подключения VPN*One.exe*Two.exe') 'True'
        Check 'защита важнее старого результата замера' $w.FindName('VpnStatus').Text 'Трафик приостановлен'
        Check 'заголовок отражает обрыв' $w.FindName('HomeHeadline').Text 'Трафик приостановлен'
        Check 'эмоция при обрыве' $lt.GetField('mascotMood',$IF).GetValue($l) 'alert'
        Check 'во время обрыва нет движущихся маршрутов VPN' $lt.GetField('routePulses',$IF).GetValue($l).Count 0
        $rates.Clear()
        Call 'RenderHomeTrace' 'HomeVpn' $rates
        Check 'пауза открывает диагностику' $w.FindName('BtnHomeAdvice').Content 'Почему на паузе?'
        Call 'SetConnectionEvent' 'Трафик приостановлен' 'One.exe, Two.exe'
        CaptureMotion '4-held' 34
        Pump 320; Capture 'home-paused-dark'
    } finally {
        $policyField.SetValue($null, $beforePolicy)
        $lt.GetField('vpnRunning',$IF).SetValue($l, $true)
        Call 'SetConnectionEvent' 'VPN переподключился' 'Amsterdam #2'
        Call 'UpdateGreeting'
        Check 'при восстановлении возвращается обычный заголовок' $w.FindName('HomeHeadline').Text 'Всё работает'
        Check 'при восстановлении робот снова улыбается' $lt.GetField('mascotMood',$IF).GetValue($l) 'happy'
        CaptureMotion '5-restored' 29
        $lt.GetField('exiting',$IF).SetValue($l,$true)
    }
    $w.FindName('HomeAppRoutes').IsExpanded = $false
    $cfg.VpnApps.Remove('Example.exe') | Out-Null
    $cfg.VpnApps.Remove('Work.exe') | Out-Null
    Nav 'Vpn'; $w.FindName('VpnTabServers').IsChecked = $true; Pump 350; Capture 'vpn-dark'
    $lt.GetField('exiting', $IF).SetValue($l, $false)
    $measurementId = (T 'VpnAppProfile').GetMethod('ServerId', $SF).Invoke($null, @($cfg.VpnServers[0].Link))
    $measurementFile = Join-Path $work 'test-vpn-measurements.json'
    @{Version=1;CheckedUtc=[DateTime]::UtcNow.ToString('o');Results=@(@{Id=$measurementId;Delay=321;Mbps=29})} |
        ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $measurementFile -Encoding UTF8
    $measurement = (T 'VpnMeasurementReport').GetMethod('Read', $SF).Invoke($null, [object[]]@([string]$measurementFile))
    Check 'импорт связывает результаты с профилем по идентификатору' (Call 'ApplyVpnMeasurements' $measurement $true) 1
    Call 'RefreshVpnUi'
    Check 'задержка из отчёта в колонке отклика' $servers.Items[0].Latency '321 мс'
    Check 'скорость из отчёта в отдельной колонке' $servers.Items[0].Speed '29 Мбит/с'
    Check 'импортированная скорость не определяет победителя' $w.FindName('BtnVpnBestSpeed').IsEnabled 'False'
    Check 'для отчёта указана дата замера' ($servers.Items[0].Detail -like '*Импорт*') 'True'
    Check 'импорт включает фильтр ответивших серверов' $w.FindName('VpnAnsweredOnly').IsChecked 'True'
    Check 'импорт сохраняет замеры для перезапуска' (Test-Path -LiteralPath (Join-Path $work 'vpn-measurements.json')) 'True'
    Check 'импортированная задержка требует перепроверки при выборе' ($lt.GetField('importedVpnDelays', $IF).GetValue($l).ContainsKey($cfg.VpnServers[0].Link)) 'True'

    # Синтетические профили без подписки. Таймеры и проверка сети выключены.
    $originalServers = $cfg.VpnServers
    $cfg.VpnServers = [Activator]::CreateInstance($originalServers.GetType())
    $lt.GetField('vpnSource', $IF).SetValue($l, $null)
    $lt.GetField('vpnAnsweredOnly', $IF).SetValue($l, $false)
    $lt.GetField('vpnFavoritesOnly', $IF).SetValue($l, $false)
    $cfg.VpnHideDead = $false
    $w.FindName('VpnSearch').Clear()
    foreach ($size in 100,559,1000) {
        while ($cfg.VpnServers.Count -lt $size) {
            $number = $cfg.VpnServers.Count + 1
            $node = [Activator]::CreateInstance($VS)
            $node.Name = 'HiroVPN | Finland | 600 Mbps'
            $node.Link = "vless://11111111-1111-1111-1111-111111111111@node-$number.example.org:443?type=tcp#demo"
            $cfg.VpnServers.Add($node)
        }
        $timer = [Diagnostics.Stopwatch]::StartNew()
        Call 'RefreshVpnUi'
        $servers.BringIntoView()
        $w.UpdateLayout()
        $timer.Stop()
        Pump 80
        Check "строк в подписке $size" $servers.Items.Count $size
        $realized = 0
        for ($i=0; $i -lt $size; $i++) {
            if ($null -ne $servers.ItemContainerGenerator.ContainerFromIndex($i)) { $realized++ }
        }
        Write-Output "PERF $size servers, $realized containers, $($timer.ElapsedMilliseconds) ms"
        Check "виртуализация $size" ($realized -gt 0 -and $realized -lt 50) 'True'
        $mid = [int]($size / 2)
        $servers.ScrollIntoView($servers.Items[$mid])
        Pump 80
        $rows = $servers.ItemsSource
        Call 'UpdateServerValues'
        $w.UpdateLayout()
        Check "замеры сохраняют список $size" ([object]::ReferenceEquals($rows,$servers.ItemsSource)) 'True'
        Check "видимая строка сохраняется $size" ($null -ne $servers.ItemContainerGenerator.ContainerFromIndex($mid)) 'True'
        $ping[$cfg.VpnServers[5].Link] = 85
        $ping[$cfg.VpnServers[6].Link] = 45
        Click 'VpnSort1'
        Check "сортировка оставляет выбранный сервер сверху $size" $servers.Items[0].Title ('● ' + $cfg.VpnServers[$cfg.VpnSelected].Name)
        Check "сортировка сохраняет прокрутку $size" ($null -ne $servers.ItemContainerGenerator.ContainerFromIndex($mid)) 'True'
        $ping.Remove($cfg.VpnServers[5].Link) | Out-Null
        $ping.Remove($cfg.VpnServers[6].Link) | Out-Null
    }
    $draft = (T 'VpnRouteDraft').GetMethod('Copy', $SF).Invoke($null, @($cfg))
    $draft.GetType().GetMethod('Apply', $IF).Invoke($draft, @($cfg))
    $cfg.VpnDomains.Add('draft-test.example.org')
    Check 'снимок маршрутов не меняется вместе с настройками' $draft.Domains.Contains('draft-test.example.org') 'False'
    $cfg.VpnDomains.Remove('draft-test.example.org') | Out-Null
    $key42 = $cfg.VpnServers[0].Link
    $obsolete42 = 'vless://old@example.invalid:443#obsolete'
    foreach ($field42 in 'vpnSpeed','vpnPing') {
        $dict42 = $lt.GetField($field42,$IF).GetValue($l)
        $dict42[$obsolete42] = 100
        $dict42[$key42] = 101
    }
    Call 'PruneServerMeasurements'
    foreach ($field42 in 'vpnSpeed','vpnPing') {
        $dict42 = $lt.GetField($field42,$IF).GetValue($l)
        Check "старый ключ исчез из $field42" $dict42.ContainsKey($obsolete42) 'False'
        Check "действующий замер сохранился в $field42" $dict42.ContainsKey($key42) 'True'
    }
    $cfg.VpnServers = $originalServers
    Call 'RefreshVpnUi'
    Nav 'Home'
    $restoredConfig = '{"Strategy":"general.bat","VpnMode":"all"}'
    $configFile = Join-Path $work 'launcher.json'
    [IO.File]::WriteAllText($configFile, $restoredConfig)
    $lt.GetField('exiting', $IF).SetValue($l, $false)
    Call 'Exit' $false
    Check 'выход после восстановления сохраняет копию на диске' ([IO.File]::ReadAllText($configFile)) $restoredConfig
}
catch { $script:fails++; "  FAIL проверка прервалась: $($_.Exception.Message)"; "       " + $_.InvocationInfo.PositionMessage }
finally { try { $lt.GetField('tray', $IF).GetValue($l).Visible = $false } catch { } }   # значок копии не остаётся в трее

""
if ($script:fails -gt 0) { "FAILED: $script:fails, passed: $script:passed"; exit 1 }
"OK: $script:passed checks passed"
exit 0
