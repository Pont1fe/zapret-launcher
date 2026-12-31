// Порядок и выбор серверов VPN по последней проверке — без окна, чтобы это проверялось тестами.
// Решения общие для списка в окне, меню значка в трее, автовыбора и замера скорости.
// pings: ссылка → мс; -1 — сайт через сервер не открылся; Vpn.PingUdp — так не проверить (UDP, AmneziaWG); нет записи — не проверялся
using System.Collections.Generic;
using System.Linq;

namespace ZapretLauncher
{
    static class ServerList
    {
        internal const int Unconfirmed = -3;

        internal static bool Allowed(Config config, VpnServer server)
        {
            return (config.VpnAutoSource == null || config.VpnAutoSource == (server.SubscriptionId ?? "")) &&
                (config.VpnAutoCountries == null || config.VpnAutoCountries.Count == 0 ||
                 config.VpnAutoCountries.Contains(Vpn.CountryCode(server.Name) ?? ""));
        }

        internal static bool RequiresSelection(Config config, VpnServer server, bool automaticStart)
        {
            return config.VpnAutoBest && config.VpnServers.Count > 0 &&
                (automaticStart || (!config.VpnAutoFallback && (server == null || server.MissingFromSubscription || !Allowed(config, server))));
        }

        // Для подключения достаточно первой группы с ответом. Полный замер остаётся по кнопке.
        internal static IEnumerable<List<VpnServer>> RecoveryBatches(IEnumerable<VpnServer> pool, IDictionary<string, int> pings)
        {
            var ordered = pool.GroupBy(s => s.Link).Select(g => g.First()).OrderBy(s => Rank(Ping(pings, s))).ToList();
            for (int first = 0; first < ordered.Count; first += 10)
                yield return ordered.GetRange(first, System.Math.Min(10, ordered.Count - first));
        }

        internal static IEnumerable<List<VpnServer>> AutoPools(Config config, IEnumerable<VpnServer> servers)
        {
            var available = servers.Where(s => !s.MissingFromSubscription).ToList();
            var preferred = available.Where(s => Allowed(config, s)).ToList();
            yield return preferred;
            if (config.VpnAutoFallback) yield return available.Except(preferred).ToList();
        }

        internal static IEnumerable<List<VpnServer>> FailedCountries(IEnumerable<VpnServer> servers, IDictionary<string, int> results)
        {
            return servers.Where(s => !s.MissingFromSubscription && Vpn.CountryCode(s.Name) != null)
                .GroupBy(s => new { Source = s.SubscriptionId ?? "", Country = Vpn.CountryCode(s.Name) })
                .Where(g => g.All(s => Ping(results, s) == -1) &&
                    g.Select(s => VpnAppProfile.ServerId(s.Link)).Distinct().Skip(1).Any())
                .Select(g => g.ToList());
        }

        public static int? Ping(IDictionary<string, int> pings, VpnServer s) { int ms; return pings.TryGetValue(s.Link, out ms) ? ms : (int?)null; }

        // Место в списке: работающие по скорости, потом «без проверки», потом непроверенные, неработающие — в конце
        public static int Rank(int? ms)
        {
            if (!ms.HasValue) return 2000000;
            if (ms.Value >= 0) return ms.Value;
            return ms.Value == Vpn.PingUdp ? 1000000 : 3000000;
        }

        // Какие серверы показывать и в каком порядке. hideDead — скрыть неработающие; выбранный виден всегда
        public static List<int> Visible(IList<VpnServer> servers, IDictionary<string, int> pings, int selected, bool hideDead)
        {
            bool hiding = hideDead && servers.Any(s => Ping(pings, s) == -1);
            return Enumerable.Range(0, servers.Count)
                .Where(i => !hiding || i == selected || Ping(pings, servers[i]) != -1)
                .OrderBy(i => Rank(Ping(pings, servers[i]))).ThenBy(i => i).ToList();
        }

        // Самый быстрый из ответивших (UDP-серверы — после всех с замером); -1 — никто не ответил. exclude — кроме этого сервера
        public static int Best(IList<VpnServer> servers, IDictionary<string, int> pings, int exclude = -1)
        {
            return Enumerable.Range(0, servers.Count)
                .Where(i => i != exclude && !servers[i].MissingFromSubscription && (Ping(pings, servers[i]) >= 0 || Ping(pings, servers[i]) == Vpn.PingUdp))
                .OrderBy(i => Rank(Ping(pings, servers[i]))).ThenBy(i => i)
                .DefaultIfEmpty(-1).First();
        }

        // Для замера скорости: выбранный сервер и самые быстрые по проверке, всего не больше max.
        // Выбранный сервер проверяем даже после неудачного теста задержки. AmneziaWG тестовое ядро не поддерживает.
        public static List<int> SpeedCandidates(IList<VpnServer> servers, IDictionary<string, int> pings, int selected, int max)
        {
            return Enumerable.Range(0, servers.Count)
                .Where(i => !Awg.IsAwg(servers[i].Link) && (i == selected || Ping(pings, servers[i]) != -1))
                .OrderBy(i => i == selected ? -1 : Rank(Ping(pings, servers[i]))).ThenBy(i => i)
                .Take(max).ToList();
        }
    }
}
