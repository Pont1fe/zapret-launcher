# Стек и сборка Zapret Launcher

[Журнал разработки](DEVELOPMENT.md)

Основная версия **4.4.0** собирается обычным запуском [build.ps1](../build.ps1). Номер определяет [AppVersion.Value](../app/App.cs). Для локальных проверок не требуется устанавливать лаунчер или запускать рабочий VPN.

## Как устроен проект

| Часть | Где искать код |
| --- | --- |
| Окно и события | [App.cs](../app/App.cs) загружает настройки и [стили WPF](../app/styles.xaml). [Launcher.cs](../app/Launcher.cs) читает [разметку окна](../app/ui.xaml), а [Launcher.Events.cs](../app/Launcher.Events.cs) связывает элементы с действиями. Класс `Launcher` разделён между файлами `Launcher.*.cs` с помощью `partial`. |
| Трей и панель задач | [Launcher.Tray.cs](../app/Launcher.Tray.cs) использует `NotifyIcon` из Windows Forms и [мини-окно WPF](../app/flyout.xaml). [Shell.cs](../app/Shell.cs) извлекает из ресурсов [программу для меню](../helper/Cmd.cs). Она передаёт команды через файлы в `%ProgramData%`. |
| Данные | [Core.cs](../app/Core.cs) хранит `launcher.json` и `launcher.log` рядом с EXE. Для JSON используется `JavaScriptSerializer`. [Extras.cs](../app/Extras.cs) сохраняет резервную копию в `%AppData%` в папке соответствующего канала. |
| Стратегии и восстановление | [Network.cs](../app/Network.cs) проверяет сайты. [Watchdog.cs](../app/Watchdog.cs) решает, когда сменить стратегию, а [Launcher.Watchdog.cs](../app/Launcher.Watchdog.cs) выполняет решение. [ConnectionRepair.cs](../app/ConnectionRepair.cs) повторяет диагностику после каждого действия. |
| Профили и наборы сайтов | [Launcher.Presets.cs](../app/Launcher.Presets.cs) отвечает за пробную смену профиля подключения и откат. [Presets.cs](../app/Presets.cs) описывает наборы доменов и программ, которые обновляются из [sites.json](../presets/sites.json). |
| VPN и защита | [VpnSubscription.cs](../app/VpnSubscription.cs) ведёт подписки, [Launcher.SubscriptionReview.cs](../app/Launcher.SubscriptionReview.cs) проверяет массовое удаление серверов. [Launcher.VpnPolicy.cs](../app/Launcher.VpnPolicy.cs) хранит черновик маршрутов. [VpnFirewall.cs](../app/VpnFirewall.cs) задаёт правила Windows Filtering Platform (WFP) через `fwpuclnt.dll`. |
| Главная и движение | [Состояния](../app/Launcher.HomeVisuals.cs) связывают действия с текущим статусом и настройками анимации. [Робот](../app/Launcher.Mascot.cs) и [волны](../app/Launcher.HomeWaves.cs) нарисованы средствами WPF. Два слоя волн используют один тактовый генератор с пределом 30 кадров/с. [Графики](../app/Launcher.HomeTraffic.cs) читают локальные счётчики адаптеров вне потока интерфейса и используют уже собираемую статистику VPN. |
| Статус и маршруты | [Launcher.Vpn.cs](../app/Launcher.Vpn.cs) вычисляет статус и доступные действия для окна и трея. [Launcher.ConnectionTools.cs](../app/Launcher.ConnectionTools.cs) объясняет правила и сравнивает домен с черновиком локально. |
| Обновления | [Launcher.Updates.cs](../app/Launcher.Updates.cs) сначала загружает сведения о версиях. Перед установкой проверяет занятость, пробные режимы и актуальность запроса. [Launcher.cs](../app/Launcher.cs) запускает таймеры до проверки обновлений и отдельно обрабатывает ошибки завершения компонентов. |

## Что нужно для сборки

На 64-разрядной Windows 10 или 11 используйте Windows PowerShell 5.1 и .NET Framework 4.8. [Сценарий сборки](../build.ps1) вызывает `%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe` напрямую, компилирует C# для AnyCPU и создаёт значок через `System.Drawing`. Visual Studio и `dotnet build` не требуются.

