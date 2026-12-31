using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace ZapretLauncher
{
    partial class Launcher
    {
        bool comparingSteamRoutes;
        // Запросы одного выхода объединяем только в пределах одного подключения.
        sealed class ProfileIpChecks
        {
            public bool Running;
            readonly Dictionary<string, Task<string>> requests = new Dictionary<string, Task<string>>();

            public async Task<string> Check(string server, Func<Task<string>> probe)
            {
                Task<string> existing;
                if (requests.TryGetValue(server, out existing)) return await existing;
                var request = probe();
                requests.Add(server, request);
                try { return await request; }
                finally { requests.Remove(server); }
            }
        }

        ProfileIpChecks profileIpChecks = new ProfileIpChecks();
        readonly Dictionary<VpnAppProfile, string> observedProfileIps = new Dictionary<VpnAppProfile, string>();

        string ProfileNetwork { get { return currentNet == null ? null : currentNet.Id; } }

        string AppProfileSaveStatus()
        {
            if (!cfg.VpnOn) return T("Маршрут сохранён. Он включится при запуске VPN.");
            return vpnRunning && !VpnSwitching ? T("Маршрут применён.") :
                T("Маршрут сохранён, но пока не применён.");
        }

        VpnAppProfile[] ActiveAppProfiles() { return VpnAppProfile.Active(cfg.VpnAppProfiles, ProfileNetwork); }

        static IEnumerable<string> PinnedVpnPaths(IEnumerable<VpnAppProfile> profiles)
        {
            return profiles.Where(profile => profile != null && profile.Server != VpnAppProfile.Direct).Select(profile => profile.App);
        }

        string[] ProtectedVpnPaths(bool regular, IEnumerable<VpnAppProfile> profiles)
        {
            return VpnFirewall.AppScope(PinnedVpnPaths(profiles).Concat(regular ? cfg.VpnProtectedApps : Enumerable.Empty<string>()));
        }

        IEnumerable<VpnServer> ProfileServers()
        {
            return cfg.VpnServers.Where(Vpn.SupportsAppProfile).GroupBy(server => VpnAppProfile.ServerId(server.Link)).Select(group => group.First());
        }

        async Task<bool> SaveAppProfiles(List<VpnAppProfile> next)
        {
            if (busy || quitting || exiting) return false;
            if (ProtectedVpnPaths(true, next).Length > VpnFirewall.MaxApps)
            {
                Ask("Защита VPN поддерживает до 31 программы вместе с закреплёнными профилями.");
                return false;
            }
            var previous = cfg.VpnAppProfiles;
            cfg.VpnAppProfiles = next;
            try { cfg.Save(); }
            catch { cfg.VpnAppProfiles = previous; throw; }
            foreach (var removed in previous.Except(next)) observedProfileIps.Remove(removed);
            await ApplyVpnChanges(false);
            return true;
        }

        async Task<bool> SetAppProfile(string app, VpnServer server, string expectedIp, string network, string[] related = null, string replacedNetwork = null, bool strict = false)
        {
            var paths = (related ?? new[] { app }).Where(path => Routes.IsAppPath(path) && File.Exists(path))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (paths.Length == 0) { Ask("Выберите действующий файл .exe."); return false; }
            if (server == null && paths.Intersect(cfg.VpnProtectedApps, StringComparer.OrdinalIgnoreCase).Any())
            {
                Ask("Для прямого маршрута сначала уберите программу из списка «Не пускать мимо VPN».");
                return false;
            }
            string id = server == null ? VpnAppProfile.Direct : VpnAppProfile.ServerId(server.Link);
            if (server != null && !ProfileServers().Any(item => VpnAppProfile.ServerId(item.Link) == id))
            {
                Ask("Сервер уже недоступен в списке VPN.");
                return false;
            }
            var next = cfg.VpnAppProfiles.Where(profile => profile != null && ((profile.Network != network && (replacedNetwork == null || profile.Network != replacedNetwork)) ||
                !paths.Contains(profile.App, StringComparer.OrdinalIgnoreCase))).ToList();
            next.AddRange(paths.Select(path => new VpnAppProfile { App = path, Server = id, ExpectedIp = expectedIp, RequireExpectedIp = strict, Network = network }));
            return await SaveAppProfiles(next);
        }

        string[] HeldPaths(IEnumerable<VpnAppProfile> profiles)
        {
            return profiles.Where(p => {
                string observed;
                observedProfileIps.TryGetValue(p, out observed);
                return p.MustBlock(observed);
            }).Select(p => p.App).OrderBy(a => a, StringComparer.OrdinalIgnoreCase).ToArray();
        }

        async void StartProfileIpCheck()
        {
            var session = profileIpChecks;
            if (session.Running || VpnSwitching || !vpnRunning || quitting || exiting) return;
            var groups = ActiveAppProfiles().Where(p => p.Server != VpnAppProfile.Direct)
                .GroupBy(p => p.Server).OrderByDescending(g => g.Any(p => p.RequireExpectedIp)).Select(g => g.ToArray());
            var queue = new Queue<VpnAppProfile[]>(groups);
            int revision = vpnRouteRevision;
            session.Running = true;
            try
            {
                Func<Task> worker = async delegate
                {
                    while (queue.Count > 0 && session == profileIpChecks && !quitting && !exiting &&
                           vpnRunning && !VpnSwitching && revision == vpnRouteRevision)
                    {
                        var group = queue.Dequeue();
                        try { await CheckProfileGroup(group); }
                        catch (Exception e) { Log.Write("VPN: " + Report.SanitizeVpn(e.Message, cfg)); }
                    }
                };
                await Task.WhenAll(Enumerable.Range(0, Math.Min(4, queue.Count)).Select(i => worker()).ToArray());
            }
            catch (Exception error) { Log.Write("VPN: " + Report.SanitizeVpn(error.Message, cfg)); }
            finally { session.Running = false; }
        }

        Task<string> CheckProfileGroup(VpnAppProfile[] group)
        {
            if (group.Length == 0) return Task.FromResult<string>(null);
            return profileIpChecks.Check(group[0].Server, () => ProbeProfileGroup(group));
        }

        async Task<string> ProbeProfileGroup(VpnAppProfile[] group)
        {
            var session = profileIpChecks;
            string ip = null;
            int revision = vpnRouteRevision;
            if (!vpnRunning || VpnSwitching) return null;
            try { ip = await Vpn.ReadProfileExit(group[0].App); }
            catch (Exception) { Log.Write("VPN: " + T("Проверка выхода не ответила")); }
            if (revision != vpnRouteRevision || session != profileIpChecks || !vpnRunning || VpnSwitching || quitting || exiting) return null;
            var active = ActiveAppProfiles();
            var changed = group.Where(p => active.Contains(p)).ToArray();
            if (changed.Length == 0) return null;
            var before = HeldPaths(active);
            foreach (var p in changed)
            {
                string last;
                observedProfileIps.TryGetValue(p, out last);
                observedProfileIps[p] = ip;
                if (p.RequireExpectedIp || ip == null || last == ip) continue;
                if (p.ExpectedIp != null && p.ExpectedIp != ip) Notify(Path.GetFileName(p.App) + " · " + T("Выходной IP не совпадает с ожидаемым"));
                else if (last != null) Notify(Path.GetFileName(p.App) + " · " + T("Выходной IP изменился"));
            }
            var held = HeldPaths(active);
            if (!before.SequenceEqual(held))
            {
                Exception filterError = null;
                try
                {
                    ulong tunnel = VpnFirewall.TunnelLuid();
                    if (tunnel == 0) throw new InvalidOperationException(T("Адаптер VPN недоступен"));
                    VpnFirewall.ApplyWithHolds(true, tunnel, ProtectedVpnPaths(cfg.VpnKillSwitch, active), held);
                }
                catch (Exception failure)
                {
                    filterError = failure;
                    foreach (var p in changed) observedProfileIps.Remove(p);
                    Notify(T("Не удалось обновить блокировку IP. Проверьте защиту VPN."));
                }
                if (filterError != null)
                {
                    // Если Windows отклонила новую блокировку, закрываем туннель вместе со старым разрешением.
                    if (held.Except(before).Any())
                    {
                        LockVpn(T("Не удалось обновить блокировку IP. Проверьте защиту VPN."));
                        await Vpn.Stop();
                    }
                    throw filterError;
                }
                foreach (var path in held.Except(before)) Notify(Path.GetFileName(path) + " · " + T("IP не подтверждён. Трафик приостановлен."));
                foreach (var path in before.Except(held)) Notify(Path.GetFileName(path) + " · " + T("IP подтверждён. Доступ восстановлен."));
            }
            return ip;
        }

        TextBlock AppProfileText(string text, bool title = false)
        {
            var label = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap,
                FontSize = title ? 18 : 13, FontWeight = title ? FontWeights.SemiBold : FontWeights.Normal,
                Margin = new Thickness(0, 0, 0, 8) };
            label.SetResourceReference(TextBlock.ForegroundProperty, title ? "Text" : "TextSub");
            return label;
        }

        Button AppProfileButton(string text, bool primary = false)
        {
            var button = new Button { Content = T(text), Margin = new Thickness(0, 4, 8, 0), MinHeight = 32 };
            button.SetResourceReference(FrameworkElement.StyleProperty, primary ? "AccentButton" : "GhostButton");
            return button;
        }

        static void AddProfileField(Panel parent, FrameworkElement element)
        {
            element.Margin = new Thickness(0, 0, 0, 8);
            parent.Children.Add(element);
        }

        void ShowVpnAppProfiles()
        {
            if (busy || quitting || exiting) return;
            var content = new StackPanel { Width = 510 };
            var host = Dialog.Host(window, T("Профили приложений"), content);
            content.Children.Add(AppProfileText(T("Профили приложений"), true));
            content.Children.Add(AppProfileText(T("Выберите .exe и сервер. При отказе выхода трафик приложения приостанавливается. Чтобы задать выделенный IP, импортируйте ключ провайдера на странице VPN и укажите ожидаемый адрес здесь.")));
            if (CurrentServer != null && Awg.IsAwg(CurrentServer.Link))
                content.Children.Add(AppProfileText(T("При основном подключении AmneziaWG маршруты приложений работают по IPv4.")));
            var list = new StackPanel();
            content.Children.Add(new ScrollViewer { Content = list, MaxHeight = 210, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            var form = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
            content.Children.Add(form);
            var available = new VpnServer[] { null }.Concat(ProfileServers()).ToArray();
            var serverBox = new ComboBox { SelectedIndex = 0, MinHeight = 30,
                ItemsSource = available.Select(server => server == null ? T("Напрямую") : ServerTitle(server)).ToArray() };
            var scope = new CheckBox { Content = currentNet == null ? T("Сеть не определена") : T("Только для этой сети") + " · " + currentNet.Name,
                IsEnabled = currentNet != null };
            var strict = new CheckBox { Content = T("Блокировать программу, пока ожидаемый IP не подтверждён"), IsEnabled = false };
            var expected = new TextBox { MinHeight = 32, IsEnabled = false };
            expected.SetResourceReference(FrameworkElement.StyleProperty, "InputBox");
            var choose = AppProfileButton("Выбрать программу (.exe)…");
            var selected = AppProfileText("");
            string path = null, editingNetwork = null;
            var action = AppProfileButton("Сохранить маршрут", true);
            action.IsEnabled = false;
            var close = AppProfileButton("Закрыть");
            close.Click += delegate { host.Close(); };
            var status = AppProfileText("");
            choose.Click += delegate
            {
                string picked = PickProtectionFiles(false).FirstOrDefault();
                if (picked == null) return;
                path = picked;
                editingNetwork = null;
                selected.Text = path ?? "";
                action.IsEnabled = path != null;
            };
            AddProfileField(form, choose);
            form.Children.Add(selected);
            AddProfileField(form, serverBox);
            serverBox.SelectionChanged += delegate { strict.IsEnabled = expected.IsEnabled = serverBox.SelectedIndex > 0; };
            form.Children.Add(AppProfileText(T("Ожидаемый внешний IP (необязательно)")));
            AddProfileField(form, expected);
            AddProfileField(form, strict);
            AddProfileField(form, scope);
            form.Children.Add(status);
            var footer = new WrapPanel();
            footer.Children.Add(action);
            footer.Children.Add(close);
            content.Children.Add(footer);

            Action refresh = null;
            refresh = () =>
            {
                list.Children.Clear();
                var active = ActiveAppProfiles();
                foreach (var profile in cfg.VpnAppProfiles.Where(item => item != null))
                {
                    var server = available.Skip(1).FirstOrDefault(item => VpnAppProfile.ServerId(item.Link) == profile.Server);
                    string route = profile.Server == VpnAppProfile.Direct ? T("Напрямую")
                        : server == null ? T("Сервер отсутствует · трафик приостановлен при включённом VPN") : ServerTitle(server);
                    string network = profile.Network == null ? T("Все сети") : profile.Network == ProfileNetwork
                        ? T("Текущая сеть") : profile.Network.StartsWith("wifi:", StringComparison.Ordinal)
                        ? T("Требуется привязка к сети Wi-Fi") : T("Другая сеть");
                    var row = new StackPanel { Margin = new Thickness(0, 7, 0, 7) };
                    row.Children.Add(AppProfileText(Path.GetFileName(profile.App) + " · " + route));
                    var details = AppProfileText(network + (profile.ExpectedIp == null ? "" : " · " + T("Ожидается") + " " + profile.ExpectedIp));
                    row.Children.Add(details);
                    var ipStatus = AppProfileText("");
                    row.Children.Add(ipStatus);
                    var buttons = new WrapPanel();
                    row.Children.Add(buttons);
                    var edit = AppProfileButton("Изменить");
                    bool canRebind = currentNet != null && profile.Network != null && profile.Network == currentNet.LegacyId;
                    if (canRebind) edit.Content = T("Привязать к текущей сети");
                    edit.IsEnabled = profile.Network == null || profile.Network == ProfileNetwork || canRebind;
                    edit.Click += delegate
                    {
                        path = profile.App;
                        editingNetwork = profile.Network;
                        selected.Text = path;
                        serverBox.SelectedIndex = server != null ? Array.IndexOf(available, server) : profile.Server == VpnAppProfile.Direct ? 0 : -1;
                        expected.Text = profile.ExpectedIp ?? "";
                        strict.IsChecked = profile.RequireExpectedIp;
                        scope.IsChecked = profile.Network != null;
                        action.IsEnabled = true;
                    };
                    buttons.Children.Add(edit);
                    if (server != null && active.Contains(profile))
                    {
                        Action<string> showIp = ip =>
                        {
                            ipStatus.Text = ip == null ? T("Проверка выхода не ответила") :
                                T("Внешний IP") + " " + ip + (profile.ExpectedIp == null ? "" : " · " +
                                    T(ip == profile.ExpectedIp ? "Совпадает" : "Не совпадает"));
                        };
                        string last;
                        if (observedProfileIps.TryGetValue(profile, out last)) showIp(last);
                        if (profile.RequireExpectedIp && profile.MustBlock(last)) ipStatus.Text = T("IP не подтверждён. Доступ откроется после проверки.");
                        var check = AppProfileButton("Проверить внешний IP");
                        check.IsEnabled = vpnRunning && !VpnSwitching;
                        check.Click += async delegate
                        {
                            check.IsEnabled = false;
                            ipStatus.Text = T("Проверяю…");
                            try
                            {
                                var session = profileIpChecks;
                                string ip = await CheckProfileGroup(ActiveAppProfiles().Where(p => p.Server == profile.Server).ToArray());
                                if (session != profileIpChecks || VpnSwitching || !vpnRunning)
                                {
                                    ipStatus.Text = T("Подключение изменилось");
                                    return;
                                }
                                showIp(ip);
                                if (profile.MustBlock(ip)) ipStatus.Text = T("IP не подтверждён. Доступ откроется после проверки.");
                            }
                            catch (Exception error) { ipStatus.Text = error.Message; }
                            finally { check.IsEnabled = vpnRunning && !VpnSwitching; }
                        };
                        buttons.Children.Add(check);
                    }
                    var remove = AppProfileButton("Удалить");
                    remove.Click += async delegate
                    {
                        content.IsEnabled = false;
                        try
                        {
                            if (await SaveAppProfiles(cfg.VpnAppProfiles.Where(item => item != profile).ToList()))
                                refresh();
                        }
                        catch (Exception error) { status.Text = error.Message; }
                        finally { content.IsEnabled = true; }
                    };
                    buttons.Children.Add(remove);
                    list.Children.Add(row);
                }
            };
            action.Click += async delegate
            {
                int index = serverBox.SelectedIndex;
                if (index < 0) { status.Text = T("Выберите доступный сервер."); return; }
                string ip = index == 0 ? "" : expected.Text.Trim();
                string normalized = ip.Length == 0 ? null : VpnAppProfile.NormalizeIp(ip);
                bool guard = index > 0 && strict.IsChecked == true;
                if ((guard || ip.Length > 0) && normalized == null) { status.Text = T("Введите действительный IPv4 или IPv6."); return; }
                string network = scope.IsChecked == true ? ProfileNetwork : null;
                if (scope.IsChecked == true && network == null) { status.Text = T("Текущая сеть не определена."); return; }
                bool rebind = network != null && currentNet != null && editingNetwork == currentNet.LegacyId && editingNetwork != null;
                if (editingNetwork != null && network != editingNetwork && !rebind)
                {
                    status.Text = T("Чтобы сменить область профиля, удалите прежний профиль и создайте новый.");
                    return;
                }
                content.IsEnabled = false;
                try
                {
                    if (await SetAppProfile(path, available[index], normalized, network, null, rebind ? editingNetwork : null, guard))
                    {
                        editingNetwork = network;
                        status.Text = AppProfileSaveStatus();
                        refresh();
                    }
                }
                catch (Exception error) { status.Text = error.Message; }
                finally { content.IsEnabled = true; }
            };
            refresh();
            host.ShowDialog();
        }

        static string FindSteam()
        {
            using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam"))
            {
                string folder = key == null ? null : key.GetValue("SteamPath") as string;
                if (string.IsNullOrWhiteSpace(folder)) return null;
                string exe = Path.Combine(folder.Replace('/', '\\'), "steam.exe");
                return File.Exists(exe) ? exe : null;
            }
        }

        static string[] SteamExecutables(string steam)
        {
            string root = Path.GetDirectoryName(steam);
            return new[] { steam }.Concat(new[] { @"bin\cef\cef.win7x64\steamwebhelper.exe",
                @"bin\cef\cef.win7\steamwebhelper.exe", @"bin\cef\cef.win64\steamwebhelper.exe", @"bin\win64\steamwebhelper.exe",
                @"bin\win32\steamwebhelper.exe" }.Select(relative => Path.Combine(root, relative))).Where(File.Exists).ToArray();
        }

        void ShowSteamRoutes()
        {
            if (comparingSteamRoutes || busy || quitting || exiting) return;
            string network = ProfileNetwork;
            var content = new StackPanel { Width = 510 };
            var host = Dialog.Host(window, T("Маршруты Steam"), content);
            content.Children.Add(AppProfileText(T("Маршруты Steam"), true));
            content.Children.Add(AppProfileText(T("Проверка загружает магазин Steam и два файла с его CDN. Результаты отражают доступность магазина и время загрузки из текущей сети.")));
            var status = AppProfileText(T("Проверяю прямой маршрут и до шести серверов VPN…"));
            content.Children.Add(status);
            var rows = new StackPanel();
            content.Children.Add(rows);
            var close = AppProfileButton("Закрыть");
            close.Click += delegate { host.Close(); };
            content.Children.Add(close);
            comparingSteamRoutes = true;
            host.Loaded += async delegate
            {
                try
                {
                    string other = Conflicts.ActiveVpn();
                    if (other != null) { status.Text = T("Выключите другой VPN для сравнения маршрутов.") + " · " + other; return; }
                    var candidates = new[] { CurrentServer }.Concat(ProfileServers().OrderByDescending(server => server.Favorite)
                        .ThenBy(server => PingOf(server) > 0 ? PingOf(server) : int.MaxValue))
                        .Where(Vpn.SupportsAppProfile).GroupBy(server => VpnAppProfile.ServerId(server.Link))
                        .Select(group => group.First()).Take(6).ToArray();
                    var results = await Vpn.CompareRoutes(candidates, Vpn.ProbeSteam);
                    if (!host.IsVisible) return;
                    var ranked = results.OrderBy(result => result.Milliseconds < 0 ? int.MaxValue : result.Milliseconds).ToArray();
                    bool found = ranked.Length > 0 && ranked[0].Milliseconds >= 0;
                    status.Text = network == null ? T("Текущая сеть не определена. Результаты можно посмотреть, сохранение недоступно.")
                        : !found ? T("Ни один маршрут не загрузил магазин и оба файла.") : T("Маршрут можно сохранить для этой сети.");
                    foreach (var result in ranked)
                    {
                        var row = new DockPanel { Margin = new Thickness(0, 4, 0, 4) };
                        var save = AppProfileButton(result == ranked[0] ? "Выбрать лучший" : "Выбрать");
                        save.IsEnabled = network != null && result.Milliseconds >= 0;
                        DockPanel.SetDock(save, Dock.Right);
                        row.Children.Add(save);
                        string name = result.Server == null ? T("Напрямую") : ServerTitle(result.Server);
                        row.Children.Add(AppProfileText(name + " · " + (result.Milliseconds < 0 ? T("Не загрузился") : result.Milliseconds + " " + T("мс"))));
                        rows.Children.Add(row);
                        save.Click += async (sender, args) =>
                        {
                            rows.IsEnabled = false;
                            try
                            {
                                if (network != ProfileNetwork) { status.Text = T("Сеть сменилась. Откройте проверку заново."); return; }
                                string steam = FindSteam() ?? PickProtectionFiles(false).FirstOrDefault();
                                if (steam == null) return;
                                if (!string.Equals(Path.GetFileName(steam), "steam.exe", StringComparison.OrdinalIgnoreCase))
                                { status.Text = T("Выберите файл steam.exe."); return; }
                                var paths = SteamExecutables(steam);
                                if (await SetAppProfile(steam, result.Server, null, network, paths))
                                    status.Text = AppProfileSaveStatus() + " · " + name + " · " + string.Join(", ", paths.Select(Path.GetFileName).Distinct());
                            }
                            catch (Exception error) { status.Text = error.Message; }
                            finally { rows.IsEnabled = true; }
                        };
                    }
                }
                catch (Exception error) { status.Text = T("Не удалось сравнить маршруты.") + " " + error.Message; }
                finally { comparingSteamRoutes = false; }
            };
            host.ShowDialog();
        }
    }
}
