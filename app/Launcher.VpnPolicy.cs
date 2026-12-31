using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace ZapretLauncher
{
    public sealed class VpnRouteDraft
    {
        public string Mode { get; set; }
        public List<string> Domains { get; set; }
        public List<string> Apps { get; set; }

        internal bool Valid()
        {
            return (Mode == "all" || Mode == "split" || Mode == "ru") && Domains != null && Apps != null &&
                Domains.All(d => !string.IsNullOrWhiteSpace(d)) && Apps.All(a => !string.IsNullOrWhiteSpace(a));
        }

        internal static VpnRouteDraft Copy(Config config)
        {
            return new VpnRouteDraft { Mode = config.VpnMode, Domains = config.VpnDomains.ToList(), Apps = config.VpnApps.ToList() };
        }

        internal void Apply(Config config)
        {
            config.VpnMode = Mode;
            config.VpnDomains = Domains.ToList();
            config.VpnApps = Apps.ToList();
        }
    }

    partial class Launcher
    {
        string RouteEditMode { get { return cfg.PendingVpnRoutes == null ? cfg.VpnMode : cfg.PendingVpnRoutes.Mode; } }
        List<string> RouteEditDomains { get { return cfg.PendingVpnRoutes == null ? cfg.VpnDomains : cfg.PendingVpnRoutes.Domains; } }
        List<string> RouteEditApps { get { return cfg.PendingVpnRoutes == null ? cfg.VpnApps : cfg.PendingVpnRoutes.Apps; } }

        async Task EditRouteMode(string mode)
        {
            if (filling || mode == RouteEditMode) return;
            if (cfg.PendingVpnRoutes != null) cfg.PendingVpnRoutes.Mode = mode;
            else cfg.VpnMode = mode;
            await SaveRouteEdit();
        }

        Task SaveRouteEdit()
        {
            if (cfg.PendingVpnRoutes == null) return ApplyVpnChanges();
            cfg.Save();
            RefreshVpnUi();
            return Task.FromResult(0);
        }

        void SetRouteDraft(VpnRouteDraft draft)
        {
            var previous = cfg.PendingVpnRoutes;
            cfg.PendingVpnRoutes = draft;
            try { cfg.Save(); }
            catch { cfg.PendingVpnRoutes = previous; throw; }
            RefreshVpnUi();
        }

        void CommitRouteDraft()
        {
            var draft = cfg.PendingVpnRoutes;
            if (draft == null) return;
            var previous = VpnRouteDraft.Copy(cfg);
            draft.Apply(cfg);
            cfg.PendingVpnRoutes = null;
            try { cfg.Save(); }
            catch { previous.Apply(cfg); cfg.PendingVpnRoutes = draft; throw; }
        }

        async Task ApplyDraftNow()
        {
            if (busy || cfg.PendingVpnRoutes == null) return;
            CommitRouteDraft();
            await ApplyVpnChanges(false);
        }

        void RefreshRouteDraft()
        {
            bool editing = cfg.PendingVpnRoutes != null;
            E<FrameworkElement>("BtnVpnDefer").Visibility = editing ? Visibility.Collapsed : Visibility.Visible;
            E<FrameworkElement>("VpnDraftPanel").Visibility = editing ? Visibility.Visible : Visibility.Collapsed;
            E<Button>("BtnVpnDraftApply").IsEnabled = !busy;
            if (!editing) return;
            var changes = new List<string>();
            if (RouteEditMode != cfg.VpnMode)
                changes.Add(T(VpnInfo.ModeName(cfg.VpnMode)) + " → " + T(VpnInfo.ModeName(RouteEditMode)));
            foreach (var pair in new[] { Tuple.Create(RouteEditDomains, cfg.VpnDomains), Tuple.Create(RouteEditApps, cfg.VpnApps) })
            {
                changes.AddRange(pair.Item1.Except(pair.Item2, StringComparer.OrdinalIgnoreCase).Select(x => "+ " + x));
                changes.AddRange(pair.Item2.Except(pair.Item1, StringComparer.OrdinalIgnoreCase).Select(x => "− " + x));
            }
            changes.AddRange(PreviewWarnings());
            Text("VpnDraftSummary").Text = changes.Count == 0 ? T("Изменений пока нет") : string.Join(Environment.NewLine, changes);
        }

        int autoPolicyRevision;
        bool vpnAutoWaiting;
        DateTime? vpnAutoRetryAt;

        void RetryAutoSelection(bool immediate)
        {
            vpnAutoWaiting = true;
            vpnAutoRetryAt = immediate ? DateTime.UtcNow : DateTime.UtcNow.AddMinutes(1);
        }

        void CancelAutoWait()
        {
            autoPolicyRevision++;
            vpnAutoWaiting = false;
            vpnAutoRetryAt = null;
        }

        void RestartAutoWait()
        {
            bool pending = vpnAutoRetryAt.HasValue;
            CancelAutoWait();
            if (pending && cfg.VpnAutoBest) RetryAutoSelection(true);
        }

        async Task<int> PickAutoServer(int exclude = -1)
        {
            if (vpnPinging || vpnSpeedTesting) return -1;
            int policy = autoPolicyRevision;
            var previous = exclude < 0 ? null : cfg.VpnServers.ElementAtOrDefault(exclude);
            foreach (var pool in ServerList.AutoPools(cfg, cfg.VpnServers))
            {
                if (previous != null) pool.RemoveAll(s => s.Link == previous.Link);
                foreach (var batch in ServerList.RecoveryBatches(pool, vpnPing))
                {
                    if (policy != autoPolicyRevision || !cfg.VpnAutoBest || quitting || exiting) return -1;
                    await CheckVpnServers(batch, false);
                    if (policy != autoPolicyRevision || !cfg.VpnAutoBest || quitting || exiting) return -1;
                    var verified = batch.Where(s => PingOf(s) >= 0 && cfg.VpnServers.Contains(s) && !s.MissingFromSubscription).ToList();
                    int index = ServerHistory.Choose(verified, vpnPing, vpnHistory);
                    if (index >= 0)
                    {
                        vpnAutoWaiting = false;
                        return cfg.VpnServers.IndexOf(verified[index]);
                    }
                }
            }
            if (!vpnAutoWaiting) Notify("Нет ответа в пределах автовыбора. Ожидаю восстановления.");
            vpnAutoWaiting = true;
            return -1;
        }

        void ShowAutoPolicy()
        {
            var body = new StackPanel { Width = 460 };
            var dialog = Dialog.Host(window, T("Границы автовыбора"), body);
            body.Children.Add(AppProfileText(T("Подписка"), true));
            var sources = new ComboBox { MinHeight = 32 };
            var ids = new List<string> { null, "" };
            sources.Items.Add(T("Все серверы"));
            sources.Items.Add(T("Ручные ключи"));
            foreach (var feed in cfg.VpnSubscriptions)
            {
                sources.Items.Add(SubscriptionTitle(feed));
                ids.Add(feed.Id);
            }
            if (!ids.Contains(cfg.VpnAutoSource))
            {
                ids.Add(cfg.VpnAutoSource);
                sources.Items.Add(T("Подписка недоступна"));
            }
            sources.SelectedIndex = ids.IndexOf(cfg.VpnAutoSource);
            AddProfileField(body, sources);
            body.Children.Add(AppProfileText(T("Страны по названию профиля. Пустой выбор разрешает все страны.")));
            var countries = new WrapPanel();
            var codes = cfg.VpnServers.Select(s => Vpn.CountryCode(s.Name) ?? "").Union(cfg.VpnAutoCountries ?? new List<string>()).OrderBy(c => c);
            foreach (string code in codes)
            {
                countries.Children.Add(new CheckBox { Content = T(Vpn.CountryName(code) ?? (code == "" ? "Другие" : code)), Tag = code,
                    Margin = new Thickness(0, 5, 14, 5), IsChecked = cfg.VpnAutoCountries != null && cfg.VpnAutoCountries.Contains(code) });
            }
            body.Children.Add(new ScrollViewer { Content = countries, MaxHeight = 200, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            var fallback = new CheckBox { Content = T("Если никто не ответил, разрешить другие страны и подписки"),
                IsChecked = cfg.VpnAutoFallback, Margin = new Thickness(0, 14, 0, 8) };
            body.Children.Add(fallback);
            body.Children.Add(AppProfileText(T("Если резерв запрещён, при сбое лаунчер ждёт восстановления связи.")));
            var buttons = new WrapPanel();
            var save = AppProfileButton("Сохранить", true);
            buttons.Children.Add(save);
            save.Click += delegate
            {
                cfg.VpnAutoSource = ids[sources.SelectedIndex];
                cfg.VpnAutoCountries = countries.Children.OfType<CheckBox>().Where(c => c.IsChecked == true).Select(c => (string)c.Tag).ToList();
                cfg.VpnAutoFallback = fallback.IsChecked == true;
                cfg.Save();
                RestartAutoWait();
                RefreshVpnUi();
                dialog.Close();
            };
            var cancel = AppProfileButton("Отмена");
            cancel.Click += delegate { dialog.Close(); };
            buttons.Children.Add(cancel);
            body.Children.Add(buttons);
            dialog.ShowDialog();
        }
    }
}