Сценарий берёт все файлы `app\*.cs` с диска, включая новые файлы, ещё не добавленные в Git. При переносе рабочей версии на другую машину сохраните полный набор исходников.

При отсутствии `obj\zxing.dll` сценарий скачивает **ZXing.Net 0.16.11** из NuGet, проверяет SHA-256 пакета и извлекает DLL для `net48`. Уже имеющуюся DLL он использует без повторной проверки. Библиотека нужна для [чтения QR-кодов](../app/Qr.cs). Она входит в EXE вместе с помощником, тремя файлами XAML и флагами стран.

## Сборка и проверка основной версии 4.4.0

Выполните команды по очереди из корня репозитория в PowerShell. Если команда завершилась ошибкой, остановитесь, чтобы случайно не проверить старые файлы в `dist`.

```powershell
powershell.exe -NoProfile -File .\build.ps1
powershell.exe -NoProfile -File .\tests\run.ps1 -Exe .\dist\ZapretLauncher.exe -Setup .\dist\ZapretLauncherSetup.exe
powershell.exe -NoProfile -STA -File .\tests\ui.ps1 -Exe .\dist\ZapretLauncher.exe -RequireDesktop
```

В `dist\` появятся `ZapretLauncher.exe` и `ZapretLauncherSetup.exe`. В версии продукта основной сборки указан номер `4.4.0`. Стандартная папка установки — `C:\ZapretLauncher`, ярлык — `Zapret Launcher`. Установка поверх основной версии сохраняет её настройки. Настройки тестовой версии находятся отдельно.

Для промежуточных файлов используются `obj\stable` и `obj\test`. В общий кэш `obj\zxing.dll` попадает полностью извлечённая библиотека. Ключ `-InstallerOnly` пересобирает установщик с готовым лаунчером. Перед упаковкой сценарий сверяет версию продукта с каналом сборки. Тесты сравнивают встроенный EXE с проверяемым файлом по SHA-256.

Для записи демонстрации задайте `ZL_SCREENSHOTS` с путём к отдельной папке и `ZL_HOME_MOTION=1` перед запуском `tests/ui.ps1`. Сценарий дополнительно сохранит серии PNG с обычным режимом, проверкой сайтов, ожиданием IP, паузой и восстановлением. Включение записи увеличивает длительность теста. Для сборки приложения FFmpeg не требуется.

Для сравнения нагрузки на той же сцене запустите `powershell.exe -NoProfile -STA -File .\tests\home-performance.ps1 -Seconds 12`. Нужны рабочий стол и разрешённые эффекты Windows. Данные записываются в `obj/perf44/results.json`. Измерения относятся к процессу с демонстрационным окном.

[Проверка обновления](../tests/upgrade-43-to-44.ps1) запускается только в Windows PowerShell на одноразовых машинах GitHub Actions с правами администратора. Укажите два пути к установщикам в `-BeforeSetup` и `-AfterSetup`, а также исходную версию в `-BeforeVersion`. Каждому переходу нужна отдельная чистая машина.

## Отдельная тестовая сборка

Передайте пути явно. По умолчанию тесты ищут обычную сборку, а `run.ps1` даже при заданном `-Exe` ожидает установщик без суффикса.

```powershell
powershell.exe -NoProfile -File .\build.ps1 -TestBuild
$exe = '.\dist\4.4.0-test\ZapretLauncher.exe'
$setup = '.\dist\4.4.0-test\ZapretLauncherSetup-4.4.0-test.exe'
powershell.exe -NoProfile -File .\tests\run.ps1 -Exe $exe -Setup $setup
powershell.exe -NoProfile -STA -File .\tests\ui.ps1 -Exe $exe -RequireDesktop
```

- [run.ps1](../tests/run.ps1) загружает копии сборок через .NET Reflection. Он проверяет импорт, профили, откат и совместимость установщика. Загрузки имитирует [DownloadProbe](../tests/DownloadProbe.cs), а для проверки сбоев запускается [тестовый процесс](../tests/FakeVpnCore.cs) без VPN-адаптера.
- [ui.ps1](../tests/ui.ps1) открывает копию окна в режиме `ZAPRETLAUNCHER_DEMO=1`. Проверяет навигацию, редактор профилей, таблицу серверов и масштаб. Нужен интерактивный рабочий стол. Сообщение `SKIP` при коде выхода 0 означает пропуск. Успешная проверка заканчивается строкой `OK: … checks passed`.

[Обёртка](../tests/isolated.ps1) запускает каждый набор в отдельном процессе Windows PowerShell. Каждый запуск получает собственный каталог `%TEMP%\zl-tests-<GUID>`, который удаляется после выхода дочернего процесса. Если в пути есть символ `#`, обёртка использует `obj\testruns`, чтобы .NET Framework мог загрузить копию EXE. Логику и окно можно проверять параллельно. Ключ `-RequireDesktop` делает пропуск окна ошибкой. [Сборка по тегу выпуска](../.github/workflows/release.yml) включает его автоматически.

