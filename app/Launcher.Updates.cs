// Обновления zapret и лаунчера, откат, «Что нового», резервная копия настроек
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace ZapretLauncher
{
    partial class Launcher
    {
        // ---------- Что нового ----------
        // Коротко о главном в каждой крупной версии; показывается один раз после обновления
        static readonly Dictionary<string, string[]> WhatsNew = new Dictionary<string, string[]>
        {
            { "4.0.0", new[]
                {
                    "Встроенный VPN: вставьте ключ или подписку на странице VPN",
                    "Через VPN — только выбранные сайты и программы, остальное идёт напрямую",
                    "Пинг серверов, автовыбор самого быстрого и переход на другой, если сервер упал",
                    "Скорость и трафик через VPN — на странице VPN и на главном экране",
                    "Откат лаунчера на прошлую версию — в настройках",
                    "Новый логотип",
                } },
            { "4.0.1", new[]
                {
                    "Сайты, которые провайдер блокирует по адресу, отмечаются отдельно — одна кнопка пускает их через VPN",
                    "Сторож больше не меняет стратегию из-за таких сайтов",
                    "Кнопка «Исправить», если мешает другая программа обхода или чужой драйвер WinDivert",
                    "Журнал соединений по программам — со значками",
                    "Плавные переходы между страницами и вкладками",
                    "Новое приветствие с картинками про VPN и режимы маршрутов",
                } },
            { "4.0.2", new[]
                {
                    "Готовые наборы сайтов в доменах и маршрутах VPN: YouTube, Instagram, Spotify, ChatGPT и другие — одной кнопкой",
                    "Домены можно добавлять сразу списком: вставить несколько строк или загрузить из файла .txt",
                    "Наборы в списках — одной карточкой со значком сервиса, поиск по длинному списку",
                    "Журнал: ошибки и предупреждения выделены цветом, есть поиск, фильтр «Только важное» и кнопка «Копировать»",
                    "Если сторож сменил стратегию — её можно вернуть одной кнопкой; сайты, идущие через VPN, он больше не считает",
                    "Сторож спокойнее: из-за одного сайта ждёт около 8 минут, сначала перезапускает стратегию и не перебирает их чаще раза в полчаса",
                    "Уведомления Windows теперь показываются — в том числе с кнопками",
                } },
            { "4.0.3", new[]
                {
                    "Серверы AmneziaWG, в том числе Amnezia Premium: файл из их приложения добавляется кнопкой «Файл AmneziaWG…» на странице VPN",
                    "С AmneziaWG работает режим «Весь трафик»; «Только выбранное» и «Россия напрямую» с ним — пока экспериментально",
                    "Сторож тише: прежде чем засчитать неудачу, сразу перепроверяет сайт, а разовые сбои не пишет в журнал",
                    "Если выбрать сервер, пока VPN переподключается, выбор больше не теряется; в журнале видно, через какой сервер подключён VPN",
                } },
            { "4.0.4", new[]
                {
                    "«Не пускать мимо VPN» на вкладке «Маршруты»: если VPN упал, сайты и программы из списка не откроются напрямую, пока он не заработает",
                    "Список серверов: работающие — наверху, самые быстрые первыми; неработающие можно скрыть одной кнопкой",
                    "Кнопка «Собрать отчёт» в журнале: журналы и сведения о системе одним архивом на рабочий стол — без ключей VPN и подписки",
                } },
            { "4.0.5", new[]
                {
                    "Проверка скорости серверов VPN: Мбит/с рядом с пингом, а VPN при этом не переподключается",
                    "Сервер и режим VPN — прямо из меню значка в трее",
                    "Напоминание, что подписка VPN или её трафик скоро закончатся",
                    "Экспорт и импорт маршрутов VPN: перенесите список сайтов и программ на другой компьютер",
                    "Готовые наборы сайтов обновляются сами: новые домены сервисов приходят без обновления лаунчера",
                    "«Сообщить о проблеме» в журнале: отчёт и готовая заявка на GitHub",
                } },
            { "4.0.6", new[]
                {
                    "Папку лаунчера теперь может менять только администратор — подменить лаунчер или стратегию без прав администратора нельзя",
                    "Настройки сохраняются надёжнее: сбой питания не сотрёт ключи VPN, а повреждённый файл можно восстановить из копии",
                    "Удаление стирает только файлы лаунчера, а не всю папку",
                    "Подписка добавляется, даже если в ней есть сервер, который лаунчер не поддерживает",
                    "Защищённый DNS не трогает адаптеры, где DNS прописан вручную",
                    "Обновлённые наборы сайтов применяются сразу",
                } },
            { "4.0.7", new[]
                {
                    "Папка лаунчера защищена полностью: её владельцем теперь тоже становятся администраторы",
                    "Меню на значке в панели задач работает, даже если лаунчер запущен от другой учётной записи",
                    "В журнале видно, сколько серверов подписки пропущено и почему",
                } },
            { "4.4.0", new[]
                {
                    "Главная с живым фоном и роботом, который реагирует на обрыв VPN",
                    "Отдельные графики общей скорости сети и скорости VPN",
                    "Правила приложений на главной и индикация паузы трафика",
                    "Быстрая смена акцента и отключение анимаций",
                } },
            { "4.3.0", new[]
                {
                    "Статус VPN и подтверждение снятия защиты при отключении",
                    "Маршруты приложений и причины паузы на главной",
                    "Выбор сервера по отклику или измеренной скорости",
                    "Проверка правил сайта без подключения к нему",
                    "Фоновая проверка версий без блокировки управления",
                } },
            { "4.2.0", new[]
                {
                    "Профили подключения и настройка блоков главной страницы",
                    "Пробное переключение на две минуты с возвратом настроек",
                    "Блокировка программ до проверки внешнего IP и защита подписок от массового удаления серверов",
                    "Свои имена серверов и история отклика и скорости за 7 и 30 дней",
                    "Диагностика ошибок сайтов и маршрута UDP для Discord"
                } },
            { "4.1.5", new[]
                {
                    "Задержка серверов появляется в открытом списке, результаты проверки видны рядом с кнопками",
                } },
            { "4.1.4", new[]
                {
                    "Стратегии Flowseal 2.0 запускаются без отдельного окна консоли",
                } },
            { "4.1.3", new[]
                {
                    "Поддержка Flowseal 2.0.0 и откат к предыдущему ядру zapret",
                } },
            { "4.1.2", new[]
                {
                    "Профили приложений закрепляют VPN-сервер и проверяют внешний IP",
                    "Проверка Steam сравнивает маршруты и сохраняет выбранный для текущей сети",
                    "Журнал соединений показывает маршрут и правило",
                    "Подключение и проверка серверов используют одну загрузку ядра VPN",
                    "Старые профили Wi-Fi нужно привязать к текущей сети",
                } },
            { "4.1.1", new[]
                {
                    "Единое исправление соединения: проверка, исправление и повторная проверка с отменой и откатом",
                    "Упрощённая главная: ручные инструменты собраны в раскрывающемся разделе",
                    "Защита VPN средствами Windows сохраняется при сбое и переподключении; пока VPN недоступен, интернет блокируется",
                    "Исправлены безопасность импорта, сохранение настроек, обновление zapret, DNS и импорт VMess",
                } },
            { "4.1.0", new[]
                {
                    "Новый вид: на главной сразу видно всё — обход, сайты, стратегии, VPN и последние сутки",
                    "Кнопка «Почему не работает?» на главной находит причину и исправляет её одним нажатием",
                    "Подбор стратегии — теперь «гонка»: видно, какая стратегия открывает больше сайтов",
                    "Темы «Ночь», «Океан» и «Закат» и своя картинка на фоне окна",
                    "Перетащите в окно ярлык программы или ссылку — она добавится в обход или VPN",
                    "Подписки в формате Clash и JSON (sing-box, Xray) тоже подходят",
                    "На главной живёт робот-помощник: по его лицу видно, как дела у обхода",
                } },
        };

        bool whatsNewPending;

        void ShowWhatsNew()
        {
            whatsNewPending = false;
            string[] items;
            string key = WhatsNew.Keys.FirstOrDefault(v => v == Consts.Version) ?? WhatsNew.Keys.Where(v => !Util.TestNewer(v, Consts.Version)).OrderByDescending(v => new Version(v)).FirstOrDefault();
            if (key != null && WhatsNew.TryGetValue(key, out items) && Util.TestNewer(key, cfg.LastSeenVersion))
                Dialog.Show(window, T("Лаунчер обновлён до версии") + " " + Consts.Version + "\n\n" + string.Join("\n", items.Select(i => "•  " + T(i))),
                    T("Что нового"), MessageBoxButton.OK, MessageBoxImage.Information);
            cfg.LastSeenVersion = Consts.Version;
            cfg.Save();
        }

        // ---------- Откат лаунчера ----------
        // Прошлая версия — из локальной копии (сохраняется при самообновлении) или предыдущий релиз с GitHub
        async Task RollbackLauncherUi()
        {
            if (AppVersion.IsTest) { Ask("Стабильные обновления недоступны в тестовой сборке."); return; }
            Release remote = null;
            string target = SelfUpdate.PreviousLocal();
            if (target == null)
            {
                await RunBusy(async () => { remote = await SelfUpdate.PreviousRemote(cfg.LauncherRepo); }, "Проверка…");
                if (remote == null) { Ask("Не нашёл версию лаунчера старше текущей ни локально, ни на GitHub."); return; }
                target = remote.Version;
            }
            bool switchEngine = Zapret.NeedsLegacyEngine(target, Paths.Zapret);
            if (switchEngine && !Zapret.HasLegacyBackup)
            {
                Ask("Для отката лаунчера нужна резервная копия zapret с ядром winws.exe.");
                return;
            }
            if (Ask(T("Вернуть лаунчер версии") + " " + target + " " + T("вместо") + " " + Consts.Version + "?\n\n" +
                    T("Перед этим настройки сохранятся в резервную копию: старая версия может не знать новых настроек.") + "\n" +
                    T("Автообновление выключится, иначе лаунчер сам обновится обратно. Включите его, когда захотите.") + "\n" +
                    T(switchEngine ? "Сначала будет восстановлено предыдущее ядро zapret. VPN выключится." : "Обход продолжит работать, VPN выключится."),
                    MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            bool done = false;
            await RunBusy(async () =>
            {
                string backup = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(SettingsBackup.AutoFile), "before-rollback-" + Consts.Version + ".zlbackup");
                string preparedVersion = await SelfUpdate.PrepareRollback(remote);
                cfg.Save();
                SettingsBackup.Save(backup);
                if (Zapret.NeedsLegacyEngine(preparedVersion, Paths.Zapret))
                {
                    if (!Zapret.HasLegacyBackup) throw new InvalidOperationException(T("Для отката лаунчера нужна резервная копия zapret с ядром winws.exe."));
                    await Zapret.Rollback(cfg, s => StartBypass(true));
                }

                bool vpnWasOn = cfg.VpnOn;
                bool autoUpdate = cfg.AutoUpdate;
                bool vpnStopAttempted = false;
                Exception rollbackError = null;
                try
                {
                    if (vpnWasOn && VpnFirewall.Enabled) ApplyVpnFirewall(cfg.VpnKillSwitch);
                    vpnStopAttempted = true;
                    await Vpn.Stop();
                    cfg.AutoUpdate = false;
                    cfg.VpnOn = false;
                    cfg.Save();
                    SelfUpdate.CommitRollback(preparedVersion);
                }
                catch (Exception e) { rollbackError = e; }
                if (rollbackError != null)
                {
                    cfg.AutoUpdate = autoUpdate;
                    cfg.VpnOn = vpnWasOn;
                    if (vpnStopAttempted && vpnWasOn)
                    {
                        try { await StartVpnOrLock(); }
                        catch (Exception recoveryError) { throw new AggregateException(rollbackError, recoveryError); }
                    }
                    cfg.Save();
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(rollbackError).Throw();
                }
                try { await Task.Run(() => VpnFirewall.Clear()); }
                catch (Exception e) { Log.Write("VPN: " + e.Message); }
                Log.Write("Перед откатом настройки сохранены в " + backup);
                done = true;
            }, "Откат…");
            if (done) Restart();   // откат прошёл — запускаем прошлую версию
        }

        // ---------- Резервная копия настроек ----------
        bool backupReady;
        void AutoBackup() { if (backupReady) SettingsBackup.Auto(); }

        bool OfferAutoRestore()
        {
            string created = SettingsBackup.Describe(SettingsBackup.AutoFile);
            if (created == null) return false;
            if (Ask(T("Найдены настройки от прошлой установки лаунчера") + " (" + created + "): " +
                    T("стратегия, домены, избранное, профили сетей.") + "\n\n" + T("Восстановить их?"),
                    MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return false;
            try { SettingsBackup.Restore(SettingsBackup.AutoFile); }
            catch (Exception e) { Ask(e.Message, MessageBoxButton.OK, MessageBoxImage.Error); return false; }
            Restart(false);
            return true;
        }

        void BackupSave()
        {
            Microsoft.Win32.SaveFileDialog dlg = new Microsoft.Win32.SaveFileDialog
            {
                Title = T("Сохранить настройки в файл"), FileName = "ZapretLauncher-" + DateTime.Now.ToString("yyyy-MM-dd") + ".zlbackup",
                Filter = T("Резервная копия Zapret Launcher") + " (*.zlbackup)|*.zlbackup", DefaultExt = ".zlbackup",
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
            };
            if (dlg.ShowDialog(window) != true) return;
            if (Ask(T("В копию войдут ключи VPN и ссылки подписок. Сохранить файл?"),
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            try
            {
                cfg.Save();
                SettingsBackup.Save(dlg.FileName);
                Log.Write("Настройки сохранены в " + dlg.FileName);
                Ask("Настройки сохранены. После переустановки откройте этот файл через «Восстановить настройки из файла».");
            }
            catch (Exception e) { Ask(T("Не удалось сохранить: ") + e.Message, MessageBoxButton.OK, MessageBoxImage.Error); }
        }

        void BackupRestore()
        {
            Microsoft.Win32.OpenFileDialog dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = T("Восстановить настройки из файла"),
                Filter = T("Резервная копия Zapret Launcher") + " (*.zlbackup;*.json)|*.zlbackup;*.json",
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
            };
            if (dlg.ShowDialog(window) != true) return;
            string created = SettingsBackup.Describe(dlg.FileName);
            if (created == null) { Ask("Это не файл резервной копии Zapret Launcher", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            if (Ask(T("Заменить текущие настройки копией от") + " " + created + "?\n" + T("Лаунчер перезапустится, обход продолжит работать"),
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            try { SettingsBackup.Restore(dlg.FileName); }
            catch (Exception e) { Ask(T("Не удалось восстановить: ") + e.Message, MessageBoxButton.OK, MessageBoxImage.Error); return; }
            Restart(false);
        }

        // ---------- Обновления ----------
        Task InstallZapretUi() { return RunBusy(() => InstallZapret(System.Threading.CancellationToken.None), "Обновление…"); }

        async Task InstallZapret(System.Threading.CancellationToken cancellation)
        {
            if (latest == null) latest = await Util.LatestRelease(Consts.ZapretRepo, n => n.EndsWith(".zip"), cancellation);
            await Zapret.Install(latest, cfg, s => StartBypass(true), cancellation);
            UpdateStrategyList();
            UpdateTitle();
        }

        async Task StopVpnForCoreUpdate()
        {
            if (VpnFirewall.Enabled) ApplyVpnFirewall(cfg.VpnKillSwitch);
            await Vpn.Stop();
            vpnRunning = false;
        }

        // Получение метаданных ничего не устанавливает и не захватывает busy.
        sealed class UpdateCatalog
        {
            public string Presets, Repository, TelegramHosts;
            public Release Bypass, SingBox, Xray, Amnezia, Proxy, Launcher;
        }

        int updateGeneration;
        bool scanningUpdates;

        bool CanApplyUpdates()
        {
            return !busy && !quitting && !exiting && !picking && !applyingPreset && !vpnConfirming &&
                !vpnPinging && !vpnSpeedTesting && subscriptionDownloads.Count == 0 &&
                vpnTrialPath == null && cfg.TrialBackup == null && !VpnSwitching;
        }

        async Task<Release> ReadRelease(int generation, string name, Func<Task<Release>> read)
        {
            if (generation != updateGeneration || quitting || exiting) return null;
            try { return await read(); }
            catch (Exception e) { Log.Write(name + ": не удалось проверить обновление: " + e.Message); return null; }
        }

        async Task<UpdateCatalog> ReadCatalog(int generation, bool auto)
        {
            var data = new UpdateCatalog { Repository = cfg.LauncherRepo };
            try { data.Presets = await Util.GetString(SitePresets.Url + "?t=" + DateTime.Now.Ticks, 10); }
            catch (Exception e) { Log.Write("Готовые наборы: не удалось скачать: " + e.Message); }
            if (generation != updateGeneration || quitting || exiting) return null;
            data.Bypass = await ReadRelease(generation, "zapret", () => Util.LatestRelease(Consts.ZapretRepo, n => n.EndsWith(".zip")));
            if (Vpn.Version != null) data.SingBox = await ReadRelease(generation, "sing-box", Vpn.Latest);
            if (auto && cfg.AutoUpdate && Vpn.XrayVersion != null) data.Xray = await ReadRelease(generation, "Xray", Vpn.XrayLatest);
            if (Awg.Version != null) data.Amnezia = await ReadRelease(generation, "AmneziaWG", Awg.Latest);
            if (cfg.Telegram && generation == updateGeneration && !quitting && !exiting)
            {
                try { data.TelegramHosts = await Util.GetString(Consts.HostsUrl + "?t=" + DateTime.Now.Ticks, 10); }
                catch (Exception e) { Log.Write("Не удалось скачать адреса Telegram: " + e.Message); }
                if (Telegram.ProxyVersion != null) data.Proxy = await ReadRelease(generation, "Telegram", Telegram.LatestProxy);
            }
            if (!AppVersion.IsTest) data.Launcher = await ReadRelease(generation, "Launcher", () => SelfUpdate.Latest(data.Repository));
            return generation == updateGeneration && !quitting && !exiting ? data : null;
        }

        async Task CheckUpdates()
        {
            var data = await ReadCatalog(++updateGeneration, false);
            if (data != null) await ApplyCatalog(data, false);
        }

        async Task ApplyBypassRelease(Release release, bool allowAuto)
        {
            latest = release;
            lastCheck = DateTime.Now;
            string local = Zapret.LocalVersion;
            if (Util.TestNewer(latest.Version, local))
            {
                bool skipped = allowAuto && cfg.SkipVersion == latest.Version;
                if (allowAuto && cfg.AutoUpdate && !skipped)
                {
                    Log.Write("Доступна новая версия zapret: " + latest.Version + " (установлена: " + local + ")");
                    // запоминаем, сколько сайтов открывалось до обновления, — после него сравним
                    okBeforeUpdate = Zapret.Running && siteResults != null ? siteResults.Count(r => r.Ok) : (int?)null;
                    await Zapret.Install(latest, cfg, s => StartBypass(true));
                    UpdateStrategyList();
                    UpdateTitle();
                    Notify("zapret обновлён до версии " + latest.Version);
                    if (okBeforeUpdate.HasValue && Zapret.Running) { updatedFrom = local; siteCheckDue = DateTime.Now.AddSeconds(15); }
                }
                else if (!skipped)
                    Notify("Доступна новая версия zapret: " + latest.Version, new[] { "Обновить", "update" });
            }
            else if (!allowAuto) Log.Write("zapret: установлена последняя версия (" + local + ")");
        }

        async Task ApplyCatalog(UpdateCatalog data, bool allowAuto)
        {
            bool quiet = allowAuto;
            if (data.Presets != null) await UpdateSitePresets(quiet, data.Presets);
            if (quitting || exiting) return;
            if (data.Bypass != null) await ApplyBypassRelease(data.Bypass, allowAuto);
            if (quitting || exiting) return;
            if (allowAuto && cfg.AutoUpdate) await AutoUpdateIpset();
            if (quitting || exiting) return;

            // ядро VPN — только если оно уже установлено (то есть VPN хоть раз включали)
            string sbLocal = Vpn.Version;
            if (sbLocal != null && data.SingBox != null)
            {
                try
                {
                    Release sb = data.SingBox;
                    if (Util.TestNewer(sb.Version, sbLocal) && allowAuto && cfg.AutoUpdate)
                    {
                        bool wasOn = vpnRunning && !AwgDirect;   // туннелю AmneziaWG «весь трафик» обновление sing-box не мешает
                        await Vpn.Install(sb, wasOn ? (Func<Task>)StopVpnForCoreUpdate : null, wasOn ? (Func<Task>)(() => StartVpn(true)) : null);
                        Log.Write("Ядро VPN обновлено до версии " + sb.Version);
                    }
                    else if (!quiet) Log.Write("Ядро VPN: установлена версия " + sbLocal + (Util.TestNewer(sb.Version, sbLocal) ? ", доступна " + sb.Version : " (последняя)"));
                }
                catch (Exception e) { Log.Write("Ядро VPN: не удалось проверить или применить обновление: " + e.Message); }
            }
            // Xray — только если уже скачан (был сервер с транспортом xhttp)
            if (quitting || exiting) return;
            string xrLocal = Vpn.XrayVersion;
            if (xrLocal != null && data.Xray != null && allowAuto && cfg.AutoUpdate)
            {
                try
                {
                    Release xr = data.Xray;
                    if (Util.TestNewer(xr.Version.TrimStart('v'), xrLocal))
                    {
                        bool wasOn = vpnRunning && CurrentServer != null && Vpn.NeedsXray(CurrentServer.Link);
                        await Vpn.InstallXray(xr, wasOn ? (Func<Task>)StopVpnForCoreUpdate : null, wasOn ? (Func<Task>)(() => StartVpn(true)) : null);
                    }
                }
                catch (Exception e) { Log.Write("Ядро Xray: не удалось обновить: " + e.Message); }
            }
            // AmneziaWG — только если уже скачан (был сервер AmneziaWG). Пока туннель работает, его файлы заняты:
            // VPN на время обновления выключается и сразу включается снова
            if (quitting || exiting) return;
            string awgLocal = Awg.Version;
            if (awgLocal != null && data.Amnezia != null)
            {
                try
                {
                    Release awg = data.Amnezia;
                    if (Util.TestNewer(awg.Version, awgLocal) && allowAuto && cfg.AutoUpdate)
                    {
                        bool wasOn = vpnRunning && CurrentServer != null && Awg.IsAwg(CurrentServer.Link);
                        await Awg.Install(awg, wasOn ? (Func<Task>)StopVpnForCoreUpdate : null, wasOn ? (Func<Task>)(() => StartVpn(true)) : null);
                        Log.Write("Ядро AmneziaWG обновлено до версии " + awg.Version);
                    }
                    else if (!quiet) Log.Write("Ядро AmneziaWG: установлена версия " + awgLocal + (Util.TestNewer(awg.Version, awgLocal) ? ", доступна " + awg.Version : " (последняя)"));
                }
                catch (Exception e) { Log.Write("Ядро AmneziaWG: не удалось обновить: " + e.Message); }
            }

            if (quitting || exiting) return;
            if (cfg.Telegram)
            {
                try
                {
                    if (data.TelegramHosts != null)
                    {
                        Telegram.UpdateHostsCache(data.TelegramHosts);
                        Telegram.SetHosts(true);
                    }
                }
                catch (Exception e) { Log.Write("Не удалось обновить адреса Telegram: " + e.Message); }
                string tgLocal = Telegram.ProxyVersion;
                if (tgLocal != null && data.Proxy != null)
                {
                    try
                    {
                        Release tg = data.Proxy;
                        if (Util.TestNewer(tg.Version, tgLocal))
                        {
                            if (allowAuto && cfg.AutoUpdate) { await Telegram.InstallProxy(tg); Notify("tg-ws-proxy обновлён до версии " + tg.Version); }
                            else Notify("Доступна новая версия tg-ws-proxy: " + tg.Version);
                        }
                        else if (!quiet) Log.Write("tg-ws-proxy: установлена последняя версия (" + tgLocal + ")");
                    }
                    catch (Exception e) { Log.Write("tg-ws-proxy: не удалось проверить обновления: " + e.Message); }
                }
            }

            if (!quitting && !exiting && data.Launcher != null && cfg.LauncherRepo == data.Repository)
                await CheckLauncherUpdate(quiet, allowAuto && cfg.AutoUpdate, data.Launcher);
        }

        // Готовые наборы сайтов из репозитория (SitePresets.Parse — что в файле и как он проверяется). Если в набор, который у пользователя
        // включён, добавили домены или программы, они дописываются в его списки: в «Обходить» (тогда обход перезапускается) и в маршруты VPN
        async Task UpdateSitePresets(bool quiet, string text)
        {
            string cached = null;
            try { if (File.Exists(SitePresets.Cache)) cached = File.ReadAllText(SitePresets.Cache, System.Text.Encoding.UTF8); } catch { }
            if (text == cached && SitePresets.Updated != null) { if (!quiet) Log.Write("Готовые наборы: без изменений"); return; }
            string error;
            SitePresets.PresetFile f = SitePresets.Parse(text, out error);
            if (f == null) { Log.Write("Готовые наборы: файл из репозитория не подошёл — " + error); return; }
            if (f.Skipped.Count > 0) Log.Write("Готовые наборы: пропущены наборы с ошибками — " + string.Join(", ", f.Skipped));

            SitePreset[] old = SitePresets.All;
            SitePresets.Use(f);
            try { File.WriteAllText(SitePresets.Cache, text, new System.Text.UTF8Encoding(false)); } catch (Exception e) { Log.Write("Готовые наборы: не удалось сохранить: " + e.Message); }

            bool restart = false;
            if (Zapret.LocalVersion != null)
            {
                List<string> general = Zapret.UserDomains("general");
                List<string> add = SitePresets.Additions(old.Where(p => !p.VpnOnly), f.Sets, general, general, false);
                if (add.Count > 0)
                {
                    Zapret.SaveUserDomains("general", general.Concat(add));
                    Log.Write("Готовые наборы обновлены — добавлено в «Обходить»: " + string.Join(", ", add));
                    restart = true;
                }
            }
            List<string> vpnDomains = SitePresets.Additions(old, f.Sets, RouteEditDomains, RouteEditDomains, false);
            List<string> vpnApps = SitePresets.Additions(old, f.Sets, RouteEditDomains, RouteEditApps, true);
            if (vpnDomains.Count + vpnApps.Count > 0)
            {
                RouteEditDomains.AddRange(vpnDomains);
                RouteEditApps.AddRange(vpnApps);
                Log.Write("Готовые наборы обновлены — добавлено в маршруты VPN: " + string.Join(", ", vpnDomains.Concat(vpnApps)));
            }
            if (!restart && vpnDomains.Count + vpnApps.Count == 0) Log.Write("Готовые наборы сайтов обновлены" + (f.Updated != null ? " (" + f.Updated + ")" : ""));
            UpdateDomainUi();
            RefreshVpnUi();
            AutoBackup();
            if (restart) await RestartIfRunning();
            if (vpnDomains.Count + vpnApps.Count > 0) await SaveRouteEdit();
        }

        // Список IP-адресов для IPSet — раз в неделю вместе с проверкой обновлений. Если он изменился и используется,
        // обход перезапускается, чтобы winws перечитал список
        async Task AutoUpdateIpset()
        {
            string mode = Zapret.IpsetMode(Paths.Zapret);
            DateTime last;
            if (mode == null || (DateTime.TryParse(cfg.IpsetUpdated, out last) && (DateTime.Now - last).TotalDays < 7)) return;
            string file = Paths.InZapret(@"lists\ipset-all.txt");
            string target = mode == "loaded" ? file : file + ".backup";
            string before = File.Exists(target) ? File.ReadAllText(target) : "";
            try { await Zapret.UpdateIpsetList(); }
            catch (Exception e) { Log.Write("IPSet: не удалось обновить список: " + e.Message); return; }
            cfg.IpsetUpdated = DateTime.Now.ToString("yyyy-MM-dd");
            cfg.Save();
            bool changed = File.Exists(target) && File.ReadAllText(target) != before;
            if (changed && mode == "loaded" && Zapret.Running && !pausedByVpn) await StartBypass(false);
        }

        async Task CheckLauncherUpdate(bool quiet, bool install, Release release)
        {
            if (AppVersion.IsTest) return;
            try
            {
                launcherLatest = release;
                if (!Util.TestNewer(launcherLatest.Version, Consts.Version))
                {
                    if (!quiet) Log.Write("Лаунчер: установлена последняя версия (" + Consts.Version + ")");
                    return;
                }
                if (!install) { Notify("Доступна новая версия лаунчера: " + launcherLatest.Version, new[] { "Обновить лаунчер", "launcher-update" }); return; }
                await SelfUpdate.Apply(launcherLatest);
                if (!quitting && !exiting) Restart();
            }
            catch (Exception e) { Log.Write("Лаунчер: не удалось применить обновление: " + e.Message); }
        }

        Task UpdateLauncherUi(bool ask)
        {
            return RunBusy(async () =>
            {
                if (AppVersion.IsTest) { Ask("Стабильные обновления недоступны в тестовой сборке."); return; }
                updateGeneration++;
                launcherLatest = await SelfUpdate.Latest(cfg.LauncherRepo);
                if (!Util.TestNewer(launcherLatest.Version, Consts.Version))
                {
                    Dialog.Show(window, T("Установлена последняя версия лаунчера") + " (" + Consts.Version + ").");
                    return;
                }
                if (ask && Dialog.Show(window, T("Доступна версия") + " " + launcherLatest.Version + ". " + T("Обновить лаунчер сейчас? Обход продолжит работать."),
                    "Zapret Launcher", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
                await SelfUpdate.Apply(launcherLatest);
                if (!quitting && !exiting) Restart();
            }, "Проверка…");
        }

        // Если пользователь начал другую операцию, отложим установку до следующей проверки.
        async Task<bool> BackgroundUpdate()
        {
            if (scanningUpdates || !CanApplyUpdates()) return false;
            scanningUpdates = true;
            try
            {
                var data = await ReadCatalog(++updateGeneration, true);
                if (data == null || !CanApplyUpdates()) return false;
                busy = true;
                try { await ApplyCatalog(data, true); return data.Bypass != null; }
                finally
                {
                    busy = false;
                    if (!quitting && !exiting) { UpdateUi(); RunPendingRestarts(); }
                }
            }
            catch (Exception e) { Log.Write("Не удалось проверить обновления: " + e.Message); return false; }
            finally { scanningUpdates = false; }
        }

        void Restart(bool saveSettings = true)
        {
            if (saveSettings) { SaveWindowSize(); AutoBackup(); }
            Process.Start(Paths.Exe, (window.IsVisible ? "" : "--autostart ") + "--restarted");
            Exit(false);
        }
    }
}
