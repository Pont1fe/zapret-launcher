using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace ZapretLauncher
{
    public sealed class VpnAppProfile
    {
        public string App { get; set; }
        public string Server { get; set; }
        public bool RequireExpectedIp { get; set; }
        public string ExpectedIp { get; set; }
        public string Network { get; set; }

        internal const string Direct = "direct";

        internal static string ServerId(string link)
        {
            if (string.IsNullOrEmpty(link)) return null;
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(link.Split('#')[0]))).Replace("-", "");
        }

        internal static VpnAppProfile[] Active(IEnumerable<VpnAppProfile> profiles, string network)
        {
            return (profiles ?? Enumerable.Empty<VpnAppProfile>())
                .Where(profile => profile != null && Routes.IsAppPath(profile.App) &&
                    (string.IsNullOrEmpty(profile.Network) || profile.Network == network))
                .OrderByDescending(profile => !string.IsNullOrEmpty(profile.Network))
                .GroupBy(profile => profile.App, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First()).ToArray();
        }

        internal bool MustBlock(string observed)
        {
            return RequireExpectedIp && Server != Direct && (observed == null || NormalizeIp(ExpectedIp ?? "") != observed);
        }

        internal static string NormalizeIp(string text)
        {
            IPAddress value;
            if (!IPAddress.TryParse(text, out value) || IPAddress.IsLoopback(value) ||
                (text.IndexOf('.') < 0 && text.IndexOf(':') < 0) || text.IndexOf('%') >= 0) return null;
            return (value.IsIPv4MappedToIPv6 ? value.MapToIPv4() : value).ToString();
        }
    }

    partial class Vpn
    {
        internal sealed class RouteResult
        {
            internal readonly VpnServer Server;
            internal readonly int Milliseconds;
            internal RouteResult(VpnServer server, int ms) { Server = server; Milliseconds = ms; }
        }

        internal static bool SupportsAppProfile(VpnServer server)
        {
            return server != null && !server.MissingFromSubscription && !string.IsNullOrWhiteSpace(server.Link) && !Awg.IsAwg(server.Link) && !NeedsXray(server.Link);
        }

        internal sealed class ProfileProbe
        {
            internal readonly int Port;
            internal readonly string Secret;
            internal readonly Dictionary<string, string> Routes;
            internal ProfileProbe(int port, string secret, Dictionary<string, string> routes)
            { Port = port; Secret = secret; Routes = routes; }
        }

        static ProfileProbe activeProfileProbe;

        static Dictionary<string, object> LocalHttpInbound(string tag, int port)
        {
            return new Dictionary<string, object> { { "type", "http" }, { "tag", tag },
                { "listen", "127.0.0.1" }, { "listen_port", port } };
        }

        static Dictionary<string, object> InboundRoute(string inbound, string outbound)
        {
            return new Dictionary<string, object> { { "inbound", new[] { inbound } }, { "outbound", outbound } };
        }

        internal static async Task<RouteResult[]> CompareRoutes(IList<VpnServer> servers, Func<Func<string, Task<string>>, Task<int>> probe)
        {
            await InstallTestCores(servers);
            var tested = new List<int>();
            var xrays = new List<Process>();
            var inbounds = new List<object>();
            var rules = new List<object>();
            var ports = new Dictionary<int, int>();
            Process core = null;
            string config = "app-route-" + Guid.NewGuid().ToString("N") + ".json";
            try
            {
                var outbounds = TestOutbounds(servers, tested, xrays);
                tested.Insert(0, -1);
                var listeners = new List<System.Net.Sockets.TcpListener>();
                int api;
                string secret = Guid.NewGuid().ToString("N");
                try
                {
                    foreach (int index in tested)
                    {
                        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
                        listeners.Add(listener);
                        listener.Start();
                        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                        string tag = "route" + (index + 1);
                        ports.Add(index, port);
                        var inbound = LocalHttpInbound(tag, port);
                        inbound["users"] = new[] { new { username = tag, password = secret } };
                        inbounds.Add(inbound);
                        rules.Add(InboundRoute(tag, index == -1 ? "direct" : "s" + index));
                    }
                    api = FreePort();
                }
                finally { foreach (var listener in listeners) listener.Stop(); }
                core = StartTestCore(config, TestConfig(outbounds, inbounds, rules, api, secret));
                if (!await WaitTestCore(core, api, secret))
                    throw new InvalidOperationException(I18n.T("Не удалось запустить проверку маршрутов."));
                return await Task.WhenAll(tested.Select(async index =>
                {
                    int milliseconds = await probe(url => RouteGet(ports[index], "route" + (index + 1), secret, url));
                    return new RouteResult(index == -1 ? null : servers[index], milliseconds);
                }));
            }
            finally
            {
                StopTestCore(core);
                KillAll(xrays);
                try { File.Delete(Path.Combine(Dir, config)); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }

        static async Task<string> RouteGet(int port, string user, string password, string url)
        {
            // The system curl client sends proxy Basic credentials on the first CONNECT.
            string curl = Path.Combine(Environment.SystemDirectory, "curl.exe");
            if (!File.Exists(curl)) throw new InvalidOperationException(I18n.T("Для проверки маршрутов требуется curl.exe в Windows."));
            var start = new ProcessStartInfo(curl, "-q --silent --fail --compressed --max-time 8 --max-filesize 4194304 --config -")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8
            };
            using (var process = Process.Start(start))
            {
                var receive = process.StandardOutput.ReadToEndAsync();
                try
                {
                    using (var input = process.StandardInput)
                    {
                        input.WriteLine("url = \"" + new Uri(url).AbsoluteUri.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"");
                        input.WriteLine("proxy = \"http://127.0.0.1:" + port + "\"");
                        input.WriteLine("noproxy = \"\"");
                        input.WriteLine("proxy-basic");
                        input.WriteLine("proxy-user = \"" + user + ":" + password + "\"");
                    }
                    if (await Task.WhenAny(receive, Task.Delay(10000)) != receive) return null;
                    string output = await receive;
                    return process.WaitForExit(1000) && process.ExitCode == 0 ? output : null;
                }
                finally { if (!process.HasExited) try { process.Kill(); } catch (InvalidOperationException) { } }
            }
        }

        internal static async Task<int> ProbeSteam(Func<string, Task<string>> get)
        {
            var clock = Stopwatch.StartNew();
            string html = await get("https://store.steampowered.com/");
            var assets = SteamAssets(html);
            if (assets.Length != 2) return -1;
            string[] loaded = await Task.WhenAll(assets.Select(get));
            return loaded.All(value => !string.IsNullOrEmpty(value)) ? (int)clock.ElapsedMilliseconds : -1;
        }


        internal static string[] SteamAssets(string html)
        {
            var urls = Regex.Matches(html ?? "", @"(?:(?:https:)?//)[a-z0-9.-]+\.steamstatic\.com/[^""'\s<>]+\.(?:css|js)(?:\?[^""'\s<>]*)?",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant).Cast<Match>()
                .Select(match => WebUtility.HtmlDecode(match.Value.StartsWith("//") ? "https:" + match.Value : match.Value)).ToArray();
            return new[] { ".css", ".js" }.Select(ext => urls.FirstOrDefault(url => url.Split('?')[0].EndsWith(ext, StringComparison.OrdinalIgnoreCase)))
                .Where(url => url != null).ToArray();
        }

        internal static async Task<string> ReadProfileExit(string path)
        {
            var probe = activeProfileProbe;
            string user;
            if (probe == null || !probe.Routes.TryGetValue(path, out user)) return null;
            string text = await RouteGet(probe.Port, user, probe.Secret, "https://www.cloudflare.com/cdn-cgi/trace");
            if (text == null || probe != activeProfileProbe) return null;
            var ip = text.Split('\n').FirstOrDefault(value => value.StartsWith("ip=", StringComparison.Ordinal));
            return ip == null ? null : VpnAppProfile.NormalizeIp(ip.Substring(3).Trim());
        }


        internal static ProfileProbe AddAppProfiles(IEnumerable<VpnAppProfile> profiles, IList<VpnServer> servers, int port,
            string secret, List<object> rules, List<object> outbounds, List<object> endpoints, List<object> inbounds)
        {
            var used = new Dictionary<string, string>();
            var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var profile in profiles)
            {
                var match = new Dictionary<string, object> { { "process_path", new[] { profile.App } } };
                string tag;
                if (profile.Server == VpnAppProfile.Direct) tag = "direct";
                else if (profile.Server == null || !used.TryGetValue(profile.Server, out tag))
                {
                    var server = servers.FirstOrDefault(item => SupportsAppProfile(item) && VpnAppProfile.ServerId(item.Link) == profile.Server);
                    if (server == null) tag = null;
                    else
                    {
                        try
                        {
                            bool wireGuard = WireGuard.IsLink(server.Link);
                            var outbound = wireGuard ? WireGuard.FromLink(server.Link) : BuildOutbound(server.Link);
                            tag = "app-out-" + used.Count;
                            outbound["tag"] = tag;
                            (wireGuard ? endpoints : outbounds).Add(outbound);
                            used.Add(profile.Server, tag);
                        }
                        catch (Exception) { tag = null; }
                    }
                }
                if (tag == null) match["action"] = "reject";
                else match["outbound"] = tag;
                rules.Add(match);
                if (tag != null && tag != "direct") paths[profile.App] = tag;
            }
            if (paths.Count == 0 || port == 0) return null;
            const string inbound = "app-exit-check";
            var http = LocalHttpInbound(inbound, port);
            http["users"] = used.Values.Select(tag => new { username = tag, password = secret }).ToArray();
            inbounds.Add(http);
            foreach (string tag in used.Values)
            {
                var rule = InboundRoute(inbound, tag);
                rule["auth_user"] = new[] { tag };
                rules.Insert(0, rule);
            }
            return new ProfileProbe(port, secret, paths);
        }
    }
}
