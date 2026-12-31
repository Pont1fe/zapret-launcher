using System;
using System.Collections.Generic;
using System.Linq;

namespace ZapretLauncher
{
    public sealed class VpnSubscription
    {
        public string Id { get; set; }
        public string Url { get; set; }
        public string Info { get; set; }
        public string Updated { get; set; }
        public string Warned { get; set; }
        // Older settings did not record which servers came from the subscription.
        public bool Legacy { get; set; }

        internal string Host { get { Uri uri; return Uri.TryCreate(Url, UriKind.Absolute, out uri) ? uri.Host : ""; } }

        internal bool IsStale(DateTime now, double hours)
        {
            DateTime updated;
            return !DateTime.TryParse(Updated, out updated) || (now - updated).TotalHours >= hours;
        }

        // Внутри одной подписки сначала сопоставляем полную ссылку. Метку можно
        // игнорировать, только если в оставшейся группе одна пара.
        internal static Dictionary<VpnServer, VpnServer> MatchServers(IEnumerable<VpnServer> previous, IEnumerable<VpnServer> incoming)
        {
            var byLink = incoming.GroupBy(s => s.Link, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => new Queue<VpnServer>(g), StringComparer.Ordinal);
            var matches = new Dictionary<VpnServer, VpnServer>();
            var unmatched = new List<VpnServer>();
            foreach (var item in previous)
            {
                Queue<VpnServer> exact;
                if (item.Link != null && byLink.TryGetValue(item.Link, out exact) && exact.Count > 0) matches[item] = exact.Dequeue();
                else unmatched.Add(item);
            }
            var remaining = byLink.Values.SelectMany(q => q).ToLookup(s => VpnAppProfile.ServerId(s.Link));
            foreach (var pair in unmatched.GroupBy(s => VpnAppProfile.ServerId(s.Link)))
            {
                if (pair.Key == null || pair.Count() != 1) continue;
                var options = remaining[pair.Key];
                if (options.Count() == 1) matches[pair.First()] = options.First();
            }
            return matches;
        }

        internal void ReplaceServers(Config cfg, List<VpnServer> servers)
        {
            VpnServer selected = cfg.VpnServers.ElementAtOrDefault(cfg.VpnSelected);
            var links = new HashSet<string>(servers.Select(s => s.Link), StringComparer.Ordinal);
            var previous = cfg.VpnServers.Where(s => s.SubscriptionId == Id || (Legacy &&
                string.IsNullOrEmpty(s.SubscriptionId) && !Awg.IsAwg(s.Link) && links.Contains(s.Link))).ToList();
            var matches = MatchServers(previous, servers);
            VpnServer replacement;
            if (selected != null && matches.TryGetValue(selected, out replacement)) selected = replacement;
            int index = cfg.VpnServers.FindIndex(s => s.SubscriptionId == Id);
            cfg.VpnServers.RemoveAll(s => s.SubscriptionId == Id || (Legacy &&
                string.IsNullOrEmpty(s.SubscriptionId) && !Awg.IsAwg(s.Link) && links.Contains(s.Link)));
            // Личное имя переносим только внутри подписки, без старых ручных ключей Legacy.
            var originals = matches.ToDictionary(pair => pair.Value, pair => pair.Key);
            foreach (VpnServer server in servers)
            {
                VpnServer original;
                originals.TryGetValue(server, out original);
                server.Alias = original != null && original.SubscriptionId == Id ? original.Alias : null;
                server.Favorite = original != null && original.Favorite;
                server.SubscriptionId = Id;
            }
            cfg.VpnServers.InsertRange(index < 0 ? cfg.VpnServers.Count : Math.Min(index, cfg.VpnServers.Count), servers);
            if (cfg.VpnOn && selected != null && selected.SubscriptionId == Id &&
                !servers.Contains(selected))
            {
                selected.MissingFromSubscription = true;
                cfg.VpnServers.Insert(Math.Max(0, Math.Min(index, cfg.VpnServers.Count)), selected);
            }
            Legacy = false;
            cfg.VpnSelected = Selection(cfg.VpnServers, selected);
        }

        internal static int Selection(List<VpnServer> servers, VpnServer selected)
        {
            if (selected == null) return 0;
            int index = servers.IndexOf(selected);
            if (index < 0) index = servers.FindIndex(s => s.SubscriptionId == selected.SubscriptionId && s.Link == selected.Link);
            if (index < 0) index = servers.FindIndex(s => s.Link == selected.Link);
            return Math.Max(0, index);
        }
    }
}
