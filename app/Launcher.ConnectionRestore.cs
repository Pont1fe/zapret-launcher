using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace ZapretLauncher
{
    partial class Launcher
    {
        // Один шаг назад в пределах этой сети и сеанса. Для сервера сохраняем только идентификатор.
        sealed class WorkingRoute
        {
            internal string ServerId, Source, Network, ProfileState;
            internal VpnRouteDraft Routes;
            internal DateTime Checked;

            internal bool Matches(Config config, VpnServer server)
            {
                return server != null && Source == server.SubscriptionId && ServerId == VpnAppProfile.ServerId(server.Link)
                    && Routes.Mode == config.VpnMode && Routes.Apps.SequenceEqual(config.VpnApps, StringComparer.OrdinalIgnoreCase)
                    && Routes.Domains.SequenceEqual(config.VpnDomains, StringComparer.OrdinalIgnoreCase);
            }
        }

        WorkingRoute goodRoute, olderRoute;
        string goodStrategy, olderStrategy, strategyNetwork;
        bool restoringConnection;

        void RememberGoodVpn()
        {
            if (CurrentServer == null || VpnSwitching || restoringConnection || !vpnRunning || vpnTrialPath != null) return;
            if (goodRoute != null && goodRoute.Network != ProfileNetwork) olderRoute = null;
            if (goodRoute != null && goodRoute.Network == ProfileNetwork && !goodRoute.Matches(cfg, CurrentServer)) olderRoute = goodRoute;
            goodRoute = new WorkingRoute {
                ServerId = VpnAppProfile.ServerId(CurrentServer.Link), Source = CurrentServer.SubscriptionId,
                Network = ProfileNetwork, Routes = VpnRouteDraft.Copy(cfg), Checked = DateTime.Now,
                ProfileState = ProfileServerFingerprint()
            };
        }

        void RememberGoodStrategy(string file)
        {
            if (restoringConnection || !Zapret.SafeStrategyName(file)) return;
            if (strategyNetwork != ProfileNetwork) goodStrategy = olderStrategy = null;
            strategyNetwork = ProfileNetwork;
            if (goodStrategy == file) return;
            olderStrategy = goodStrategy;
            goodStrategy = file;
        }

        WorkingRoute RestorePoint()
        {
            if (goodRoute == null || !cfg.VpnOn || cfg.PendingVpnRoutes != null || vpnTrialPath != null) return null;
            var point = goodRoute.Matches(cfg, CurrentServer) ? olderRoute : goodRoute;
            if (point == null || point.Network != ProfileNetwork || point.Matches(cfg, CurrentServer) ||
                point.ProfileState != ProfileServerFingerprint()) return null;
            return point;
        }

        string RestoreStrategy()
        {
            if (strategyNetwork != ProfileNetwork || goodStrategy == null) return null;
            string file = goodStrategy == cfg.Strategy ? olderStrategy : goodStrategy;
            return !string.IsNullOrEmpty(file) && file != cfg.Strategy ? file : null;
        }

        void UpdateRestoreButton()
        {
            var button = E<Button>("BtnRestoreConnection");
            bool available = cfg.TrialBackup != null ? cfg.TrialBackup.RestoreOnly != ConnectionParts.FullPreset :
                RestorePoint() != null || RestoreStrategy() != null;
            button.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
            button.IsEnabled = CanRestoreConnection();
        }

        bool CanRestoreConnection()
        {
            return !busy && !applyingPreset && !restoringConnection && !picking && !quitting && !exiting &&
                !vpnPinging && !vpnSpeedTesting && vpnTrialPath == null && subscriptionDownloads.Count == 0 &&
                (cfg.TrialBackup == null ? !VpnSwitching : cfg.TrialBackup.RestoreOnly != ConnectionParts.FullPreset);
        }

        async Task RestoreConnection()
        {
            if (!CanRestoreConnection()) return;
            if (cfg.TrialBackup != null)
            {
                if (Ask("Повторить восстановление прежних настроек?", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                    await RetryPresetRestore();
                return;
            }
            var point = RestorePoint();
            string strategy = RestoreStrategy();
            if (point == null && strategy == null) return;
            var targets = new List<string>();
            if (strategy != null)
            {
                if (!Zapret.SafeStrategyName(strategy) || !File.Exists(Paths.InZapret(strategy))) { Ask("Прежняя стратегия больше недоступна."); return; }
                targets.Add(T("Стратегия") + " · " + T(Zapret.Title(strategy)));
            }
            VpnServer target = null;
            if (point != null)
            {
                target = cfg.VpnServers.FirstOrDefault(s => !s.MissingFromSubscription && s.SubscriptionId == point.Source &&
                    VpnAppProfile.ServerId(s.Link) == point.ServerId);
                if (target == null || (cfg.VpnAutoBest && !cfg.VpnAutoFallback && !ServerList.Allowed(cfg, target)))
                {
                    Ask("Прежний сервер недоступен или исключён правилами автовыбора.");
                    return;
                }
                targets.Add(ServerTitle(target) + " · " + T(VpnInfo.ModeName(point.Routes.Mode)) + " · " + point.Checked.ToString("HH:mm"));
                targets.Add(T("Сайтов") + ": " + point.Routes.Domains.Count + " · " + T("Программ") + ": " + point.Routes.Apps.Count);
            }
            if (Ask(T("Вернуть проверенные настройки? Соединение может прерваться.") + "\n\n" + string.Join("\n", targets),
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            if (!CanRestoreConnection() || cfg.TrialBackup != null || point != RestorePoint() || strategy != RestoreStrategy() ||
                (target != null && (!cfg.VpnServers.Contains(target) || target.MissingFromSubscription ||
                    (cfg.VpnAutoBest && !cfg.VpnAutoFallback && !ServerList.Allowed(cfg, target))))) return;
            bool bypass = strategy != null && Zapret.Running;
            bool tunnel = target != null;
            if (bypass && Zapret.ServiceRunning) { Ask("Проверьте доступность стратегии и службу обхода."); return; }

            // Подписки и автовыбор не должны подменить выбранный сервер во время возврата.
            applyingPreset = restoringConnection = true;
            try
            {
                await RunBusy(async delegate
                {
                    try
                    {
                        await RestoreSavedConnection(strategy, target, point == null ? null : point.Routes,
                            tunnel ? (Func<Task>)StartRestoredVpn : null, bypass ? (Func<Task>)StartRestoredBypass : null,
                            () => VerifyRestoredConnection(tunnel, bypass));
                    }
                    catch (Exception ex)
                    {
                        Log.Write("VPN: " + Report.SanitizeVpn(ex.Message, cfg));
                        if (!quitting && !exiting) Ask(cfg.TrialBackup == null ?
                            "Не удалось вернуть рабочие настройки. Проверьте состояние подключения и журнал." :
                            "Возврат не завершён. Повторите восстановление.");
                    }
                }, T("Применяю настройки…"));
            }
            finally
            {
                applyingPreset = restoringConnection = false;
                if (!quitting && !exiting)
                {
                    if (strategy != null) UpdateStrategyList();
                    RefreshVpnUi();
                    UpdateRestoreButton();
                }
            }
        }

        // Записываем цель и точку возврата атомарно. Удаляем снимок только после проверки связи.
        async Task RestoreSavedConnection(string strategy, VpnServer target, VpnRouteDraft routes,
            Func<Task> startTunnel, Func<Task> startBypass, Func<Task> verify)
        {
            if (quitting || exiting || cfg.TrialBackup != null) return;
            var backup = ConnectionPreset.Capture(cfg, cfg.SelectedPreset);
            backup.Draft = cfg.PendingVpnRoutes;
            if (strategy != null) backup.RestoreOnly |= ConnectionParts.Strategy;
            if (target != null) backup.RestoreOnly |= ConnectionParts.Vpn;
            else backup.Source = backup.Server = null;
            if (backup.RestoreOnly == ConnectionParts.FullPreset || !backup.Valid() ||
                (target != null && (!cfg.VpnServers.Contains(target) || routes == null || !routes.Valid())))
                throw new InvalidOperationException(T("Невозможно создать точку возврата."));

            bool saved = false;
            Func<Task> undoTunnel = null, undoBypass = null;
            Exception failure = null;
            try
            {
                cfg.TrialBackup = backup;
                if (strategy != null) cfg.Strategy = strategy;
                if (target != null)
                {
                    cfg.VpnSelected = cfg.VpnServers.IndexOf(target);
                    routes.Apply(cfg);
                }
                cfg.Save();
                saved = true;
                if (startTunnel != null) { undoTunnel = startTunnel; await startTunnel(); }
                if (!quitting && !exiting && startBypass != null) { undoBypass = startBypass; await startBypass(); }
                if (!quitting && !exiting) await verify();
                if (!quitting && !exiting) { ClearTrialBackup(); return; }
            }
            catch (Exception error) { failure = error; }

            backup.Apply(cfg);
            if (!saved) { cfg.TrialBackup = null; throw failure; }
            // При закрытии оставляем снимок для следующего запуска. Запускаем только затронутые компоненты.
            try { cfg.Save(); }
            catch (Exception error) { Log.Write("VPN: " + Report.SanitizeVpn(error.Message, cfg)); }
            if (quitting || exiting) return;
            try { await FinishConnectionRollback(undoTunnel, undoBypass, verify); }
            catch (Exception error) { throw new AggregateException(failure, error); }
            throw failure;
        }

        async Task FinishConnectionRollback(Func<Task> startTunnel, Func<Task> startBypass, Func<Task> verify)
        {
            // При сбое одного компонента всё равно пробуем вернуть второй.
            Exception failure = null;
            try { if (startTunnel != null) await startTunnel(); }
            catch (Exception error) { failure = error; }
            if (quitting || exiting) return;
            try { if (startBypass != null) await startBypass(); }
            catch (Exception error) { failure = failure == null ? error : new AggregateException(failure, error); }
            if (failure != null) throw failure;
            if (quitting || exiting) return;
            await verify();
            if (!quitting && !exiting) ClearTrialBackup();
        }

        async Task StartRestoredVpn()
        {
            vpnRouteRevision++;
            autoPolicyRevision++;
            cfg.VpnOn = true;
            await StartVpnOrLock(true);
            if (vpnLocked || !vpnRunning || VpnSwitching || !Vpn.Running)
                throw new InvalidOperationException(T("Не удалось подключить сервер профиля."));
        }

        async Task StartRestoredBypass()
        {
            string expected = cfg.Strategy;
            if (!Zapret.SafeStrategyName(expected) || !File.Exists(Paths.InZapret(expected)) || Zapret.ServiceRunning)
                throw new InvalidOperationException(T("Проверьте доступность стратегии и службу обхода."));
            await StartBypass(true);
            if (cfg.Strategy != expected || !Zapret.Running) throw new InvalidOperationException(T("Обход не запустился."));
            siteResults = null;
            siteCheckDue = DateTime.Now.AddSeconds(4);
        }

        async Task VerifyRestoredConnection(bool tunnel, bool bypass)
        {
            int session = vpnHealthGeneration;
            if (tunnel && await Vpn.VerifyTraffic() < 0)
                throw new InvalidOperationException(T("Проверочный запрос через VPN не прошёл."));
            if (quitting || exiting) return;
            if (bypass)
            {
                var replies = await Sites.Test(cfg.Telegram, true, 4);
                if (!Zapret.Running || !replies.Any(r => r.Name == Sites.Control && r.Available) ||
                    replies.Any(r => !r.Available && r.Name != Sites.Control && !cfg.BlockedSites.Contains(r.Name) && !SiteViaVpn(r.Name)))
                    throw new InvalidOperationException(T("Сайты не открываются."));
            }
            if (tunnel && (session != vpnHealthGeneration || VpnSwitching || !vpnRunning || !Vpn.Running || vpnLocked))
                throw new InvalidOperationException(T("Не удалось подключить сервер профиля."));
        }

        IEnumerable<string> PreviewWarnings()
        {
            foreach (var profile in ActiveAppProfiles())
                if (DirectConflict(profile, RouteEditApps, cfg.VpnKillSwitch, cfg.VpnProtectedApps))
                    yield return Path.GetFileName(profile.App) + " · " + T("Профиль задаёт прямой выход. Проверьте конфликт правил.");
        }
    }
}
