using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace ZapretLauncher
{
    internal static class ConnectionInsights
    {
        internal static int Median(IEnumerable<int> values)
        {
            var sorted = values.OrderBy(x => x).ToArray();
            return sorted.Length == 0 ? -1 : (sorted[sorted.Length / 2] + sorted[(sorted.Length - 1) / 2]) / 2;
        }

        // Разрыв разделяет серии. Через него не считаем скачок задержки.
        internal static int[] Jumps(IList<int> values)
        {
            var changes = new List<int>();
            for (int i = 1; i < values.Count; i++)
                if (values[i] >= 0 && values[i - 1] >= 0) changes.Add(Math.Abs(values[i] - values[i - 1]));
            return changes.ToArray();
        }

        internal static bool MatchesApp(string query, string path, string name)
        {
            if (string.IsNullOrWhiteSpace(query)) return false;
            if (Routes.IsAppPath(query)) return string.Equals(query, path, StringComparison.OrdinalIgnoreCase);
            string exe = Path.GetFileName(string.IsNullOrEmpty(path) ? name : path);
            return string.Equals(exe, query, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Path.GetFileNameWithoutExtension(exe), query, StringComparison.OrdinalIgnoreCase);
        }
    }

    partial class Launcher
    {
        CancellationTokenSource qualityRun;
        string adviceSite;
        bool adviceTunnel;

        void ToggleQuality()
        {
            if (qualityRun != null) { qualityRun.Cancel(); return; }
            if (!vpnRunning || VpnSwitching || CurrentServer == null || busy || DemoMode)
            {
                Text("VpnQualityInfo").Visibility = Visibility.Visible;
                Text("VpnQualityInfo").Text = T("Сначала подключитесь к серверу VPN.");
                return;
            }
            Task sampling = MeasureQuality();
        }

        async Task MeasureQuality()
        {
            var label = Text("VpnQualityInfo");
            var button = E<Button>("BtnVpnQuality");
            button.Content = T("Остановить");
            label.Visibility = Visibility.Visible;
            qualityRun = new CancellationTokenSource();
            var token = qualityRun.Token;
            var start = Stopwatch.StartNew();
            var readings = new List<int>();
            string session = vpnActive;
            string target = AwgDirect ? "TLS · 1.1.1.1:443" : "HTTPS · " + new Uri(Vpn.TestUrl).Host;
            int revision = vpnAppliedRevision;
            string stopped = T("Проверка остановлена");
            try
            {
                while (start.Elapsed.TotalSeconds < 60 && !token.IsCancellationRequested)
                {
                    if (quitting || exiting || session != vpnActive || !vpnRunning || revision != vpnAppliedRevision || VpnSwitching) break;
                    label.Text = T("Проверка через туннель") + " · " + (int)start.Elapsed.TotalSeconds + " / 60 " + T("с") + " · " + target + " · " + QualitySummary(readings);
                    int ms = await Vpn.QualityProbe();
                    if (token.IsCancellationRequested || quitting || exiting || session != vpnActive || revision != vpnAppliedRevision || VpnSwitching || !vpnRunning) break;
                    readings.Add(ms);
                    int remaining = 60000 - (int)start.ElapsedMilliseconds;
                    if (remaining > 0) await Task.Delay(Math.Min(2500, remaining), token);
                }
                if (quitting || exiting) return;
                if (session != vpnActive || !vpnRunning || revision != vpnAppliedRevision || VpnSwitching)
                    stopped = T("Подключение изменилось");
                label.Text = (start.Elapsed.TotalSeconds >= 60 && !token.IsCancellationRequested && session == vpnActive &&
                    vpnRunning && revision == vpnAppliedRevision && !VpnSwitching ? T("Итог за минуту") : stopped) + " · " + target + " · " + QualitySummary(readings);
            }
            catch (OperationCanceledException) { label.Text = stopped + " · " + target + " · " + QualitySummary(readings); }
            catch (Exception) { label.Text = T("Ошибка проверки туннеля"); }
            finally
            {
                qualityRun.Dispose();
                qualityRun = null;
                button.Content = T("Качество за минуту");
            }
        }

        static string QualitySummary(IList<int> readings)
        {
            int[] replies = readings.Where(x => x >= 0).ToArray();
            var jumps = ConnectionInsights.Jumps(readings);
            string unit = " " + T("мс");
            return T("Ответы") + ": " + replies.Length + "/" + readings.Count +
                (replies.Length == 0 ? "" : " · " + T("Медиана") + ": " + ConnectionInsights.Median(replies) + unit) +
                (jumps.Length == 0 ? "" : " · " + T("Скачки") + ": " + ConnectionInsights.Median(jumps) + unit + " · " + T("Максимум") + ": " + jumps.Max() + unit) +
                (readings.Count == 0 ? "" : " · " + T("Без ответа") + ": " + ((readings.Count - replies.Length) * 100.0 / readings.Count).ToString("0.#") + "%");
        }

        string homeRoutesKey;

        void HomeRoutes(string[] paused, bool redraw)
        {
            var expander = E<Expander>("HomeAppRoutes");
            var profiles = ActiveAppProfiles();
            var effective = EffectiveVpnApps(cfg.VpnApps, vpnTrialPath, vpnTrialUntil, DateTime.UtcNow, cfg.VpnMode);
            var apps = paused.Concat(profiles.Select(p => p.App))
                .Concat(cfg.VpnKillSwitch ? cfg.VpnProtectedApps : Enumerable.Empty<string>())
                .Concat(effective).Where(p => !string.IsNullOrWhiteSpace(p))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            expander.Visibility = apps.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            Text("HomeOverviewLabel").Visibility = apps.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            Text("HomeAppCount").Text = apps.Count + (paused.Length == 0 ? "" : " · " + T("На паузе") + " " + paused.Length);
            if (!expander.IsExpanded || apps.Count == 0)
            {
                ClearRouteMotion();
                E<StackPanel>("HomeAppList").Children.Clear();
                homeRoutesKey = null;
                return;
            }
            bool blocked = VpnProtectionBlocking;
            bool verified = VpnState().Verified;
            var key = vpnRouteRevision + "|" + ProfileNetwork + "|" + blocked + "|" + paused.Length + "|" + verified + "|" + string.Join("|", apps.Take(6));
            if (!redraw && key == homeRoutesKey) return;
            homeRoutesKey = key;
            var panel = E<StackPanel>("HomeAppList");
            ClearRouteMotion();
            panel.Children.Clear();
            foreach (string app in apps.Take(6))
            {
                bool held = paused.Contains(app, StringComparer.OrdinalIgnoreCase);
                bool protectedApp = cfg.VpnKillSwitch && cfg.VpnProtectedApps.Contains(app, StringComparer.OrdinalIgnoreCase);
                bool viaVpn = true;
                bool missing = protectedApp && !File.Exists(app);
                bool applied = !protectedApp || VpnFirewall.CoversApps(new[] { app });
                string route = held ? T(blocked ? "На паузе до подключения VPN" : "На паузе до подтверждения IP")
                    : missing ? T("Файл перемещён или отсутствует")
                    : !applied ? T("Защита не применена")
                    : Same(vpnTrialPath, app) ? T("Временный маршрут через VPN")
                    : PlannedApp(app, cfg.VpnMode, effective, cfg.VpnKillSwitch, cfg.VpnProtectedApps, out viaVpn);
                panel.Children.Add(RouteRow(app, route, held, verified && applied && !held && !missing && viaVpn));
            }
            UpdateRouteMotion();
        }

        void HomeAdvice(List<SiteResult> results)
        {
            var failed = results == null ? null : results.FirstOrDefault(r => !r.Available);
            var last = results == null || results.Count == 0 ? DateTime.MinValue : results.Max(r => r.CheckedAt);
            adviceTunnel = vpnHealthIssue != null && !vpnHealthChecking;
            adviceSite = failed == null || siteChecking ? null : failed.Name;
            string[] paused = VpnFirewall.PausedApps(vpnRunning);
            HomeRoutes(paused, false);
            var targets = siteChecking ? VisibleSites().ToArray() : null;
            string detail = paused.Length > 0 ?
                T(VpnProtectionBlocking ? "На паузе до подключения VPN" : "На паузе до подтверждения IP") +
                    " · " + string.Join(", ", paused.Take(2).Select(Path.GetFileName)) + (paused.Length > 2 ? " +" + (paused.Length - 2) : "") :
                adviceTunnel ? T(vpnHealthIssue) :
                siteChecking ? string.Join(" · ", targets.Take(3)) + (targets.Length > 3 ? "  +" + (targets.Length - 3) : "") :
                last == DateTime.MinValue ? T("Сайты ещё не проверялись.") :
                T("Проверка") + " " + last.ToLocalTime().ToString("HH:mm") + " · " + (failed == null ?
                T("Ответили все сайты") + " (" + results.Count + ")" : failed.Ok ? failed.Name + " · HTTP " + failed.StatusCode :
                T("Нет ответа") + ": " + failed.Name);
            Text("HomeAdvice").Text = detail;
            E<Button>("BtnHomeAdvice").Content = T(paused.Length > 0 ? "Почему на паузе?" : adviceTunnel ? "Проверить VPN" :
                adviceSite == null ? "Проверить сайты" : "Разобраться");
            E<Button>("BtnHomeAdvice").IsEnabled = !busy && (!siteChecking || paused.Length > 0 || adviceTunnel);
            UpdateRestoreButton();
        }

        async Task OpenHomeAdvice()
        {
            if (busy || quitting || exiting) return;
            var paused = VpnFirewall.PausedApps(vpnRunning);
            if (paused.Length > 0) { ShowAppTrace(paused[0]); return; }
            if (adviceTunnel)
            {
                E<RadioButton>("NavVpn").IsChecked = true;
                E<FrameworkElement>("VpnHealthPanel").BringIntoView();
                return;
            }
            if (adviceSite != null)
            {
                string app = adviceSite.IndexOf("discord", StringComparison.OrdinalIgnoreCase) >= 0 ? "Discord.exe" :
                    adviceSite.IndexOf("steam", StringComparison.OrdinalIgnoreCase) >= 0 ? "steamwebhelper.exe" : null;
                if (app != null) { ShowAppTrace(app); return; }
                await DiagnoseUi();
            }
            else await SiteCheck(false);
        }

        static bool Same(string a, string b) { return string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }

        static bool AppListed(IEnumerable<string> rules, string path)
        {
            return rules.Any(rule => Same(rule, path) || Same(rule, Path.GetFileName(path)));
        }

        static bool DirectConflict(VpnAppProfile profile, IEnumerable<string> apps, bool enabled, IEnumerable<string> protectedApps)
        {
            return profile != null && profile.Server == VpnAppProfile.Direct && (AppListed(apps, profile.App) ||
                (enabled && protectedApps.Contains(profile.App, StringComparer.OrdinalIgnoreCase)));
        }

        string PlannedApp(string path, string mode, IEnumerable<string> apps)
        {
            return PlannedApp(path, mode, apps, cfg.VpnKillSwitch, cfg.VpnProtectedApps);
        }

        string PlannedApp(string path, string mode, IEnumerable<string> apps, bool enabled, IEnumerable<string> protectedApps)
        {
            bool viaVpn;
            return PlannedApp(path, mode, apps, enabled, protectedApps, out viaVpn);
        }

        string PlannedApp(string path, string mode, IEnumerable<string> apps, bool enabled, IEnumerable<string> protectedApps, out bool viaVpn)
        {
            viaVpn = false;
            var profile = ActiveAppProfiles().FirstOrDefault(p => Same(p.App, path));
            if (profile != null)
            {
                if (profile.Server == VpnAppProfile.Direct) return T("Профиль: напрямую");
                var pin = ProfileServers().FirstOrDefault(s => VpnAppProfile.ServerId(s.Link) == profile.Server);
                viaVpn = pin != null;
                return pin == null ? T("Профиль недоступен: блокировка") : T("Профиль") + " · " + ServerTitle(pin);
            }
            viaVpn = true;
            if (enabled && protectedApps.Contains(path, StringComparer.OrdinalIgnoreCase))
                return T("Через VPN с защитой");
            if (mode == "all") return T("Через VPN") + " · " + T("Весь трафик");
            if (AppListed(apps, path)) return T("Через VPN") + " · " + T("Правило программы");
            viaVpn = false;
            return mode == "ru" ? T("Зависит от страны сайта") : T("Напрямую, кроме сайтов из списка VPN");
        }

        void ShowAppTrace(string selected)
        {
            var panel = new StackPanel { Width = 530 };
            var dialog = Dialog.Host(window, T("Диагностика приложения"), panel);
            panel.Children.Add(AppProfileText(T("Диагностика приложения"), true));
            var query = new TextBox { MinHeight = 32, Text = selected ?? "" };
            query.SetResourceReference(FrameworkElement.StyleProperty, "InputBox");
            panel.Children.Add(AppProfileText(T("Введите имя программы или выберите файл. Откройте в программе сайт или повторите вход.")));
            panel.Children.Add(query);
            var actions = new WrapPanel();
            var pick = AppProfileButton("Выбрать .exe");
            var refresh = AppProfileButton("Проверить", true);
            var close = AppProfileButton("Закрыть");
            actions.Children.Add(pick); actions.Children.Add(refresh); actions.Children.Add(close);
            panel.Children.Add(actions);
            var output = AppProfileText("");
            panel.Children.Add(new ScrollViewer { Content = output, MaxHeight = 300, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            close.Click += delegate { dialog.Close(); };
            pick.Click += delegate
            {
                var dlg = new Microsoft.Win32.OpenFileDialog { Filter = "Программы (*.exe)|*.exe", CheckFileExists = true };
                if (dlg.ShowDialog(dialog) == true) { query.Text = dlg.FileName; refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); }
            };
            refresh.Click += async delegate
            {
                string value = query.Text.Trim().Trim('"');
                if (value.Length == 0 || !refresh.IsEnabled) return;
                refresh.IsEnabled = false;
                try
                {
                    int generation = vpnHealthGeneration;
                    var live = vpnRunning && !AwgDirect && !VpnSwitching && !DemoMode ? await Vpn.Connections() : null;
                    if (!dialog.IsVisible || generation != vpnHealthGeneration || value != query.Text.Trim().Trim('"')) return;
                    output.Text = DescribeApplication(value, live);
                }
                catch (Exception) { output.Text = T("Не удалось прочитать состояние программы."); }
                finally { refresh.IsEnabled = true; }
            };
            if (!string.IsNullOrEmpty(selected)) dialog.Loaded += delegate { refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); };
            dialog.ShowDialog();
        }

        string DescribeApplication(string query, List<Vpn.Connection> live)
        {
            var connections = (live ?? new List<Vpn.Connection>()).Where(c => ConnectionInsights.MatchesApp(query, c.ProcessPath, c.Process)).ToList();
            var lines = new List<string>();
            string path = Routes.IsAppPath(query) ? query : connections.Select(c => c.ProcessPath).FirstOrDefault(Routes.IsAppPath);
            bool ambiguous = !Routes.IsAppPath(query) && connections.Select(c => c.ProcessPath).Where(Routes.IsAppPath).Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any();
            if (ambiguous) lines.Add(T("Есть несколько копий. Выберите конкретный файл .exe."));
            else
            {
                string app = path ?? (query.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? query : query + ".exe");
                lines.Add(T("Правило") + " · " + PlannedApp(app, cfg.VpnMode,
                    EffectiveVpnApps(cfg.VpnApps, vpnTrialPath, vpnTrialUntil, DateTime.UtcNow, cfg.VpnMode)));
                if (path != null)
                {
                    lines.Add(path);
                    lines.Add(T("Защита при обрыве") + " · " + T(!VpnFirewall.CoversApps(new[] { path }) ? "Защита не применена" :
                        VpnFirewall.HeldForIp(path) ? "Ожидается подтверждение IP" :
                        VpnProtectionBlocking ? "Трафик приостановлен" : "Защищена"));
                    if (!File.Exists(path)) lines.Add(T("Файл перемещён или отсутствует"));
                    if (cfg.PendingVpnRoutes != null) lines.Add(T("После применения") + " · " + PlannedApp(path, RouteEditMode, RouteEditApps));
                }
                else lines.Add(T("Чтобы проверить профиль и защиту, укажите полный путь к .exe."));
            }
            lines.Add(!vpnRunning ? T("VPN выключен") : VpnSwitching ? T("VPN переподключается…") :
                live == null ? T("Журнал соединений недоступен.") : connections.Count == 0 ? T("Нет активных соединений. Запустите программу и повторите проверку.") :
                T("Активные соединения") + " · " + connections.Count);
            if (string.Equals(Path.GetFileNameWithoutExtension(query), "Discord", StringComparison.OrdinalIgnoreCase))
            {
                var udp = connections.Where(c => c.Protocol == "UDP").ToList();
                lines.Add(udp.Count == 0 ? T("Голосовая связь не проверена. В журнале нет UDP-соединений Discord.") :
                    "UDP · " + string.Join(", ", udp.Select(c => ConnectionRouteLabel(c.Route)).Distinct()) +
                    "\n" + T("Маршрут UDP виден. Для оценки потерь используйте статистику звонка Discord."));
            }
            foreach (var group in connections.GroupBy(c => new { c.Route, c.Rule, c.Protocol }).Take(12))
            {
                string rule = string.IsNullOrWhiteSpace(group.Key.Rule) || group.Key.Rule == "final" ? T("Правило по умолчанию") : group.Key.Rule;
                string protocol = string.IsNullOrEmpty(group.Key.Protocol) ? "" : group.Key.Protocol + " · ";
                lines.Add(protocol + ConnectionRouteLabel(group.Key.Route) + " ×" + group.Count() + " · " + rule + "\n" +
                    string.Join(", ", group.Select(c => c.Host).Where(h => !string.IsNullOrEmpty(h)).Distinct().Take(5)));
            }
            return string.Join("\n\n", lines);
        }

        IEnumerable<string> PreviewAppChanges(string mode, List<string> apps, bool protect, List<string> paths, bool unchanged)
        {
            var active = ActiveAppProfiles();
            var all = cfg.VpnApps.Concat(apps).Concat(active.Select(p => p.App)).Concat(cfg.VpnProtectedApps)
                .Concat(paths).Distinct(StringComparer.OrdinalIgnoreCase);
            foreach (var app in all)
            {
                string before = PlannedApp(app, cfg.VpnMode, cfg.VpnApps);
                string after = PlannedApp(app, mode, apps, protect, paths);
                if (unchanged || before != after) yield return app + " · " + (before == after ? after : before + " → " + after);
                var pin = active.FirstOrDefault(p => Same(p.App, app));
                if (DirectConflict(pin, apps, protect, paths))
                    yield return Path.GetFileName(app) + " · " + T("Профиль задаёт прямой выход. Проверьте конфликт правил.");
                if (Routes.IsAppPath(app) && apps.Contains(Path.GetFileName(app), StringComparer.OrdinalIgnoreCase))
                    yield return Path.GetFileName(app) + " · " + T("Совпали правила для имени и полного пути.");
            }
        }

        void PreviewRoutes()
        {
            var lines = new List<string> { T("Режим") + " · " + T(VpnInfo.ModeName(RouteEditMode)) };
            lines.AddRange(PreviewAppChanges(RouteEditMode, RouteEditApps, cfg.VpnKillSwitch, cfg.VpnProtectedApps, true));
            foreach (var host in cfg.VpnDomains.Union(RouteEditDomains, StringComparer.OrdinalIgnoreCase))
            {
                string oldRoute = DomainPlan(host, cfg.VpnMode, cfg.VpnDomains);
                string newRoute = DomainPlan(host, RouteEditMode, RouteEditDomains);
                lines.Add(host + " · " + (oldRoute == newRoute ? oldRoute : oldRoute + " → " + newRoute));
            }
            lines.Add(T("Локальная сеть идёт напрямую. Профили приложений имеют приоритет. Защита при обрыве сохраняется."));
            var panel = new StackPanel { Width = 510 };
            var hostWindow = Dialog.Host(window, T("Предпросмотр маршрутов"), panel);
            panel.Children.Add(AppProfileText(T("Предпросмотр маршрутов"), true));
            panel.Children.Add(AppProfileText(T("Введите домен или ссылку. Проверка выполняется без подключения к сайту.")));
            var input = new TextBox { Name = "RoutePreviewInput", MaxLength = 2048 };
            System.Windows.Automation.AutomationProperties.SetName(input, T("Домен или ссылка"));
            AddProfileField(panel, input);
            var result = AppProfileText("");
            result.Name = "RoutePreviewResult";
            result.Visibility = Visibility.Collapsed;
            panel.Children.Add(result);
            input.TextChanged += delegate
            {
                string value = input.Text.Trim();
                result.Visibility = value.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
                string host = PreviewHost(value);
                result.Text = host == null ? T("Проверьте адрес сайта.") :
                    T("Сейчас") + " · " + DomainRule(host, cfg.VpnMode, cfg.VpnDomains) +
                    (cfg.PendingVpnRoutes == null ? "" : "\n" + T("После применения") + " · " + DomainRule(host, RouteEditMode, RouteEditDomains));
            };
            hostWindow.Loaded += delegate { input.Focus(); };
            panel.Children.Add(new ScrollViewer { Content = AppProfileText(string.Join("\n\n", lines)), MaxHeight = 244, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            var close = AppProfileButton("Закрыть");
            close.Click += delegate { hostWindow.Close(); };
            var actions = new WrapPanel();
            var rules = AppProfileButton("К правилам программ");
            rules.Click += delegate
            {
                hostWindow.Close();
                E<RadioButton>("VpnKindApps").IsChecked = true;
                RefreshVpnUi();
                E<FrameworkElement>("VpnKindApps").BringIntoView();
            };
            var profiles = AppProfileButton("Профили приложений");
            profiles.Click += delegate { hostWindow.Close(); ShowVpnAppProfiles(); };
            if (RouteEditMode != "all") actions.Children.Add(rules);
            actions.Children.Add(profiles);
            actions.Children.Add(close);
            panel.Children.Add(actions);
            hostWindow.ShowDialog();
        }

        internal static string PreviewHost(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            string address = value.Trim();
            Uri uri;
            bool scheme = System.Text.RegularExpressions.Regex.IsMatch(address, @"^[a-zA-Z][a-zA-Z0-9+.-]*://");
            if (!Uri.TryCreate(scheme ? address : "https://" + address, UriKind.Absolute, out uri) ||
                (uri.Scheme != "https" && uri.Scheme != "http") || uri.UserInfo.Length != 0 ||
                uri.HostNameType != UriHostNameType.Dns) return null;
            return Zapret.ValidateDomain(uri.Host.ToLowerInvariant());
        }

        static bool MatchesDomain(string host, string rule)
        {
            return Same(host, rule) || host.EndsWith("." + rule, StringComparison.OrdinalIgnoreCase);
        }

        internal static string DomainRule(string host, string mode, IEnumerable<string> domains)
        {
            string rule = mode == "all" ? T("Весь трафик") :
                domains.Where(d => MatchesDomain(host, d)).OrderByDescending(d => d.Length).FirstOrDefault();
            return DomainPlan(host, mode, domains) + (rule == null ? "" : " · " + rule);
        }

        internal static string DomainPlan(string host, string mode, IEnumerable<string> domains)
        {
            if (mode == "all" || domains.Any(d => MatchesDomain(host, d))) return T("Через VPN");
            if (mode == "ru" && Vpn.RuSuffixes.Any(d => host.EndsWith(d, StringComparison.OrdinalIgnoreCase)))
                return T("напрямую") + " · " + T("Россия напрямую");
            return mode == "ru" ? T("По стране адреса") : T("Напрямую, кроме программ из списка VPN");
        }
    }
}
