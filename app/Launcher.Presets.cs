using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.IO;

namespace ZapretLauncher
{
    // У обычной пробы сохраняется весь профиль. Быстрый возврат меняет только выбранные части.
    [Flags]
    public enum ConnectionParts { FullPreset = 0, Strategy = 1, Vpn = 2 }

    public sealed class ConnectionPreset
    {
        public string Name { get; set; }
        public string Strategy { get; set; }
        public string Server { get; set; }
        public string Source { get; set; }
        public VpnRouteDraft Routes { get; set; }
        public bool Protect { get; set; }
        public List<string> Protected { get; set; }
        public bool Automatic { get; set; }
        public VpnRouteDraft Draft { get; set; }
        public ConnectionParts RestoreOnly { get; set; }

        internal static ConnectionPreset Capture(Config c, string name)
        {
            var server = c.VpnServers.ElementAtOrDefault(c.VpnSelected);
            return new ConnectionPreset {
                Name = name, Strategy = c.Strategy, Routes = VpnRouteDraft.Copy(c),
                Server = server == null ? null : VpnAppProfile.ServerId(server.Link),
                Source = server == null ? null : server.SubscriptionId,
                Automatic = c.VpnAutoBest, Protect = c.VpnKillSwitch, Protected = c.VpnProtectedApps.ToList()
            };
        }

        internal bool Valid()
        {
            return (RestoreOnly & ~(ConnectionParts.Strategy | ConnectionParts.Vpn)) == 0 &&
                ((RestoreOnly & ConnectionParts.Vpn) == 0 || !string.IsNullOrEmpty(Server)) &&
                !string.IsNullOrEmpty(Strategy) && Zapret.SafeStrategyName(Strategy) && Routes != null && Routes.Valid() &&
                Protected != null && Protected.Count <= VpnFirewall.MaxApps && Protected.All(ZapretLauncher.Routes.IsAppPath) &&
                (Draft == null || Draft.Valid());
        }

        internal VpnServer Resolve(Config c)
        {
            if (string.IsNullOrEmpty(Server)) return null;
            var candidates = c.VpnServers.Where(s => s.SubscriptionId == Source && VpnAppProfile.ServerId(s.Link) == Server).ToList();
            return candidates.FirstOrDefault(s => !s.MissingFromSubscription) ?? candidates.FirstOrDefault();
        }

        internal bool PermitsServer(Config c, VpnServer server)
        {
            if (server == null) return Server == null;
            return !server.MissingFromSubscription &&
                (!(Automatic || c.VpnAutoBest) || c.VpnAutoFallback || ServerList.Allowed(c, server));
        }

        internal bool IsCurrent(Config c)
        {
            var selected = c.VpnServers.ElementAtOrDefault(c.VpnSelected);
            var ignore = StringComparer.OrdinalIgnoreCase;
            return Strategy == c.Strategy && Automatic == c.VpnAutoBest && Protect == c.VpnKillSwitch &&
                Source == (selected == null ? null : selected.SubscriptionId) &&
                Server == (selected == null ? null : VpnAppProfile.ServerId(selected.Link)) &&
                Routes.Mode == c.VpnMode && Routes.Apps.SequenceEqual(c.VpnApps, ignore) &&
                Routes.Domains.SequenceEqual(c.VpnDomains, ignore) && Protected.SequenceEqual(c.VpnProtectedApps, ignore);
        }

        internal void Apply(Config c)
        {
            var server = Resolve(c);
            if (Server != null && server == null) throw new InvalidOperationException("Сервер профиля недоступен.");
            if (RestoreOnly != ConnectionParts.FullPreset)
            {
                if ((RestoreOnly & ConnectionParts.Strategy) != 0) c.Strategy = Strategy;
                if ((RestoreOnly & ConnectionParts.Vpn) != 0)
                {
                    c.VpnSelected = c.VpnServers.IndexOf(server);
                    Routes.Apply(c);
                }
                return;
            }
            if (server != null) c.VpnSelected = c.VpnServers.IndexOf(server);
            c.Strategy = Strategy;
            c.SelectedPreset = Name;
            c.VpnAutoBest = Automatic;
            c.VpnKillSwitch = Protect;
            c.VpnProtectedApps = Protected.ToList();
            c.PendingVpnRoutes = Draft;
            Routes.Apply(c);
        }
    }

    partial class Launcher
    {
        bool applyingPreset;

