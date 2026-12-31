# Zapret Launcher

**Русский** · [English](README.md)

**Discord, YouTube и Telegram снова работают — одним нажатием.** Zapret Launcher — удобная оболочка для [zapret-discord-youtube](https://github.com/Flowseal/zapret-discord-youtube) (Flowseal) со встроенным VPN-клиентом. Больше никаких `.bat`-файлов, консольных окон и ручного перебора стратегий: лаунчер сам найдёт рабочую, сам её обновит и сам починит, если что-то сломается.

<p align="center">
  <img src="docs/screenshots/demo-ru.gif" alt="Zapret Launcher: обход, VPN, домены и настройки" width="820">
</p>

<table>
  <tr>
    <td width="50%"><img src="docs/screenshots/vpn-ru.png" alt="Встроенный VPN"></td>
    <td width="50%"><img src="docs/screenshots/main-light-ru.png" alt="Светлая тема"></td>
  </tr>
  <tr>
    <td align="center">Встроенный VPN: флаги, пинг, подписка</td>
    <td align="center">Светлая тема</td>
  </tr>
  <tr>
    <td width="50%"><img src="docs/screenshots/settings-ru.png" alt="Настройки"></td>
    <td width="50%" align="center"><img src="docs/screenshots/flyout-ru.png" alt="Мини-окно у трея" width="330"></td>
  </tr>
  <tr>
    <td align="center">Настройки по вкладкам</td>
    <td align="center">Мини-окно у трея — открывается кликом по значку</td>
  </tr>
</table>

## Установка — минута

1. Скачайте **ZapretLauncherSetup.exe** со страницы [Releases](https://github.com/Pont1fe/zapret-launcher/releases/latest).
2. Запустите и нажмите «Установить». Лаунчер встанет в `C:\ZapretLauncher` и при первом запуске сам скачает свежий zapret.
3. Нажмите большую карточку-переключатель — или «Подобрать стратегию», и лаунчер сам найдёт ту, что работает у вашего провайдера.

Или через [Scoop](https://scoop.sh) — он скачает тот же установщик и запустит его:

```
scoop bucket add zapret-launcher https://github.com/Pont1fe/zapret-launcher
scoop install zapret-launcher
```

> Windows SmartScreen может предупредить, что приложение не подписано: «Подробнее» → «Выполнить в любом случае». Антивирус может ругаться на драйвер WinDivert, без которого zapret не работает, — добавьте папку лаунчера в исключения.

## Что умеет

На главной робот показывает состояние соединения. Нажмите на него, чтобы проверить сайты или узнать причину паузы. Справа можно выбрать цвет и приостановить анимации. График «Сеть» включает трафик VPN, а график «VPN» показывает данные самого туннеля.

### 🛡️ Обход блокировок без возни
- **Одна кнопка** — и обход работает. winws запускается без консольного окна, лаунчер живёт в трее.
- **Автоподбор стратегии**: лаунчер по очереди проверяет все стратегии на Discord, YouTube, видео YouTube и Telegram и включает лучшую. Прогресс виден прямо на карточке.
- **Сторож** следит за обходом: упал winws — перезапустит, перестали открываться сайты — сам подберёт новую стратегию.
- **Своя стратегия для каждой сети**: дома, на мобильном интернете и в кафе лаунчер помнит, что работало именно здесь.
- **Карточки сайтов** показывают, открываются ли Discord, YouTube и Telegram и за сколько миллисекунд, а полоска «За сутки» — как работал обход весь день.

### 🌍 Встроенный VPN (новое в 4.0)
- Вставьте ключ **vless / vmess / trojan / ss / hysteria2 / tuic**, адрес подписки или просто **отсканируйте QR-код** — с картинки или прямо с экрана.
- **Умная маршрутизация**: через VPN идут только нужные сайты и программы, или всё, кроме российских сайтов (режим «Россия напрямую»), — банки и Госуслуги работают как обычно.
- **Проверка серверов** открывает страницу через каждый сервер. Список можно отфильтровать, скрыть неответившие серверы и выбрать по отклику или измеренной скорости загрузки. Автовыбор подберёт замену при сбое.
- **Маршруты приложений** на главной показывают правила и причину паузы. В разделе VPN можно проверить, как изменится маршрут сайта после применения черновика, без обращения к сайту.
- **Не пускать мимо VPN**: правила Windows защищают при падении ядра и переподключении. Блокировка действует на выбранные программы по полному пути к их .exe. При смене пути после обновления программы проверьте её статус в списке защиты. Явное выключение VPN или выход из лаунчера снимает защиту.
- **История серверов** открывается по значку карандаша. Здесь можно дать серверу своё имя и сравнить долю успешных ответов, отклик и скорость за 7 и 30 дней.
- Серверы по странам с флагами, трафик и срок подписки, график скорости и живой журнал соединений.
- Ключи с транспортом **xhttp** работают через ядро Xray — оно скачается само.
- Серверы **AmneziaWG**, в том числе Amnezia Premium: файл из приложения Amnezia («Файлы конфигурации») добавляется кнопкой «Файл AmneziaWG…», ядро AmneziaWG скачается само.

### 💬 Telegram
- Desktop работает через локальный [tg-ws-proxy](https://github.com/Flowseal/tg-ws-proxy), Web — через записи в hosts. Всё включается одним переключателем.

### ✨ И приятные мелочи
- **Автообновление** zapret, tg-ws-proxy и самого лаунчера. Не понравилась новая версия — верните прошлую одной кнопкой.
- **Готовые наборы сайтов** — YouTube, Discord, Instagram, ChatGPT и другие одной кнопкой, в zapret и в маршрутах VPN. Наборы обновляются сами: если сервис завёл новый домен, он появится у всех без нового релиза.
- **Защищённый DNS** (DNS over HTTPS), **Game Filter**, **IPSet** и свои домены — прямо в окне, без `service.bat`.
- **Резервная копия настроек** в файл и обратно — удобно при переустановке Windows.
- **Отчёт одной кнопкой**: журналы и сведения о системе одним архивом (без ключей VPN и адресов серверов), чтобы отправить, если что-то не работает. Кнопка «Сообщить о проблеме» заодно откроет новую заявку на GitHub с уже заполненными версиями.
- Тёмная и светлая темы, цвет акцента, масштаб, прозрачный фон Mica.
- Уведомления Windows с кнопками действий, автозапуск без запроса UAC, меню на значке в панели задач.
- Русский и английский интерфейс; удаление через «Установленные приложения» Windows.

## Сборка из исходников

[Журнал разработки](docs/DEVELOPMENT.md) · [Стек и тестовая сборка](docs/STACK.md) · [Критерии приёмки](docs/FEATURES.md) · [Проблемы и решения](docs/TROUBLESHOOTING.md)

Нужен только Windows 10/11: используется встроенный компилятор C# из .NET Framework 4.8.

```
powershell -ExecutionPolicy Bypass -File build.ps1
```

Готовые `ZapretLauncher.exe` и `ZapretLauncherSetup.exe` появятся в папке `dist`. Тесты логики (разбор ключей VPN, домены, наборы, hosts, перевод) — после сборки; окно они не открывают и обход с VPN не трогают:

```
powershell -ExecutionPolicy Bypass -File tests\run.ps1
```

Тесты интерфейса открывают копию окна в демо-режиме (без обхода, VPN и обновлений) и прокликивают её: переходы по страницам, перетаскивание за верхнюю панель, масштаб 130%:

```
powershell -STA -ExecutionPolicy Bypass -File tests\ui.ps1
```

Проверка реального трафика при обрыве туннеля запускается вручную на отдельной тестовой Windows-VM от администратора. Нужны тестовый sing-box и доступный TCP-порт на другом компьютере под вашим управлением.

```powershell
powershell -File tests\wfp-tunnel.ps1 -DedicatedVm -VpnCore C:\Test\sing-box.exe -PeerAddress 192.168.56.1 -PeerPort 9090
```

Для проверки запуска, перезапуска и отката Flowseal на отдельной Windows-VM запустите от администратора с официальными ZIP-архивами и доступным тестовым HTTPS-адресом:

```powershell
powershell -File tests\flowseal-live.ps1 -DedicatedVm -LegacyZip C:\Test\flowseal-1.10.4.zip -NewZip C:\Test\flowseal-2.0.0.zip -ProbeUrl https://example.com/
```

Релизы собирает GitHub Actions: поменяйте `AppVersion` в `app/App.cs`, обновите `RELEASE_NOTES.md` и отправьте тег `vX.Y.Z`. Если тесты не прошли, релиз не публикуется.

- `app/` — лаунчер (WPF): `Launcher.cs` — главное окно, остальное в `Launcher.*.cs` по разделам (`Bypass`, `Watchdog`, `Vpn`, `VpnRoutes`, `Lists`, `Network`, `Updates`, `Pages` и другие), `Watchdog.cs` — когда сторож ждёт, перезапускает и подбирает стратегию, `Zapret.cs` — работа с zapret, `Vpn.cs` — VPN (sing-box и Xray), `AmneziaWG.cs` — серверы AmneziaWG, `Telegram.cs`, `Network.cs` — проверки сайтов и сети, `Toast.cs` — уведомления, `I18n.cs` — перевод, `Shell.cs` — значки, ярлыки, самообновление, `ui.xaml` — интерфейс.
- `installer/` — установщик (WinForms).
- `presets/sites.json` — готовые наборы сайтов, которые скачивает лаунчер ([как править](presets/README.md)).
- `tests/` — тесты логики.

## Благодарности

- [Flowseal/zapret-discord-youtube](https://github.com/Flowseal/zapret-discord-youtube) и [bol-van/zapret](https://github.com/bol-van/zapret) — сам обход.
- [Flowseal/tg-ws-proxy](https://github.com/Flowseal/tg-ws-proxy) — прокси для Telegram Desktop.
- [SagerNet/sing-box](https://github.com/SagerNet/sing-box), [XTLS/Xray-core](https://github.com/XTLS/Xray-core) и [AmneziaWG](https://github.com/amnezia-vpn/amneziawg-windows-client) — ядра VPN.
- [ZXing.Net](https://github.com/micjahn/ZXing.Net) — чтение QR-кодов, [flagcdn.com](https://flagcdn.com) — флаги стран.

Лаунчер — неофициальная оболочка; zapret, tg-ws-proxy, sing-box, Xray и AmneziaWG скачиваются напрямую из релизов их авторов.

## Лицензия

[MIT](LICENSE). У программ, которые скачивает лаунчер (zapret, tg-ws-proxy, sing-box, Xray, AmneziaWG), — свои лицензии. В лаунчер встроена библиотека [ZXing.Net](https://github.com/micjahn/ZXing.Net) под [лицензией Apache 2.0](https://github.com/micjahn/ZXing.Net/blob/master/COPYING).
