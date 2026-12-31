using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;

namespace ZapretLauncher
{
    partial class Launcher
    {
        string vpnTrialPath;
        DateTime vpnTrialUntil;
        const int VpnTrialMinutes = 5;

        bool CanStartVpnTrial
        {
            get { return cfg.VpnOn && vpnRunning && !VpnSwitching && cfg.VpnMode == "split" && !busy && !quitting && !exiting; }
        }

        internal static string[] EffectiveVpnApps(IEnumerable<string> saved, string trial, DateTime until, DateTime now, string mode)
        {
            return (mode == "split" && trial != null && now < until
                ? saved.Union(new[] { trial }, StringComparer.OrdinalIgnoreCase) : saved).ToArray();
        }

        async Task StartVpnTrial()
        {
            if (!CanStartVpnTrial || vpnTrialPath != null) return;
            string path = PickProtectionFiles(false).FirstOrDefault();
            if (!CanStartVpnTrial || string.IsNullOrEmpty(path)) return;
            path = Routes.NormalizeAppRoute(path);
            if (!Routes.IsAppPath(path) || !File.Exists(path)) return;
            if (cfg.VpnApps.Contains(path, StringComparer.OrdinalIgnoreCase) ||
                cfg.VpnApps.Contains(Path.GetFileName(path), StringComparer.OrdinalIgnoreCase) ||
                (cfg.VpnKillSwitch && cfg.VpnProtectedApps.Contains(path, StringComparer.OrdinalIgnoreCase)))
            {
                Ask("Для этой программы уже настроен маршрут через VPN.");
                return;
            }
            if (Ask("Лаунчер переподключит VPN и направит выбранный .exe через него на 5 минут. Переподключить сейчас?",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes || !CanStartVpnTrial) return;
            vpnTrialPath = path;
            vpnTrialUntil = DateTime.UtcNow.AddMinutes(VpnTrialMinutes);
            await ApplyVpnChanges(false);
            if (vpnTrialPath != null && (!vpnRunning || VpnSwitching)) await FinishVpnTrial(false);
            RefreshVpnTrial();
        }

        async Task FinishVpnTrial(bool save)
        {
            string path = vpnTrialPath;
            if (path == null || busy || quitting || exiting) return;
            if (save && (!CanStartVpnTrial || DateTime.UtcNow >= vpnTrialUntil)) return;
            if (save)
            {
                if (!cfg.VpnApps.Contains(path, StringComparer.OrdinalIgnoreCase))
                {
                    cfg.VpnApps.Add(path);
                    bool mirror = cfg.PendingVpnRoutes != null && !RouteEditApps.Contains(path, StringComparer.OrdinalIgnoreCase);
                    if (mirror) RouteEditApps.Add(path);
                    try { cfg.Save(); }
                    catch { cfg.VpnApps.Remove(path); if (mirror) RouteEditApps.Remove(path); throw; }
                }
                vpnTrialPath = null;
                RefreshVpnUi();
            }
            else
            {
                vpnTrialPath = null;
                await ApplyVpnChanges(false);
            }
            RefreshVpnTrial();
        }

        void RefreshVpnTrial()
        {
            bool active = vpnTrialPath != null;
            E<System.Windows.Controls.Button>("BtnVpnTrialApp").IsEnabled = !active && CanStartVpnTrial;
            E<UIElement>("BtnVpnTrialSave").Visibility = active ? Visibility.Visible : Visibility.Collapsed;
            E<UIElement>("BtnVpnTrialStop").Visibility = active ? Visibility.Visible : Visibility.Collapsed;
            E<System.Windows.Controls.Button>("BtnVpnTrialSave").IsEnabled = active && CanStartVpnTrial;
            E<System.Windows.Controls.Button>("BtnVpnTrialStop").IsEnabled = !busy && !quitting && !exiting;
            Text("VpnTrialInfo").Text = active
                ? Path.GetFileName(vpnTrialPath) + " · " + T("Осталось") + " " +
                    TimeSpan.FromSeconds(Math.Max(0, Math.Ceiling((vpnTrialUntil - DateTime.UtcNow).TotalSeconds))).ToString(@"mm\:ss")
                : T("Пробный маршрут доступен при подключённом VPN в режиме «Только выбранное».");
        }

        async Task ShowVpnConnectionFailures()
        {
            string[] events = await Task.Run(() =>
            {
                var files = new[] { Vpn.LogFile, Path.Combine(Vpn.Dir, "sing-box.prev.log") };
                return files.SelectMany(VpnFailureLog.Read).Take(10).ToArray();
            });
            if (exiting || quitting) return;
            string body = events.Length == 0 ? T("В журнале sing-box нет недавних ошибок соединения.") :
                T("Ошибки ядра sing-box. Имя приложения может быть неизвестно.") + "\n\n" + string.Join("\n", events);
            Dialog.Show(window, body, T("Недавние ошибки"));
        }
    }

    static class VpnFailureLog
    {
        static readonly Regex Error = new Regex(@"\bERROR\b", RegexOptions.IgnoreCase);
        static readonly Regex Timestamp = new Regex(@"\b(?:\d{4}-\d{2}-\d{2} )?\d{2}:\d{2}:\d{2}\b");
        static readonly Regex Host = new Regex(
            @"(?:exchange failed for |lookup |connection to |connect to |dial (?:tcp|udp) )(?<host>\[[a-f0-9:.]+\]|[a-z0-9-]+(?:\.[a-z0-9-]+)+)(?=[\s:.,;)]|$)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        internal static string Kind(string line)
        {
            if (!Error.IsMatch(line)) return null;
            string value = line.ToLowerInvariant();
            if (value.Contains("exchange failed for") || value.Contains("no such host") || value.Contains("dns:") || value.Contains("lookup ")) return "DNS";
            if (value.Contains("connection reset") || value.Contains("forcibly closed")) return "Сброс соединения";
            if (value.Contains("tls:") || value.Contains("x509:") || value.Contains("tls handshake")) return "Ошибка TLS";
            if (value.Contains("timeout") || value.Contains("deadline exceeded") || value.Contains("did not properly respond")) return "Тайм-аут";
            if (value.Contains("connection refused") || value.Contains("actively refused")) return "В подключении отказано";
            return null;
        }

        internal static string Format(string line)
        {
            string kind = Kind(line);
            if (kind == null) return null;
            var time = Timestamp.Match(line);
            var endpoint = Host.Match(line);
            return (time.Success ? time.Value + " · " : "") + I18n.T(kind) + (endpoint.Success ? " · " + endpoint.Groups["host"].Value : "");
        }

        internal static IEnumerable<string> Read(string file)
        {
            string text;
            try
            {
                using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    stream.Position = Math.Max(0, stream.Length - 65536);
                    bool partial = stream.Position > 0;
                    using (var reader = new StreamReader(stream, Encoding.UTF8))
                    {
                        if (partial) reader.ReadLine();
                        text = reader.ReadToEnd();
                    }
                }
            }
            catch (IOException) { return new string[0]; }
            catch (UnauthorizedAccessException) { return new string[0]; }
            return text.Split('\n').Reverse().Select(Format).Where(line => line != null).Take(10);
        }
    }
}
