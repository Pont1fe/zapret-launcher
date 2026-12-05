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
        bool comparingSteamRoutes, checkingProfileExits;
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

        async Task<bool> SetAppProfile(string app, VpnServer server, string expectedIp, string network, string[] related = null, string replacedNetwork = null)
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
            next.AddRange(paths.Select(path => new VpnAppProfile { App = path, Server = id, ExpectedIp = expectedIp, Network = network }));
            return await SaveAppProfiles(next);
        }

        async void StartProfileIpCheck()
        {
            if (checkingProfileExits || VpnSwitching || busy) return;
            var profiles = ActiveAppProfiles().Where(profile => profile.Server != VpnAppProfile.Direct).ToArray();
            if (profiles.Length == 0) return;
            checkingProfileExits = true;
            try
            {
                foreach (var group in profiles.GroupBy(profile => profile.Server))
                {
                    if (busy || quitting || exiting || !vpnRunning || VpnSwitching) break;
                    string ip = await Vpn.ReadProfileExit(group.First().App);
                    foreach (var profile in group) RecordProfileIp(profile, ip);
                }
            }
            catch (Exception error) { Log.Write("VPN: проверка внешнего IP — " + error.Message); }
            finally { checkingProfileExits = false; }
        }

        void RecordProfileIp(VpnAppProfile profile, string ip)
        {
            if (ip == null || !ActiveAppProfiles().Contains(profile)) return;
            string previous;
            observedProfileIps.TryGetValue(profile, out previous);
            observedProfileIps[profile] = ip;
            if (previous == ip) return;
            string issue = profile.ExpectedIp != null && profile.ExpectedIp != ip ? T("Выходной IP не совпадает с ожидаемым")
                : previous != null ? T("Выходной IP изменился") : null;
            if (issue != null) Notify(Path.GetFileName(profile.App) + " · " + issue);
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
                ItemsSource = available.Select(server => server == null ? T("Напрямую") : Vpn.DisplayName(server.Name)).ToArray() };
            var scope = new CheckBox { Content = currentNet == null ? T("Сеть не определена") : T("Только для этой сети") + " · " + currentNet.Name,
                IsEnabled = currentNet != null };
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
            serverBox.SelectionChanged += delegate { expected.IsEnabled = serverBox.SelectedIndex > 0; };
            form.Children.Add(AppProfileText(T("Ожидаемый внешний IP (необязательно)")));
            AddProfileField(form, expected);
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
                        : server == null ? T("Сервер отсутствует · трафик приостановлен при включённом VPN") : Vpn.DisplayName(server.Name);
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
                        var check = AppProfileButton("Проверить внешний IP");
                        check.IsEnabled = vpnRunning && !VpnSwitching;
                        check.Click += async delegate
                        {
                            check.IsEnabled = false;
                            ipStatus.Text = T("Проверяю…");
                            try
                            {
                                string ip = await Vpn.ReadProfileExit(profile.App);
                                RecordProfileIp(profile, ip);
                                showIp(ip);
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
                if (ip.Length > 0 && normalized == null) { status.Text = T("Введите действительный IPv4 или IPv6."); return; }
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
                    if (await SetAppProfile(path, available[index], normalized, network, null, rebind ? editingNetwork : null))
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
                        string name = result.Server == null ? T("Напрямую") : Vpn.DisplayName(result.Server.Name);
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
