using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace ZapretLauncher
{
    // One session, up to ten completed web probes. Unsupported probes do not count as outages.
    internal sealed class ServerHistory
    {
        readonly List<bool> replies = new List<bool>(10);
        internal DateTime Stamp;
        internal int Count { get { return replies.Count; } }
        internal int Successes { get { return replies.Count(ok => ok); } }
        internal void Record(int ms)
        {
            if (ms < -1) return;
            if (Count >= 10) replies.RemoveAt(0);
            replies.Add(ms >= 0);
            Stamp = DateTime.Now;
        }

        internal static int Choose(IList<VpnServer> servers, IDictionary<string, int> ping, IDictionary<string, ServerHistory> history)
        {
            int best = ServerList.Best(servers, ping);
            if (best < 0 || ping[servers[best].Link] < 0) return best;
            int limit = ping[servers[best].Link] + 40;
            return Enumerable.Range(0, servers.Count).Where(i => !servers[i].MissingFromSubscription &&
                    ServerList.Ping(ping, servers[i]) >= 0 && ServerList.Ping(ping, servers[i]) <= limit)
                .OrderByDescending(i => {
                    ServerHistory h;
                    return history.TryGetValue(servers[i].Link, out h) && h.Count >= 3 ? (double)h.Successes / h.Count : 0.8;
                }).ThenBy(i => ping[servers[i].Link]).DefaultIfEmpty(best).First();
        }
    }

    partial class Launcher
    {
        readonly Dictionary<string, ServerHistory> vpnHistory = new Dictionary<string, ServerHistory>();
        readonly Dictionary<string, DateTime> speedChecked = new Dictionary<string, DateTime>();
        List<VpnServer> visibleScope = new List<VpnServer>();
        int serverSort = -1;
        bool sortReverse;
        System.Threading.CancellationTokenSource measurementCancel;
        bool previewPaused;

        void BindServerTable()
        {
            E<ListBox>("VpnServerList").AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((sender, args) =>
            {
                if (args.ViewportWidthChange == 0) return;
                var viewer = args.OriginalSource as ScrollViewer;
                if (viewer != null) E<Grid>("VpnColumnHeader").Margin = new Thickness(10, 2,
                    Math.Max(0, viewer.ActualWidth - viewer.ViewportWidth), 4);
            }));
            ClickSync("BtnVpnQuality", ToggleQuality);
            ClickSync("BtnAppTrace", () => ShowAppTrace(null));
            Click("BtnHomeAdvice", OpenHomeAdvice);
            var routes = E<Expander>("HomeAppRoutes");
            routes.IsExpanded = !cfg.HomeRoutesCollapsed;
            RoutedEventHandler toggle = delegate(object sender, RoutedEventArgs args)
            {
                if (args.OriginalSource != routes) return;
                cfg.HomeRoutesCollapsed = !routes.IsExpanded;
                HomeRoutes(VpnFirewall.PausedApps(vpnRunning), true);
                if (!DemoMode) cfg.Save();
            };
            routes.Expanded += toggle;
            routes.Collapsed += toggle;
            ClickSync("BtnHomeRoutes", delegate {
                OpenVpnRoutes();
                E<RadioButton>("VpnKindApps").IsChecked = true;
                RefreshVpnUi();
                E<FrameworkElement>("BtnVpnPreviewRoutes").BringIntoView();
            });
            Click("BtnRestoreConnection", RestoreConnection);
            ClickSync("BtnVpnPreviewRoutes", PreviewRoutes);
            for (int i = 0; i < 4; i++)
            {
                int column = i;
                ClickSync("VpnSort" + i, () =>
                {
                    sortReverse = serverSort == column ? !sortReverse : column >= 2;
                    serverSort = column;
                    RefreshVpnUi();
                });
            }
            E<ListBox>("VpnServerList").AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler(async (o, e) =>
            {
                var button = e.OriginalSource as Button;
                var entry = button == null ? null : button.DataContext as ServerEntry;
                if (entry == null || !cfg.VpnServers.Contains(entry.Server)) return;
                e.Handled = true;
                var server = entry.Server;
                switch ((string)button.Tag)
                {
                    case "star":
                        server.Favorite = !server.Favorite;
                        cfg.Save();
                        RefreshVpnUi();
                        break;
                    case "alias": EditServerAlias(server); break;
                    case "delete": await RemoveVpnServers(server, null); break;
                    case "choose":
                        if (busy || server == CurrentServer) return;
                        cfg.VpnSelected = cfg.VpnServers.IndexOf(server);
                        await ApplyVpnChanges();
                        break;
                }
            }));
            ClickSync("BtnVpnCancelTest", () =>
            {
                previewPaused = true;
                if (measurementCancel != null) measurementCancel.Cancel();
            });
            Click("BtnVpnAll", () => PingVpnSource(true));
        }

        const int ServerAliasLimit = 32;

        internal static bool ValidServerAlias(string value)
        {
            if (string.IsNullOrEmpty(value)) return true;
            Guid id;
            return value.Length <= ServerAliasLimit && !Guid.TryParse(value, out id) &&
                Regex.IsMatch(value, @"\A[\p{L}\p{M}\p{Nd} ()\[\]#_.,!+№·•–—-]+\z");
        }

        // Личное имя используется только в окне. Страна, маршруты и журнал опираются на исходные данные.
        static string ServerAlias(VpnServer server)
        {
            return string.IsNullOrWhiteSpace(server.Alias) || !ValidServerAlias(server.Alias) ? null : server.Alias.Trim();
        }

        static string ServerTitle(VpnServer server)
        {
            return ServerAlias(server) ?? Vpn.DisplayName(server.Name);
        }

        void EditServerAlias(VpnServer server)
        {
            if (quitting || exiting) return;
            var panel = new StackPanel { Width = 456 };
            string title = T("Имя и история сервера");
            var dialog = Dialog.Host(window, title, panel);
            panel.Children.Add(AppProfileText(title, true));
            var original = AppProfileText(T("Исходное имя") + " · " + Vpn.DisplayName(server.Name));
            original.TextTrimming = TextTrimming.CharacterEllipsis;
            original.TextWrapping = TextWrapping.NoWrap;
            original.ToolTip = original.Text;
            panel.Children.Add(original);

            var heading = new DockPanel { Margin = new Thickness(0, 4, 0, 6) };
            var history = AppProfileButton("История за 30 дней");
            history.Name = "ServerHistoryButton";
            history.Margin = new Thickness(0);
            DockPanel.SetDock(history, Dock.Right);
            heading.Children.Add(history);
            var label = AppProfileText(T("Своё имя"));
            label.VerticalAlignment = VerticalAlignment.Center;
            label.Margin = new Thickness(0);
            heading.Children.Add(label);
            panel.Children.Add(heading);
            var input = new TextBox { Name = "ServerAlias", MaxLength = ServerAliasLimit, Text = ServerAlias(server) ?? "" };
            System.Windows.Automation.AutomationProperties.SetName(input, label.Text);
            input.SetResourceReference(FrameworkElement.StyleProperty, "InputBox");
            var field = new Border { Child = input, CornerRadius = new CornerRadius(10), Padding = new Thickness(10, 8, 10, 8) };
            field.SetResourceReference(Border.BackgroundProperty, "Input");
            AddProfileField(panel, field);
            string hint = T("До 32 символов в одну строку, без ссылок и ключей.");
            var status = AppProfileText(hint);
            panel.Children.Add(status);
            Action<string> error = message =>
            {
                status.Text = message;
                status.SetResourceReference(TextBlock.ForegroundProperty, "Fail");
            };
            input.TextChanged += delegate
            {
                status.Text = hint;
                status.SetResourceReference(TextBlock.ForegroundProperty, ValidServerAlias(input.Text) ? "TextSub" : "Fail");
            };
            // Проверяем вставку до того, как однострочное поле обрежет ключ или вторую строку.
            DataObject.AddPastingHandler(input, (s, e) =>
            {
                string text = e.DataObject.GetData(DataFormats.UnicodeText) as string;
                if (text != null && text.Length <= ServerAliasLimit &&
                    ValidServerAlias(input.Text.Remove(input.SelectionStart, input.SelectionLength).Insert(input.SelectionStart, text))) return;
                e.CancelCommand();
                error(hint);
            });
            Func<bool> stillListed = () =>
            {
                if (cfg.VpnServers.Contains(server) && !quitting && !exiting) return true;
                error(T("Список серверов изменился. Откройте сервер заново."));
                return false;
            };
            history.Click += delegate { if (stillListed()) ShowServerHistory(server, dialog); };
            Action<string> commit = value =>
            {
                if (!stillListed()) return;
                if (!ValidServerAlias(value)) { error(hint); return; }
                string previous = server.Alias;
                server.Alias = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
                try { cfg.Save(); }
                catch
                {
                    server.Alias = previous;
                    error(T("Не удалось сохранить имя сервера."));
                    return;
                }
                dialog.Close();
                RefreshVpnUi();
            };
            var actions = new WrapPanel();
            var save = AppProfileButton("Сохранить", true);
            save.Name = "SaveServerAlias";
            save.IsDefault = true;
            save.Click += delegate { commit(input.Text); };
            var reset = AppProfileButton("Вернуть исходное имя");
            reset.Name = "ResetServerAlias";
            reset.IsEnabled = !string.IsNullOrEmpty(server.Alias);
            reset.Click += delegate { commit(null); };
            var cancel = AppProfileButton("Отмена");
            cancel.Click += delegate { dialog.Close(); };
            actions.Children.Add(save);
            actions.Children.Add(reset);
            actions.Children.Add(cancel);
            panel.Children.Add(actions);
            dialog.Loaded += delegate { input.Focus(); input.SelectAll(); };
            dialog.ShowDialog();
        }

        List<VpnServer> SpeedScope()
        {
            var scope = visibleScope;
            return ServerList.SpeedCandidates(scope, vpnPing, scope.IndexOf(CurrentServer), 5).Select(i => scope[i]).ToList();
        }

        sealed class ServerEntry : INotifyPropertyChanged
        {
            readonly Launcher ui;
            internal readonly VpnServer Server;
            internal readonly int Number;
            internal readonly string Code;
            internal ServerEntry(Launcher owner, VpnServer server, int number, string code)
            {
                ui = owner; Server = server; Number = number; Code = code;
            }
            public event PropertyChangedEventHandler PropertyChanged;
            internal void Update()
            {
                var changed = PropertyChanged;
                if (changed == null) return;
                foreach (string field in new[] { "Latency", "Speed", "Detail", "Reliability", "Hint", "Star", "StarHint", "Title", "Current" })
                    changed(this, new PropertyChangedEventArgs(field));
            }
            public FrameworkElement Flag { get { return FlagElement(Code, 20, 14); } }
            public bool Current { get { return Server == ui.CurrentServer; } }
            public string Title { get { return (Current ? "● " : "") + ServerTitle(Server); } }
            public string Star { get { return Server.Favorite ? "★" : "☆"; } }
            public string StarHint { get { return T(Server.Favorite ? "Убрать из избранного" : "Добавить в избранное"); } }
            ServerHistory History { get { ServerHistory h; return ui.vpnHistory.TryGetValue(Server.Link, out h) ? h : null; } }
            public string Reliability { get { var h = History; return h == null || h.Count == 0 ? "—" : h.Successes + "/" + h.Count; } }
            public string Latency
            {
                get
                {
                    int? ms = ui.PingOf(Server);
                    int alt;
                    if (ms == ServerList.Unconfirmed) return ui.vpnRetryLatency.TryGetValue(Server.Link, out alt) ? "Xray " + alt : T("Проверить");
                    if (ms == Vpn.PingUdp) return T("без проверки");
                    return !ms.HasValue ? "—" : ms < 0 ? T("нет ответа") : ms + " " + T("мс");
                }
            }
            public string Speed
            {
                get
                {
                    double value = ui.SpeedOf(Server);
                    return value > 0 ? Formats.Mbps(value) : value < 0 ? T("Скорость недоступна") : "—";
                }
            }
            public string Detail
            {
                get
                {
                    string when;
                    if (!ui.importedVpnDelays.TryGetValue(Server.Link, out when))
                        when = History == null ? "—" : History.Stamp.ToString("HH:mm");
                    else when = T("Импорт") + " " + when;
                    return (Server.MissingFromSubscription ? T("Сервер исчез из подписки") + " · " : "") +
                        T(Vpn.CountryName(Code) ?? "Другие") + " #" + Number + " · " + Transport(Server.Link) + " · " + when;
                }
            }
            public string Hint
            {
                get
                {
                    DateTime stamp;
                    var source = ui.cfg.VpnSubscriptions.FirstOrDefault(x => x.Id == Server.SubscriptionId);
                    string original = ServerAlias(Server) == null ? "" : "\n" + T("Исходное имя") + " · " + Vpn.DisplayName(Server.Name);
                    return Title + original + "\n" + Detail + "\n" + (source == null ? T("Ручные ключи") : ui.SubscriptionTitle(source)) +
                        "\n" + Latency + " · " + Speed + (ui.speedChecked.TryGetValue(Server.Link, out stamp) ? " · " + stamp.ToString("g") : "") +
                        "\n" + T("Успешные запросы за сеанс") + " · " + Reliability;
                }
            }
            internal static string Transport(string link)
            {
                string scheme = (link ?? "").Split(':')[0].ToUpperInvariant();
                if (scheme == "VMESS") return "VMess";
                if (scheme == "SS") return "Shadowsocks";
                if (scheme == "AMNEZIAWG") return "AmneziaWG";
                if (scheme != "VLESS" && scheme != "TROJAN") return scheme.Length > 0 && scheme.Length <= 14 && scheme.All(char.IsLetterOrDigit) ? scheme : "VPN";
                string type = link.Split('#')[0].Split('?', '&').Skip(1).FirstOrDefault(p => p.StartsWith("type=", StringComparison.OrdinalIgnoreCase));
                string value = type == null ? "tcp" : type.Substring(5);
                return value.Length > 0 && value.Length <= 12 && value.All(char.IsLetterOrDigit) ? scheme + "/" + value.ToUpperInvariant() : scheme;
            }
        }

        void UpdateServerValues()
        {
            var rows = E<ListBox>("VpnServerList").ItemsSource as List<ServerEntry>;
            if (rows == null) return;
            foreach (var row in rows) row.Update();
        }

        static ScrollViewer ServerScroll(DependencyObject root)
        {
            var viewer = root as ScrollViewer;
            if (viewer != null) return viewer;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            {
                var found = ServerScroll(VisualTreeHelper.GetChild(root, i));
                if (found != null) return found;
            }
            return null;
        }

        void PruneServerMeasurements()
        {
            var live = new HashSet<string>(cfg.VpnServers.Select(s => s.Link), StringComparer.Ordinal);
            foreach (var cache in new System.Collections.IDictionary[] {
                vpnHistory, speedChecked, vpnPing, vpnSpeed, vpnRetryLatency, importedVpnDelays })
                foreach (var link in cache.Keys.Cast<string>().Where(k => !live.Contains(k)).ToList()) cache.Remove(link);
        }

        void DisplayServers(List<VpnServer> servers, bool hasProgress)
        {
            var view = E<ListBox>("VpnServerList");
            var previous = view.ItemsSource as List<ServerEntry>;
            if (hasProgress && previous != null && previous.Count > 0)
            {
                var order = previous.Select((row, i) => new { row.Server, i }).ToDictionary(x => x.Server, x => x.i);
                servers = servers.OrderBy(s => order.ContainsKey(s) ? order[s] : int.MaxValue).ToList();
            }
            else
            {
                Func<VpnServer, double> metric = s => serverSort == 2 ? SpeedOf(s) : ServerList.Rank(PingOf(s));
                if (serverSort == 3) metric = s => {
                    ServerHistory h;
                    return vpnHistory.TryGetValue(s.Link, out h) && h.Count > 0 ? 100.0 * h.Successes / h.Count : -1;
                };
                var ordered = servers.OrderByDescending(s => s == CurrentServer);
                if (serverSort < 0) servers = ordered.ThenBy(s => PingOf(s) == -1).ThenByDescending(s => s.Favorite).ThenBy(metric).ToList();
                else if (serverSort == 0) servers = (sortReverse ? ordered.ThenByDescending(ServerTitle) : ordered.ThenBy(ServerTitle)).ToList();
                else servers = ordered.ThenBy(s => serverSort == 1 ? PingOf(s).GetValueOrDefault(-1) < 0 : metric(s) < 0)
                    .ThenBy(s => (sortReverse ? -1 : 1) * metric(s)).ToList();
            }
            var headers = new[] { "Сервер", "Отклик", "Мбит/с", "Ответы" };
            for (int i = 0; i < headers.Length; i++)
                E<Button>("VpnSort" + i).Content = T(headers[i]) + (serverSort == i ? (sortReverse ? " ↓" : " ↑") : "");
            if (previous != null && previous.Select(r => r.Server).SequenceEqual(servers)) UpdateServerValues();
            else
            {
                var positions = new Dictionary<VpnServer, int>();
                foreach (var group in cfg.VpnServers.GroupBy(s => new { s.SubscriptionId, Country = Vpn.CountryCode(s.Name) }))
                {
                    int num = 0;
                    foreach (var s in group) positions[s] = ++num;
                }
                // При пересортировке после замера сохраняем положение внутри списка.
                var scroll = ServerScroll(view);
                double offset = scroll != null && previous != null && previous.Count == servers.Count &&
                    new HashSet<VpnServer>(servers).SetEquals(previous.Select(row => row.Server)) ? scroll.VerticalOffset : 0;
                view.ItemsSource = servers.Select(s => new ServerEntry(this, s, positions[s], Vpn.CountryCode(s.Name))).ToList();
                if (scroll != null) scroll.ScrollToVerticalOffset(offset);
            }
            int count = visibleScope.Count;
            int speeds = SpeedScope().Count;
            E<Button>("BtnVpnPing").Content = T("Проверить") + " (" + count + ")";
            E<Button>("BtnVpnSpeed").Content = T("Скорость") + " (" + speeds + ")";
            E<Button>("BtnVpnSpeed").IsEnabled = !hasProgress && speeds > 0;
            E<Button>("BtnVpnPing").IsEnabled = !hasProgress && count > 0;
            E<Button>("BtnVpnBest").IsEnabled = !hasProgress && !busy && count > 0;
            int measured = visibleScope.Count(HasLocalSpeed);
            var fastest = E<Button>("BtnVpnBestSpeed");
            fastest.IsEnabled = !hasProgress && !busy && measured > 0;
            fastest.ToolTip = measured == 0 ? T("Нужны успешные проверки отклика и скорости на этом ПК.") :
                T("Сравнить по замерам на этом ПК") + " · " + measured;
            E<Button>("BtnVpnAll").IsEnabled = !hasProgress && cfg.VpnServers.Any(MatchesVpnSource);
            E<Button>("BtnVpnAll").Content = T(vpnSource == null ? "Проверить все подписки и ключи" : vpnSource == "" ? "Проверить все ручные ключи" : "Проверить всю подписку");
            E<Button>("BtnVpnCancelTest").Visibility = measurementCancel != null && !busy ? Visibility.Visible : Visibility.Collapsed;
            Text("VpnScopeLabel").Text = T("В списке") + ": " + servers.Count + " · " + T("Для проверки") + ": " + count +
                " · " + T("Ответы за последние 10 проверок");
        }
    }
}