        bool RecoverPendingPreset()
        {
            if (cfg.TrialBackup == null) return true;
            try
            {
                if (cfg.RecoverTrial()) return true;
                var point = cfg.TrialBackup;
                if (point.Valid())
                {
                    var available = cfg.VpnServers.Where(s => !s.MissingFromSubscription &&
                        point.PermitsServer(cfg, s)).ToList();
                    if (available.Count > 0)
                    {
                        var panel = new StackPanel { Width = 430 };
                        var dialog = Dialog.Host(window, T("Восстановление профиля"), panel);
                        panel.Children.Add(AppProfileText(T("Сервер прежнего профиля исчез. Выберите замену для возврата настроек.")));
                        var picker = new ComboBox { ItemsSource = available.Select((s, i) => (i + 1) + " · " + ServerTitle(s)).ToList(), MinHeight = 32 };
                        AddProfileField(panel, picker);
                        var restore = AppProfileButton("Восстановить", true);
                        restore.IsEnabled = false;
                        picker.SelectionChanged += delegate { restore.IsEnabled = picker.SelectedIndex >= 0; };
                        restore.Click += delegate { dialog.DialogResult = true; };
                        var skip = AppProfileButton("Отмена");
                        skip.Click += delegate { dialog.Close(); };
                        panel.Children.Add(restore);
                        panel.Children.Add(skip);
                        if (dialog.ShowDialog() == true)
                        {
                            var server = available[picker.SelectedIndex];
                            point.Source = server.SubscriptionId;
                            point.Server = VpnAppProfile.ServerId(server.Link);
                            return cfg.RecoverTrial();
                        }
                    }
                }
                if (Ask("Не удалось восстановить профиль. Удалить точку возврата и оставить текущие настройки? При отказе лаунчер закроется.",
                    MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return false;
                cfg.TrialBackup = null;
                cfg.Save();
                return true;
            }
            catch (Exception error) { Ask(Report.SanitizeVpn(error.Message, cfg)); return false; }
        }
        readonly string[] homeBlocks = { "HomeSitesBlock", "HomeEventBlock", "HomeStrategiesBlock", "HomeHistoryBlock", "HomeAdvanced" };

        void BindPresets()
        {
            ClickSync("BtnHomeLayout", EditHomeLayout);
            ClickSync("BtnPresets", ShowPresets);
            Click("BtnTryDraft", TryDraft);
            ApplyHomeLayout();
        }

        void ApplyHomeLayout()
        {
            for (int i = 0; i < homeBlocks.Length; i++)
                E<FrameworkElement>(homeBlocks[i]).Visibility = (cfg.HiddenHomeSections & (1 << i)) == 0 ? Visibility.Visible : Visibility.Collapsed;
            bool left = (cfg.HiddenHomeSections & 4) == 0, right = (cfg.HiddenHomeSections & 8) == 0;
            var row = E<Grid>("HomeRow3");
            row.ColumnDefinitions[0].Width = new GridLength(left ? 1 : 0, GridUnitType.Star);
            row.ColumnDefinitions[1].Width = new GridLength(right ? 1 : 0, GridUnitType.Star);
            E<Grid>("HomeStrategiesBlock").Margin = new Thickness(0, 0, right ? 14 : 0, 0);
            if (!picking) row.Visibility = left || right ? Visibility.Visible : Visibility.Collapsed;
            RefreshPresetTitle();
        }

        void RefreshPresetTitle()
        {
            var selected = cfg.ConnectionPresets.FirstOrDefault(p => Same(p.Name, cfg.SelectedPreset));
            string suffix = selected != null && !selected.IsCurrent(cfg) ? " · " + T("Изменён") : "";
            E<Button>("BtnPresets").Content = selected == null ? T("Профили") : T("Профиль") + " · " + selected.Name + suffix;
            E<Button>("BtnPresets").MaxWidth = 210;
            E<Button>("BtnPresets").ToolTip = selected == null ? null : selected.Name + suffix;
        }

        void EditHomeLayout()
        {
            var panel = new StackPanel { Width = 360 };
            var dialog = Dialog.Host(window, T("Вид главной"), panel);
            panel.Children.Add(AppProfileText(T("Показывать на главной"), true));
            var names = new[] { "Доступность сайтов", "Последнее событие", "Стратегии", "Последние сутки", "Расширенные инструменты" };
            int hidden = cfg.HiddenHomeSections;
            for (int i = 0; i < names.Length; i++)
            {
                int bit = 1 << i;
                var box = new CheckBox { Content = T(names[i]), IsChecked = (hidden & bit) == 0, Margin = new Thickness(0, 6, 0, 6) };
                box.Click += delegate { hidden ^= bit; };
                panel.Children.Add(box);
            }
            var save = AppProfileButton("Сохранить", true);
            save.Click += delegate { cfg.HiddenHomeSections = hidden; cfg.Save(); ApplyHomeLayout(); dialog.Close(); };
            var cancel = AppProfileButton("Отмена");
            cancel.Click += delegate { dialog.Close(); };
            var actions = new WrapPanel();
            actions.Children.Add(save);
            actions.Children.Add(cancel);
            panel.Children.Add(actions);
            dialog.ShowDialog();
        }

        async void ShowPresets()
        {
            if (busy || applyingPreset) return;
            var panel = new StackPanel { Width = 512 };
            var dialog = Dialog.Host(window, T("Профили подключения"), panel);
            panel.Name = "PresetEditor";
            panel.Children.Add(AppProfileText(T("Профили подключения"), true));
            var names = new[] { "Игры", "Работа", "Стрим", "Свой" }.Concat(cfg.ConnectionPresets.Select(p => p.Name))
                .Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var select = new ComboBox { ItemsSource = names, MinHeight = 32 };
            select.Name = "PresetPicker";
            AddProfileField(panel, select);
            var custom = new TextBox { MaxLength = 28, MinHeight = 32 };
            custom.SetResourceReference(FrameworkElement.StyleProperty, "InputBox");
            AddProfileField(panel, custom);
            var summary = AppProfileText("");
            panel.Children.Add(new ScrollViewer { Content = summary, MaxHeight = 250, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            var actions = new WrapPanel();
            var save = AppProfileButton("Запомнить текущие");
            save.Name = "SavePreset";
            var apply = AppProfileButton("Применить", true);
            var test = AppProfileButton("Проба на 2 минуты");
            var remove = AppProfileButton("Удалить");
            var close = AppProfileButton("Закрыть");
            ConnectionPreset chosen = null, next = null;
            Action refresh = delegate
            {
                string name = (string)select.SelectedItem;
                chosen = cfg.ConnectionPresets.FirstOrDefault(p => Same(p.Name, name));
                custom.Visibility = name == "Свой" ? Visibility.Visible : Visibility.Collapsed;
                summary.Text = chosen == null ? T("Настройте подключение и сохраните его здесь. Для своего профиля укажите название.") : DescribePreset(chosen);
                apply.IsEnabled = test.IsEnabled = remove.IsEnabled = chosen != null;
            };
            select.SelectionChanged += delegate { refresh(); };
            select.SelectedIndex = Math.Max(0, names.FindIndex(item => Same(item, cfg.SelectedPreset)));
            save.Click += delegate
            {
                string name = (string)select.SelectedItem == "Свой" ? custom.Text.Trim() : (string)select.SelectedItem;
                if (string.IsNullOrWhiteSpace(name) || name == "Свой" || name.Any(char.IsControl)) return;
                var old = cfg.ConnectionPresets.FirstOrDefault(p => Same(p.Name, name));
                if (old != null && Ask("Заменить сохранённый профиль?", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
                var snapshot = ConnectionPreset.Capture(cfg, name);
                if (!snapshot.Valid()) { Ask("Проверьте стратегию и пути защищённых программ."); return; }
                cfg.ConnectionPresets.Remove(old);
                cfg.ConnectionPresets.Add(snapshot);
                cfg.SelectedPreset = name;
                cfg.Save();
                ApplyHomeLayout();
                dialog.Close();
            };
            remove.Click += delegate
            {
                if (chosen == null || Ask("Удалить профиль подключения?", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
                cfg.ConnectionPresets.Remove(chosen);
                if (Same(cfg.SelectedPreset, chosen.Name)) cfg.SelectedPreset = null;
                cfg.Save();
                ApplyHomeLayout();
                dialog.Close();
            };
            bool trial = false;
            test.Click += delegate { next = chosen; trial = true; dialog.Close(); };
            apply.Click += delegate { next = chosen; dialog.Close(); };
            close.Click += delegate { dialog.Close(); };
            foreach (var b in new[] { apply, test, save, remove, close }) actions.Children.Add(b);
            panel.Children.Add(actions);
            dialog.ShowDialog();
            if (next != null) await BeginPreset(next, trial);
        }

        string DescribePreset(ConnectionPreset next)
        {
            var server = next.Resolve(cfg);
            var lines = new List<string> {
                T("Стратегия") + " · " + T(Zapret.Title(next.Strategy)),
                "VPN · " + (server == null ? T("Сервер не выбран") : ServerTitle(server)) + " · " + T(VpnInfo.ModeName(next.Routes.Mode)),
                T("Автовыбор сервера") + " · " + T(next.Automatic ? "Включён" : "Выключен"),
                T("Защита при обрыве") + " · " + (next.Protect ? next.Protected.Count.ToString() : T("Выключена")),
                T("Закреплённые маршруты приложений общие для всех профилей и имеют приоритет.")
            };
            lines.AddRange(PreviewAppChanges(next.Routes.Mode, next.Routes.Apps, next.Protect, next.Protected, false));
            foreach (string domain in cfg.VpnDomains.Union(next.Routes.Domains, StringComparer.OrdinalIgnoreCase))
            {
                string old = DomainPlan(domain, cfg.VpnMode, cfg.VpnDomains);
                string updated = DomainPlan(domain, next.Routes.Mode, next.Routes.Domains);
                if (old != updated) lines.Add(domain + " · " + old + " → " + updated);
            }
            foreach (var path in cfg.VpnProtectedApps.Union(next.Protected, StringComparer.OrdinalIgnoreCase))
            {
                bool had = cfg.VpnKillSwitch && cfg.VpnProtectedApps.Contains(path, StringComparer.OrdinalIgnoreCase);
                bool has = next.Protect && next.Protected.Contains(path, StringComparer.OrdinalIgnoreCase);
                if (had != has) lines.Add((has ? "+ " : "− ") + T("Защита при обрыве") + " · " + path);
            }
            lines.Add(cfg.VpnOn ? T("VPN переподключится.") : T("VPN выключен. Правила вступят в силу при подключении."));
            if (Zapret.Running && next.Strategy != cfg.Strategy) lines.Add(T("Обход перезапустится."));
            return string.Join("\n", lines);
        }

        Task TryDraft()
        {
            if (cfg.PendingVpnRoutes == null) return Task.FromResult(0);
            var proposed = ConnectionPreset.Capture(cfg, null);
            proposed.Routes = cfg.PendingVpnRoutes;
            return BeginPreset(proposed, true, true);
        }

        async Task BeginPreset(ConnectionPreset next, bool trial, bool draft = false)
        {
            try { await ApplyPreset(next, trial, draft); }
            catch (Exception e) { Ask(Report.SanitizeVpn(e.Message, cfg)); }
        }

        async Task ApplyPreset(ConnectionPreset next, bool trial, bool draft)
        {
            if (busy || applyingPreset || quitting || exiting || picking || vpnPinging || vpnSpeedTesting || VpnSwitching) return;
            if (cfg.TrialBackup != null)
            {
                if (Ask("Повторить восстановление прежних настроек?", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                    await RetryPresetRestore();
                return;
            }
            if (cfg.PendingVpnRoutes != null && !draft) { Ask("Сначала примените или отмените черновик маршрутов."); return; }
            if (vpnTrialPath != null || subscriptionDownloads.Count > 0) { Ask("Дождитесь окончания текущей операции VPN."); return; }
            var server = next.Resolve(cfg);
            if (!next.Valid() || (next.Server != null && (server == null || server.MissingFromSubscription)) ||
                (cfg.VpnOn && server == null)) { Ask("Проверьте сервер и настройки профиля."); return; }
            bool bypass = Zapret.Running && next.Strategy != cfg.Strategy;
            bool tunnel = cfg.VpnOn;
            if (next.Strategy != cfg.Strategy && (!File.Exists(Paths.InZapret(next.Strategy)) || Zapret.ServiceRunning))
            { Ask("Проверьте доступность стратегии и службу обхода."); return; }
            if (cfg.VpnOn && !vpnRunning) { Ask("Сначала восстановите подключение VPN."); return; }
            if (trial && !tunnel && !bypass) { Ask("Для пробы подключите VPN или запустите обход с другой стратегией."); return; }
            if (trial && tunnel && (!Vpn.Running || CurrentServer == null || CurrentServer.MissingFromSubscription)) { Ask("Сначала восстановите подключение VPN."); return; }
            if (!next.PermitsServer(cfg, server)) { Ask("Сервер исключён правилами автоматического выбора. Проверьте страну и подписку."); return; }
            if (VpnFirewall.AppScope(next.Protected.Concat(PinnedVpnPaths(cfg.VpnAppProfiles))).Length > VpnFirewall.MaxApps)
            { Ask("Слишком много защищённых программ."); return; }
            string prompt = trial ? "Проверить настройки на 2 минуты? Без подтверждения вернутся прежние настройки." : "Применить профиль?";
            if (trial && tunnel) prompt = T(prompt) + "\n" + T("Для сравнения будут проверены изменённые сайты (до 12) и контрольные сайты.");
            if (trial && !tunnel) prompt = T(prompt) + "\n" + T("Контрольные сайты проверяются до и после смены стратегии.");
            if (Ask(T(prompt) + "\n\n" + DescribePreset(next), MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            if (busy || quitting || exiting || cfg.VpnOn != tunnel || (server != null && next.Resolve(cfg) != server)) return;
            var backup = ConnectionPreset.Capture(cfg, cfg.SelectedPreset);
            backup.Draft = cfg.PendingVpnRoutes;
            if (!backup.Valid()) { Ask("Невозможно создать точку возврата."); return; }
            applyingPreset = true;
            try
            {
                await RunBusy(async delegate
                {
                    var checks = trial ? new TrialTargets(cfg, next) : null;
                    if (trial && !await CheckPresetConnection(tunnel, bypass, checks, true)) { Ask("Исходное подключение не прошло проверку."); return; }
                    if (quitting || exiting || cfg.VpnOn != tunnel || (server != null && next.Resolve(cfg) != server)) return;
                    if (trial && (tunnel && (!vpnRunning || !Vpn.Running || VpnSwitching) || bypass && !Zapret.Running)) return;
                    if (!next.PermitsServer(cfg, server)) { Ask("Проверьте сервер и настройки профиля."); return; }
                    cfg.TrialBackup = backup;
                    Exception problem = null;
                    try
                    {
                        next.Apply(cfg);
                        cfg.Save();
                        await ReloadPreset(bypass, tunnel);
                        if (!quitting && !exiting && (!trial || ConfirmTrial(tunnel, bypass, checks)))
                        {
                            ClearTrialBackup();
                            return;
                        }
                    }
                    catch (Exception error) { problem = error; }

                    backup.Apply(cfg);
                    // Снимок уже на диске. Сбой записи не должен отменять попытку вернуть оба соединения.
                    try { cfg.Save(); }
                    catch (Exception storageError) { Log.Write("VPN: " + Report.SanitizeVpn(storageError.Message, cfg)); }
                    if (quitting || exiting) return;
                    await ReloadPreset(bypass, tunnel, true);
                    Notify(T("Возвращены прежние настройки."));
                    if (problem != null) throw problem;
                }, "Применяю настройки…");
            }
            finally
            {
                applyingPreset = false;
                ApplyHomeLayout();
                UpdateStrategyList();
                RefreshVpnUi();
                UpdateUi();
            }
        }

        async Task RetryPresetRestore()
        {
            var point = cfg.TrialBackup;
            if (point == null || busy || applyingPreset || quitting || exiting) return;
            if (subscriptionDownloads.Count != 0 || vpnPinging || vpnSpeedTesting || vpnTrialPath != null ||
                (VpnSwitching && point.RestoreOnly == ConnectionParts.FullPreset))
            {
                Ask("Дождитесь окончания текущей операции VPN.");
                return;
            }
            var target = point.Resolve(cfg);
            if (!point.Valid() || !point.PermitsServer(cfg, target) || (point.Server != null && target == null))
            {
                Ask("Сервер возврата недоступен. Перезапустите лаунчер для выбора замены.");
                return;
            }
            applyingPreset = true;
            try
            {
                await RunBusy(async delegate
                {
                    point.Apply(cfg);
                    if (point.RestoreOnly != ConnectionParts.FullPreset)
                    {
                        bool tunnel = (point.RestoreOnly & ConnectionParts.Vpn) != 0 && cfg.VpnOn;
                        bool bypass = (point.RestoreOnly & ConnectionParts.Strategy) != 0 && (Zapret.Running || wantRunning);
                        await FinishConnectionRollback(tunnel ? (Func<Task>)StartRestoredVpn : null,
                            bypass ? (Func<Task>)StartRestoredBypass : null, () => VerifyRestoredConnection(tunnel, bypass));
                        return;
                    }
                    await ReloadPreset(Zapret.Running || wantRunning, cfg.VpnOn, true);
                });
            }
            finally
            {
                applyingPreset = false;
                ApplyHomeLayout();
                UpdateStrategyList();
                RefreshVpnUi();
            }
        }

        async Task ReloadPreset(bool bypass, bool tunnel, bool restoring = false)
        {
            vpnRouteRevision++;
            autoPolicyRevision++;
            var errors = new List<string>();
            if (tunnel)
            {
                try
                {
                    cfg.VpnOn = true;
                    await StartVpnOrLock(true);
                    if (!vpnRunning || VpnSwitching || !Vpn.Running) throw new InvalidOperationException(T("Не удалось подключить сервер профиля."));
                }
                catch (Exception error) { errors.Add("VPN · " + Report.SanitizeVpn(error.Message, cfg)); }
            }
            if (bypass && (restoring || errors.Count == 0))
            {
                try
                {
                    await StartBypass(true);
                    if (!Zapret.Running) throw new InvalidOperationException(T("Обход не запустился."));
                }
                catch (Exception error) { errors.Add(T("Обход") + " · " + error.Message); }
            }
            if (errors.Count != 0)
            {
                if (restoring) errors.Insert(0, T("Возврат не завершён. Повторите восстановление."));
                throw new InvalidOperationException(string.Join("\n", errors));
            }
            if (restoring) ClearTrialBackup();
        }

        void ClearTrialBackup()
        {
            var previous = cfg.TrialBackup;
            cfg.TrialBackup = null;
            try { cfg.Save(); }
            catch { cfg.TrialBackup = previous; throw; }
        }

        internal sealed class TrialTargets
        {
            public readonly List<string> Hosts;
            public readonly List<string> Apps;
            readonly HashSet<string> required = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            internal TrialTargets(Config current, ConnectionPreset next)
            {
                var ignore = StringComparer.OrdinalIgnoreCase;
                bool newExit = current.VpnSelected >= 0 && current.VpnSelected < current.VpnServers.Count &&
                    next.Resolve(current) != current.VpnServers[current.VpnSelected];
                Hosts = current.VpnDomains.Union(next.Routes.Domains, ignore)
                    .Where(host => Uri.CheckHostName(host) == UriHostNameType.Dns && host.Contains(".") &&
                    (newExit || DomainPlan(host, current.VpnMode, current.VpnDomains) != DomainPlan(host, next.Routes.Mode, next.Routes.Domains)))
                    .OrderByDescending(host => !current.VpnDomains.Contains(host, ignore))
                    .Take(12).ToList();
                Apps = current.VpnApps.Union(next.Routes.Apps, ignore).Concat(current.VpnProtectedApps).Concat(next.Protected)
                    .Where(app => newExit || current.VpnMode != next.Routes.Mode ||
                        current.VpnApps.Contains(app, ignore) != next.Routes.Apps.Contains(app, ignore) ||
                        (current.VpnKillSwitch && current.VpnProtectedApps.Contains(app, ignore)) !=
                        (next.Protect && next.Protected.Contains(app, ignore))).Distinct(ignore).ToList();
            }

            internal string LastSummary()
            {
                return T("Ответили до смены маршрута") + " · " + Hosts.Count(host => required.Contains(host)) + "/" + Hosts.Count;
            }

            internal bool Passed(IEnumerable<SiteResult> results, bool baseline)
            {
                var replies = new HashSet<string>(results.Where(r => r.Available).Select(r => r.Name), StringComparer.OrdinalIgnoreCase);
                if (!replies.Contains(Sites.Control)) return false;
                if (baseline) required.UnionWith(replies);
                return required.IsSubsetOf(replies);
            }
        }

        async Task<bool> CheckPresetConnection(bool tunnel, bool bypass, TrialTargets checks, bool baseline)
        {
            try
            {
                if (bypass && !Zapret.Running) return false;
                if (tunnel && (!vpnRunning || !Vpn.Running || VpnSwitching || await Vpn.VerifyTraffic() < 0)) return false;
                var results = await Sites.Test(false, true, 4, tunnel ? checks.Hosts : null);
                return checks.Passed(results, baseline);
            }
            catch (Exception) { return false; }
        }

        internal static bool TrialExpired(int seconds, int failures)
        {
            return seconds >= 120 || failures >= 2;
        }

        async Task<string> TrialAppRoutes(List<string> apps)
        {
            if (!vpnRunning || AwgDirect || DemoMode || VpnSwitching) return T("Нет данных о маршрутах программ.");
            try
            {
                var connections = await Vpn.Connections();
                if (connections == null) return T("Нет данных о маршрутах программ.");
                var seen = connections.Where(c => apps.Any(a => ConnectionInsights.MatchesApp(a, c.ProcessPath, c.Process)))
                    .Select(c => Path.GetFileName(string.IsNullOrEmpty(c.ProcessPath) ? c.Process : c.ProcessPath)
                        + " · " + ConnectionRouteLabel(c.Route)).Distinct().Take(6).ToArray();
                return seen.Length == 0 ? T("Нет активных соединений. Проверьте программы вручную.") : string.Join("\n", seen);
            }
            catch (Exception) { return T("Нет данных о маршрутах программ."); }
        }

        bool ConfirmTrial(bool tunnel, bool bypass, TrialTargets checks)
        {
            var panel = new StackPanel { Width = 430 };
            var dialog = Dialog.Host(window, T("Проверка подключения"), panel);
            var countdown = AppProfileText("", true);
            var result = AppProfileText(T("Проверяю подключение…"));
            CheckBox verifiedApps = null;
            if (checks.Apps.Count > 0)
            {
                verifiedApps = new CheckBox { Content = T("Проверил работу приложений"), Margin = new Thickness(0, 6, 0, 6) };
                panel.Children.Add(new ScrollViewer { MaxHeight = 110, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    Content = AppProfileText(string.Join(", ", checks.Apps.Select(Path.GetFileName).Distinct(StringComparer.OrdinalIgnoreCase))) });
                panel.Children.Add(verifiedApps);
            }
            var liveRoutes = AppProfileText("");
            if (checks.Apps.Count > 0) panel.Children.Add(liveRoutes);
            panel.Children.Add(countdown);
            panel.Children.Add(result);
            var actions = new WrapPanel();
            var keep = AppProfileButton("Оставить настройки", true);
            keep.IsEnabled = false;
            var cancel = AppProfileButton("Вернуть прежние");
            actions.Children.Add(keep);
            actions.Children.Add(cancel);
            panel.Children.Add(actions);
            if (verifiedApps != null) verifiedApps.Unchecked += delegate { keep.IsEnabled = false; };
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            int failures = 0, due = 0;
            bool checking = false, accepted = false;
            keep.Click += delegate { accepted = elapsed.Elapsed.TotalSeconds < 120 && keep.IsEnabled; dialog.Close(); };
            cancel.Click += delegate { dialog.Close(); };
            var timer = Timer(TimeSpan.FromSeconds(1), async delegate
            {
                int seconds = (int)elapsed.Elapsed.TotalSeconds;
                if (quitting || exiting || TrialExpired(seconds, failures)) { dialog.Close(); return; }
                countdown.Text = T("Возврат через") + " " + (120 - seconds) + " " + T("с");
                if (checking || seconds < due) return;
                checking = true;
                keep.IsEnabled = false;
                bool ok = await CheckPresetConnection(tunnel, bypass, checks, false);
                if (dialog.IsVisible && ok && checks.Apps.Count > 0)
                    liveRoutes.Text = await TrialAppRoutes(checks.Apps);
                if (!dialog.IsVisible) return;
                failures = ok ? 0 : failures + 1;
                due = (int)elapsed.Elapsed.TotalSeconds + 4;
                checking = false;
                keep.IsEnabled = ok && (verifiedApps == null || verifiedApps.IsChecked == true);
                result.Text = ok ? T("Контрольный запрос прошёл. Проверьте свои приложения.") : T("Нет ответа. Повторяю проверку…");
                if (tunnel && ok && checks.Hosts.Count > 0) result.Text += "\n" + checks.LastSummary();
                if (TrialExpired((int)elapsed.Elapsed.TotalSeconds, failures)) dialog.Close();
            });
            try { dialog.ShowDialog(); }
            finally { timer.Stop(); }
            return accepted && elapsed.Elapsed.TotalSeconds < 120;
        }
    }
}