## Что меняется при установке и запуске

[Установщик Windows Forms](../installer/Setup.cs) содержит лаунчер как ресурс. При первой установке тестового канала он предлагает `C:\ZapretLauncher-Test`, создаёт запись удаления `ZapretLauncherTest` и по выбору пользователя ярлыки. [Установщик](../installer/app.manifest) и [лаунчер](../app/app.manifest) запрашивают права администратора. [Помощник](../helper/app.manifest) наследует права вызвавшего процесса.

**Границы изоляции.** У каналов разные [имена задач](../app/Core.cs), адаптеры и идентификаторы правил WFP. [Помощник панели задач](DEVELOPMENT.md#helper) собирается с тем же флагом канала, что и лаунчер. Общий [мьютекс](../app/App.cs) по-прежнему запрещает одновременный запуск двух рабочих экземпляров.

**Локальная история.** [Журнал серверов](../app/Launcher.ServerHistory.cs) в `vpn-history.json` хранит за 30 местных календарных дней число запросов и ответов, суммы задержек, число успешных загрузок и сумму скоростей. Идентификатор совпадает с [идентификатором профиля](../app/Vpn.AppProfiles.cs) и вычисляется из ключа без подписи после `#`. Одинаковые ключи в разных подписках и сетях имеют общую статистику. Очередь операций с файлом выполняется вне потока WPF. При удалении последней копии узла журнал очищает его записи.

[При обычном запуске](../app/Launcher.cs) лаунчер загружает недостающий [zapret от Flowseal](../app/Zapret.cs) с `winws` или `winws2` и драйвером WinDivert. Для [Telegram Desktop](../app/Telegram.cs) используется `tg-ws-proxy`. [VPN](../app/Vpn.cs) использует sing-box, для XHTTP дополнительно нужен Xray. Для профилей [AmneziaWG](../app/AmneziaWG.cs) нужен отдельный клиент. Эти компоненты загружаются во время работы и в установщик не входят.

## Проверки с реальной сетью

Эти сценарии меняют состояние Windows и требуют прав администратора. Запускайте их отдельно от локальных тестов.

| Сценарий | Среда и назначение |
| --- | --- |
| [flowseal-live.ps1](../tests/flowseal-live.ps1) | Выделенная виртуальная машина (ВМ), архивы Flowseal 1.10.4 и 2.0.0, тестовый HTTPS-адрес. Проверяет запуск, обновление, перезапуск и откат. |
| [wfp-tunnel.ps1](../tests/wfp-tunnel.ps1) | Отдельная ВМ, sing-box и TCP-порт на другом подконтрольном компьютере. Проверяет блокировку при обрыве и восстановлении туннеля. В сценарии указано имя `ZapretVPN`, а у тестового канала — `ZapretVPN-Test`. |
| [wfp-reboot.ps1](../tests/wfp-reboot.ps1) | Одноразовая ВМ с отключённым автозапуском лаунчера. Проверяет действие правил после перезагрузки до старта приложения. |
| [wfp-hosted.ps1](../tests/wfp-hosted.ps1) | Только одноразовая среда Windows на стороне GitHub. Проверяет маршруты IPv4 и IPv6, обрыв и замену адаптера. |
