using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace ZapretLauncher
{
    partial class Launcher
    {
        readonly HashSet<string> pendingFeedReviews = new HashSet<string>();

        internal static bool LargeRemoval(int total, int removed)
        {
            return total > 0 && removed * 2 >= total;
        }

        bool ReviewFeed(VpnSubscription feed, List<VpnServer> found, bool manual)
        {
            var old = cfg.VpnServers.Where(s => s.SubscriptionId == feed.Id).ToList();
            var incoming = new HashSet<string>(found.Select(s => VpnAppProfile.ServerId(s.Link)));
            if (incoming.Count == 0 || incoming.Contains(null))
            {
                Text("VpnInfo").Text = T("Список пуст. Сохранены прежние серверы.");
                return false;
            }
            if (old.Count == 0) return true;
            var matches = VpnSubscription.MatchServers(old, found);
            var removed = old.Where(s => !matches.ContainsKey(s)).ToList();
            bool ambiguous = removed.Any(s => incoming.Contains(VpnAppProfile.ServerId(s.Link)));
            var pinned = new HashSet<string>(cfg.VpnAppProfiles.Where(p => p != null).Select(p => p.Server));
            foreach (var preset in cfg.ConnectionPresets) pinned.Add(preset.Server);
            var important = removed.Where(s => s.Favorite || s == CurrentServer || pinned.Contains(VpnAppProfile.ServerId(s.Link))).ToList();
            if (!manual && !ambiguous && !LargeRemoval(old.Count, removed.Count) && important.Count == 0) return true;
            var summary = (ambiguous ? T("Несколько серверов с одинаковыми параметрами. Проверьте выбор вручную.") + "\n" : "") +
                SubscriptionTitle(feed) + " · " + old.Count + " → " + found.Count +
                "\n" + T("Добавлено") + ": " + (found.Count - matches.Count) + " · " + T("Исчезло") + ": " + removed.Count +
                "\n" + T("Исчезнут избранные, выбранные или закреплённые серверы") + ": " + important.Count +
                "\n" + string.Join("\n", important.Take(8).Select(ServerTitle));
            if (!manual)
            {
                Text("VpnInfo").Text = summary;
                if (pendingFeedReviews.Add(feed.Id)) Notify(T("Список сохранён. Проверьте обновление подписки вручную.") + " · " + feed.Host);
                return false;
            }
            return Ask(summary + "\n\n" + T("Применить изменения подписки?"), MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;
        }
    }
}
