// Встроенный VPN-клиент: ядро sing-box (SagerNet), ваш сервер или подписка.
// Умная маршрутизация: через VPN идут только выбранные сайты и программы, остальное — напрямую (и через zapret)
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace ZapretLauncher
{
    public class VpnServer
    {
        public string Name { get; set; }
        public string Alias { get; set; }
        public string Link { get; set; }
        public string SubscriptionId { get; set; }
        public bool Favorite { get; set; }
        public bool MissingFromSubscription { get; set; }
    }

    static partial class Vpn
    {
        public const string Repo = "SagerNet/sing-box";
#if TEST_BUILD
        public const string InterfaceName = "ZapretVPN-Test";
#else
        public const string InterfaceName = "ZapretVPN";
#endif
        public static readonly string Dir = Path.Combine(Paths.Root, "vpn");
        static readonly VpnCoreSlot SingBoxCore = new VpnCoreSlot(Path.Combine(Dir, "sing-box.exe"), Path.Combine(Dir, "version.txt"));
        public static string Exe { get { return SingBoxCore.Exe; } }
        public static readonly string ConfigFile = Path.Combine(Dir, "config.json");
        public static readonly string LogFile = Path.Combine(Dir, "sing-box.log");
        static readonly string[] Schemes = { "vless://", "vmess://", "trojan://", "ss://", "hysteria2://", "hy2://", "tuic://", "anytls://", WireGuard.Scheme, Awg.Scheme };

        public static string Version { get { return SingBoxCore.Version; } }

        public static Process[] Processes()
        {
            lock (testCoreGate)
                return Process.GetProcessesByName("sing-box").Where(p => !testCores.ContainsKey(p.Id) && Util.ProcessAt(p, Exe)).ToArray();
        }

        // sing-box работает (а если его выход — туннель AmneziaWG, то и туннель) или туннель AmneziaWG «весь трафик»
        public static bool Running { get { return TunnelReady() && ((Processes().Length > 0 && !Awg.ChainBroken && !File.Exists(LockMarker)) || Awg.Running); } }

        // Когда запущено ядро — для «Подключено 1:23:45» после перезапуска лаунчера
        public static DateTime? StartedAt()
        {
            try { Process p = Processes().FirstOrDefault(); return p == null ? Awg.StartedAt() : p.StartTime; } catch { return null; }
        }

        static string Asset { get { return Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE") == "ARM64" ? "-windows-arm64.zip" : "-windows-amd64.zip"; } }

        public static Task<Release> Latest()
        {
            return Util.LatestRelease(Repo, n => n.StartsWith("sing-box-") && n.EndsWith(Asset) && !n.Contains("legacy"));
        }

        internal static Task EnsureInstalled()
        {
            if (Version != null) return Task.FromResult(0);
            return SingBoxCore.InstallIfNeeded(version => version == null,
                async () => await InstallCore(await Latest(), null, null));
        }

        public static Task Install(Release release, Func<Task> stop = null, Func<Task> start = null)
        {
            return SingBoxCore.InstallIfNeeded(version => version == null || Util.TestNewer(release.Version, version),
                () => InstallCore(release, stop, start));
        }

        static async Task InstallCore(Release release, Func<Task> stop, Func<Task> start)
        {
            Log.Write("Скачиваю ядро VPN sing-box " + release.Version + "...");
            string tmp = Path.Combine(Paths.Root, "vpn-download");
            if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
            Directory.CreateDirectory(tmp);
            string zip = Path.Combine(tmp, "sing-box.zip");
            await Util.Download(release, zip);
            string extracted = Path.Combine(tmp, "x");
            await Task.Run(() => ZipFile.ExtractToDirectory(zip, extracted));
            string exe = Directory.GetFiles(extracted, "sing-box.exe", SearchOption.AllDirectories).FirstOrDefault();
            if (exe == null) throw new Exception("В архиве sing-box нет sing-box.exe — установка отменена");
            InstallDirectorySecurity.CreatePrivateDirectory(Dir);
            await SingBoxCore.Publish(Path.GetDirectoryName(exe), release.Version, stop, start);
            try { Directory.Delete(tmp, true); } catch { }
            Log.Write("Установлено ядро VPN sing-box " + release.Version);
        }

        // ---------- Ссылки и подписки ----------
        public static bool IsLink(string s) { return Schemes.Any(x => s.StartsWith(x, StringComparison.OrdinalIgnoreCase)); }

        // Текст со ссылками (по одной в строке) или адрес подписки → список серверов
        public static Task<List<VpnServer>> Parse(string text) { return Parse(text, null); }

        public static async Task<List<VpnServer>> Parse(string text, Action<string> receiveInfo)
        {
            text = (text ?? "").Trim();
            if (Awg.LooksLikeConf(text)) return new List<VpnServer> { WireGuard.Import(text, null) };   // вставили содержимое файла AmneziaWG
            bool subscription = text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || text.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
            if (subscription) text = DecodeSubscription(await FetchSubscription(text, receiveInfo));
            else text = SubFormats.ToLinks(text) ?? text;   // вставили содержимое подписки Clash или JSON
            List<VpnServer> list = new List<VpnServer>();
            Exception firstError = null;
            string[] links = text.Split(new[] { '\r', '\n', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).Where(IsLink).ToArray();
            foreach (string link in links)
            {
                // ссылку, которую не разобрать, отбрасываем: один вставленный ключ — сразу с понятной ошибкой,
                // а в подписке или списке — молча, чтобы один сервер с неподдерживаемым транспортом не ломал остальные
                try { if (Awg.IsAwg(link)) Awg.Check(Awg.ConfOf(link)); else if (WireGuard.IsLink(link)) WireGuard.FromLink(link); else BuildOutbound(link); }
                catch (Exception e) { if (!subscription && links.Length == 1) throw; if (firstError == null) firstError = e; continue; }
                list.Add(new VpnServer { Name = NameOf(link), Link = link });
            }
            if (list.Count == 0 && firstError != null) throw firstError;
            int skipped = links.Length - list.Count;
            if (skipped > 0) Log.Write("VPN: пропущены серверы, которые лаунчер не поддерживает: " + skipped + " (" + firstError.Message + ")");
            if (list.Count == 0)
            {
                if (text.StartsWith("happ://"))
                    throw new Exception("Это зашифрованная ссылка Happ — её может открыть только Happ. Попросите у провайдера обычную ссылку подписки или ключ vless://");
                // vpn:// — ключ AmneziaVPN: у Amnezia Premium в нём только токен для их закрытого сервиса, а протокол — AmneziaWG
                if (text.StartsWith("vpn://", StringComparison.OrdinalIgnoreCase))
                    throw new Exception("Это ключ AmneziaVPN — сам ключ лаунчер открыть не может. В приложении Amnezia откройте подписку → «Файлы конфигурации», скачайте файл нужной страны и добавьте его кнопкой «Файл .conf…»");
                throw new Exception("Не нашёл ни одной ссылки на сервер (vless://, vmess://, trojan://, ss://, hysteria2://, tuic://, anytls://)");
            }
            return list;
        }

        // Подписка — обычно base64 со списком ссылок, иногда сразу список, а у некоторых провайдеров — Clash (YAML) или JSON
        static string DecodeSubscription(string body)
        {
            string t = body.Trim();
            if (IsLink(t.Split('\n')[0].Trim())) return t;
            string b = B64(t.Replace("\r", "").Replace("\n", ""));
            if (b != null && b.Split('\n').Any(l => IsLink(l.Trim()))) return b;
            string converted = SubFormats.ToLinks(t);
            if (converted == "") throw new Exception("В подписке нет серверов, которые лаунчер умеет подключать (vless, vmess, trojan, shadowsocks без плагина, hysteria2, tuic)");
            if (converted != null) return converted;
            if (t.StartsWith("{") || t.StartsWith("[") || t.StartsWith("proxies:")) throw new Exception("Не удалось прочитать подписку в формате JSON/Clash");
            return t;
        }

        static string B64(string s)
        {
            try
            {
                s = s.Trim().Replace('-', '+').Replace('_', '/');
                while (s.Length % 4 != 0) s += "=";
                return Encoding.UTF8.GetString(Convert.FromBase64String(s));
            }
            catch { return null; }
        }

        static string NameOf(string link)
        {
            if (link.StartsWith("vmess://", StringComparison.OrdinalIgnoreCase))
            {
                Dictionary<string, object> j = VmessJson(link);
                object ps;
                if (j != null && j.TryGetValue("ps", out ps) && ps is string && ((string)ps).Length > 0) return (string)ps;
            }
            int hash = link.IndexOf('#');
            if (hash >= 0 && hash < link.Length - 1) return Uri.UnescapeDataString(link.Substring(hash + 1).Replace('+', ' '));
            try { Uri u = new Uri(link.Split('#')[0]); return u.Port > 0 ? u.Host + ":" + u.Port : u.Host; } catch { return link.Split(':')[0]; }
        }

        static Dictionary<string, object> VmessJson(string link)
        {
            string json = B64(link.Substring(8).Split('#')[0]);
            return json == null ? null : new JavaScriptSerializer().DeserializeObject(json) as Dictionary<string, object>;
        }

        static Dictionary<string, string> Query(Uri u)
        {
            Dictionary<string, string> q = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string part in u.Query.TrimStart('?').Split('&'))
            {
                if (part.Length == 0) continue;
                string[] kv = part.Split(new[] { '=' }, 2);
                q[Uri.UnescapeDataString(kv[0])] = kv.Length > 1 ? Uri.UnescapeDataString(kv[1].Replace('+', ' ')) : "";
            }
            return q;
        }

        static string Get(Dictionary<string, string> q, string key, string def = "") { string v; return q.TryGetValue(key, out v) && v.Length > 0 ? v : def; }
        static string S(Dictionary<string, object> d, string key) { object v; return d.TryGetValue(key, out v) && v != null ? Convert.ToString(v) : ""; }

        // ---------- Xray для ключей с транспортом xhttp (sing-box его не умеет) ----------
        // sing-box держит VPN-адаптер и маршрутизацию, а трафик такого сервера отдаёт локальному Xray (SOCKS на 127.0.0.1)
        public const string XrayRepo = "XTLS/Xray-core";
        static readonly VpnCoreSlot XrayCore = new VpnCoreSlot(Path.Combine(Dir, "xray.exe"), Path.Combine(Dir, "xray-version.txt"));
        public static string XrayExe { get { return XrayCore.Exe; } }
        static readonly string XrayConfig = Path.Combine(Dir, "xray.json");
        static int xrayPort;

        public static string XrayVersion { get { return XrayCore.Version; } }

        public static bool NeedsXray(string link)
        {
            if (!link.StartsWith("vless://", StringComparison.OrdinalIgnoreCase)) return false;
            try
            {
                string t = Get(Query(new Uri(link.Split('#')[0])), "type").ToLowerInvariant();
                return t == "xhttp" || t == "splithttp";
            }
            catch { return false; }
        }

        public static Task<Release> XrayLatest()
        {
            string asset = Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE") == "ARM64" ? "Xray-windows-arm64-v8a.zip" : "Xray-windows-64.zip";
            return Util.LatestRelease(XrayRepo, n => n == asset);
        }

        public static async Task InstallXray(Release release, Func<Task> stop = null, Func<Task> start = null)
        {
            Log.Write("Скачиваю ядро Xray " + release.Version + " для серверов с транспортом xhttp...");
            string tmp = Path.Combine(Paths.Root, "xray-download");
            if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
            Directory.CreateDirectory(tmp);
            string zip = Path.Combine(tmp, "xray.zip");
            await Util.Download(release, zip);
            await Task.Run(() => ZipFile.ExtractToDirectory(zip, Path.Combine(tmp, "x")));
            string exe = Directory.GetFiles(Path.Combine(tmp, "x"), "xray.exe", SearchOption.AllDirectories).FirstOrDefault();
            if (exe == null) throw new Exception("В архиве Xray нет xray.exe — установка отменена");
            InstallDirectorySecurity.CreatePrivateDirectory(Dir);
            await XrayCore.Publish(Path.GetDirectoryName(exe), release.Version.TrimStart('v'), stop, start);
            try { Directory.Delete(tmp, true); } catch { }
            Log.Write("Установлено ядро Xray " + release.Version);
        }

        // Конфигурация Xray: SOCKS на 127.0.0.1:port → сервер vless с транспортом xhttp
        public static string BuildXrayConfig(string link, int port)
        {
            return XrayClientConfig(link, port, false);
        }

        static string XrayClientConfig(string link, int port, bool probeTcp)
        {
            Uri u = new Uri(link.Split('#')[0]);
            Dictionary<string, string> q = Query(u);
            string host = u.Host.Trim('[', ']');
            Dictionary<string, object> user = new Dictionary<string, object> { { "id", Uri.UnescapeDataString(u.UserInfo) }, { "encryption", Get(q, "encryption", "none") } };
            if (Get(q, "flow").Length > 0) user["flow"] = Get(q, "flow");
            string security = Get(q, "security", "none").ToLowerInvariant();
            Dictionary<string, object> stream = new Dictionary<string, object> { { "network", "xhttp" }, { "security", security } };
            if (security == "reality")
                stream["realitySettings"] = new Dictionary<string, object>
                {
                    { "serverName", Get(q, "sni", host) }, { "fingerprint", Get(q, "fp", "chrome") }, { "publicKey", Get(q, "pbk") },
                    { "shortId", Get(q, "sid") }, { "spiderX", Get(q, "spx") }
                };
            else if (security == "tls")
            {
                Dictionary<string, object> tls = new Dictionary<string, object> { { "serverName", Get(q, "sni", Get(q, "host", host)) } };
                if (Get(q, "fp").Length > 0) tls["fingerprint"] = Get(q, "fp");
                if (Get(q, "alpn").Length > 0) tls["alpn"] = Get(q, "alpn").Split(',');
                if (Get(q, "allowInsecure") == "1" || Get(q, "insecure") == "1") tls["allowInsecure"] = true;
                stream["tlsSettings"] = tls;
            }
            Dictionary<string, object> xhttp = new Dictionary<string, object> { { "path", Get(q, "path", "/") }, { "mode", Get(q, "mode", "auto") } };
            if (Get(q, "host").Length > 0) xhttp["host"] = Get(q, "host");
            string extra = Get(q, "extra");
            if (extra.Length > 0)
            {
                object parsed = null;
                try { parsed = new JavaScriptSerializer().DeserializeObject(extra); } catch { }
                if (parsed != null) xhttp["extra"] = parsed;
            }
            if (probeTcp) stream["network"] = "tcp";
            else stream["xhttpSettings"] = xhttp;
            Dictionary<string, object> cfg = new Dictionary<string, object>
            {
                { "log", new Dictionary<string, object> { { "loglevel", "warning" }, { "error", Path.Combine(Dir, "xray.log") } } },
                { "inbounds", new object[] { new Dictionary<string, object> { { "tag", "socks-in" }, { "listen", "127.0.0.1" }, { "port", port }, { "protocol", "socks" }, { "settings", new Dictionary<string, object> { { "udp", true } } } } } },
                { "outbounds", new object[]
                    {
                        new Dictionary<string, object>
                        {
                            { "tag", "proxy" }, { "protocol", "vless" },
                            { "settings", new Dictionary<string, object> { { "vnext", new object[] { new Dictionary<string, object> { { "address", host }, { "port", u.Port > 0 ? u.Port : 443 }, { "users", new object[] { user } } } } } } },
                            { "streamSettings", stream },
                        }
                    } },
            };
            return new JavaScriptSerializer().Serialize(cfg);
        }

        // Проверка конфигурации Xray самим ядром; null — всё в порядке
        public static string CheckXray(string path)
        {
            string output;
            if (Util.Run(XrayExe, "run -test -c \"" + path + "\"", out output, 20000, Encoding.UTF8, Dir) == 0) return null;
            string last = output.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0);
            return last ?? "xray -test: ошибка";
        }

        static Process[] XrayProcesses()
        {
            lock (testCoreGate)
                return Process.GetProcessesByName("xray").Where(p => !testCores.ContainsKey(p.Id) && Util.ProcessAt(p, XrayExe)).ToArray();
        }

        static int FreePort()
        {
            System.Net.Sockets.TcpListener l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            l.Start();
            int port = ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return port;
        }

        // Запускает Xray и ждёт, пока он начнёт принимать соединения
        static async Task StartXray(string link)
        {
            if (XrayVersion == null) await InstallXray(await XrayLatest());
            xrayPort = FreePort();
            Util.WritePrivateText(XrayConfig, BuildXrayConfig(link, xrayPort));
            string error = await Task.Run(() => CheckXray(XrayConfig));
            if (error != null) throw new Exception("Настройки Xray не прошли проверку: " + error);
            Process proc = Process.Start(new ProcessStartInfo(XrayExe, "run -c \"" + XrayConfig + "\"") { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Dir });
            for (int i = 0; i < 40; i++)
            {
                await Task.Delay(150);
                if (proc.HasExited) throw new Exception("Ядро Xray остановилось сразу после запуска");
                try
                {
                    using (System.Net.Sockets.TcpClient c = new System.Net.Sockets.TcpClient())
                        if (c.ConnectAsync("127.0.0.1", xrayPort).Wait(300) && c.Connected) return;
                }
                catch { }
            }
            throw new Exception("Ядро Xray не начало работать");
        }

        // Сервер из ссылки → outbound sing-box с тегом proxy
        public static Dictionary<string, object> BuildOutbound(string link)
        {
            Dictionary<string, object> o = new Dictionary<string, object>();
            o["tag"] = "proxy";
            if (NeedsXray(link))
            {
                // xhttp — через локальный Xray; параметры ключа проверяет BuildXrayConfig
                BuildXrayConfig(link, 1);
                o["type"] = "socks";
                o["server"] = "127.0.0.1";
                o["server_port"] = xrayPort > 0 ? xrayPort : 10808;
                o["version"] = "5";
                return o;
            }
            string scheme = link.Substring(0, link.IndexOf("://")).ToLowerInvariant();
            if (scheme == "vmess")
            {
                Dictionary<string, object> j = VmessJson(link);
                if (j == null) throw new Exception("Не удалось прочитать ссылку vmess://");
                o["type"] = "vmess";
                o["server"] = S(j, "add");
                o["server_port"] = int.Parse(S(j, "port"));
                o["uuid"] = S(j, "id");
                o["alter_id"] = S(j, "aid").Length > 0 ? int.Parse(S(j, "aid")) : 0;
                o["security"] = S(j, "scy").Length > 0 ? S(j, "scy") : "auto";
                Dictionary<string, string> q = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    { "type", S(j, "net") }, { "path", S(j, "path") }, { "host", S(j, "host") }, { "serviceName", S(j, "path") },
                    { "security", S(j, "tls") }, { "sni", S(j, "sni") }, { "fp", S(j, "fp") }, { "alpn", S(j, "alpn") },
                    { "allowInsecure", S(j, "allowInsecure") == "True" ? "1" : S(j, "allowInsecure") }
                };
                Transport(o, q, S(j, "add"));
                return o;
            }

            Uri u;
            string body = link.Split('#')[0];
            if (scheme == "ss" && !body.Contains("@"))   // старый формат ss://base64(method:password@host:port)
            {
                string decoded = B64(body.Substring(5).Split('?')[0]);
                if (decoded == null) throw new Exception("Не удалось прочитать ссылку ss://");
                body = "ss://" + decoded;
            }
            try { u = new Uri(body); } catch { throw new Exception("Не удалось прочитать ссылку " + scheme + "://"); }
            Dictionary<string, string> query = Query(u);
            string user = Uri.UnescapeDataString(u.UserInfo);
            o["server"] = u.Host.Trim('[', ']');
            o["server_port"] = u.Port > 0 ? u.Port : 443;

            if (scheme == "vless")
            {
                o["type"] = "vless";
                o["uuid"] = user;
                string flow = Get(query, "flow");
                if (flow.Length > 0) o["flow"] = flow;
                Transport(o, query, u.Host);
            }
            else if (scheme == "anytls")
            {
                if (user.Length == 0 || u.Host.Length == 0 || u.Port == 0)
                    throw new FormatException("В ключе AnyTLS нужен пароль и адрес сервера");
                o["type"] = "anytls";
                o["password"] = user;
                o["tls"] = new Dictionary<string, object>
                {
                    { "enabled", true }, { "server_name", Get(query, "sni", u.Host.Trim('[', ']')) },
                    { "insecure", Get(query, "insecure") == "1" }
                };
            }
            else if (scheme == "trojan")
            {
                o["type"] = "trojan";
                o["password"] = user;
                if (Get(query, "security").Length == 0) query["security"] = "tls";   // trojan всегда поверх TLS
                Transport(o, query, u.Host);
            }
            else if (scheme == "ss")
            {
                string userinfo = user.Contains(":") ? user : B64(u.UserInfo) ?? "";
                int colon = userinfo.IndexOf(':');
                if (colon < 0) throw new Exception("В ссылке ss:// нет метода и пароля");
                o["type"] = "shadowsocks";
                o["method"] = userinfo.Substring(0, colon);
                o["password"] = userinfo.Substring(colon + 1);
            }
            else if (scheme == "hysteria2" || scheme == "hy2")
            {
                o["type"] = "hysteria2";
                o["password"] = user;
                Dictionary<string, object> tls = new Dictionary<string, object> { { "enabled", true }, { "server_name", Get(query, "sni", u.Host) } };
                if (Get(query, "insecure") == "1") tls["insecure"] = true;
                o["tls"] = tls;
                if (Get(query, "obfs") == "salamander") o["obfs"] = new Dictionary<string, object> { { "type", "salamander" }, { "password", Get(query, "obfs-password") } };
            }
            else if (scheme == "tuic")
            {
                int colon = user.IndexOf(':');
                o["type"] = "tuic";
                o["uuid"] = colon < 0 ? user : user.Substring(0, colon);
                o["password"] = colon < 0 ? "" : user.Substring(colon + 1);
                o["congestion_control"] = Get(query, "congestion_control", "bbr");
                Dictionary<string, object> tls = new Dictionary<string, object> { { "enabled", true }, { "server_name", Get(query, "sni", u.Host) } };
                string alpn = Get(query, "alpn");
                if (alpn.Length > 0) tls["alpn"] = alpn.Split(',');
                if (Get(query, "allow_insecure") == "1" || Get(query, "insecure") == "1") tls["insecure"] = true;
                o["tls"] = tls;
            }
            else throw new Exception("Неизвестный тип ссылки: " + scheme);
            return o;
        }

        // TLS / Reality и транспорт (ws, grpc, httpupgrade) для vless, vmess и trojan
        static void Transport(Dictionary<string, object> o, Dictionary<string, string> q, string host)
        {
            string net = Get(q, "type", "tcp").ToLowerInvariant();
            if (net == "xhttp" || net == "splithttp")
                throw new Exception("Транспорт xhttp поддерживается только для ключей vless://");
            if (net == "ws")
                o["transport"] = new Dictionary<string, object> { { "type", "ws" }, { "path", Get(q, "path", "/") }, { "headers", new Dictionary<string, object> { { "Host", Get(q, "host", host) } } } };
            else if (net == "grpc")
                o["transport"] = new Dictionary<string, object> { { "type", "grpc" }, { "service_name", Get(q, "serviceName") } };
            else if (net == "httpupgrade")
                o["transport"] = new Dictionary<string, object> { { "type", "httpupgrade" }, { "path", Get(q, "path", "/") }, { "host", Get(q, "host", host) } };
            else if (net != "tcp" && net != "raw" && net != "none")
                throw new Exception("Транспорт " + net + " пока не поддерживается");

            string security = Get(q, "security").ToLowerInvariant();
            if (security != "tls" && security != "reality") return;
            Dictionary<string, object> tls = new Dictionary<string, object> { { "enabled", true }, { "server_name", Get(q, "sni", Get(q, "host", host)) } };
            string alpn = Get(q, "alpn");
            if (alpn.Length > 0) tls["alpn"] = alpn.Split(',');
            if (Get(q, "allowInsecure") == "1" || Get(q, "insecure") == "1") tls["insecure"] = true;
            string fp = Get(q, "fp", security == "reality" ? "chrome" : "");
            if (fp.Length > 0) tls["utls"] = new Dictionary<string, object> { { "enabled", true }, { "fingerprint", fp } };
            if (security == "reality")
                tls["reality"] = new Dictionary<string, object> { { "enabled", true }, { "public_key", Get(q, "pbk") }, { "short_id", Get(q, "sid") } };
            o["tls"] = tls;
        }

        // ---------- Страна сервера ----------
        static readonly string[][] Countries =
        {
            new[] { "NL", "нидерланд", "голланд", "netherlands", "holland", "amsterdam", "амстердам" },
            new[] { "DE", "герман", "germany", "frankfurt", "франкфурт", "berlin", "берлин" },
            new[] { "FI", "финлянд", "finland", "helsinki", "хельсинки" },
            new[] { "SE", "швец", "sweden", "stockholm", "стокгольм" },
            new[] { "NO", "норвег", "norway", "oslo" },
            new[] { "DK", "дания", "дании", "denmark", "copenhagen", "копенгаген" },
            new[] { "PL", "польш", "poland", "warsaw", "варшав" },
            new[] { "FR", "франц", "france", "paris", "париж" },
            new[] { "GB", "великобритан", "англи", "united kingdom", "england", "london", "лондон", "britain" },
            new[] { "US", "сша", "usa", "united states", "america", "америк", "new york", "нью-йорк", "los angeles" },
            new[] { "CA", "канад", "canada", "toronto" },
            new[] { "JP", "япони", "japan", "tokyo", "токио" },
            new[] { "SG", "сингапур", "singapore" },
            new[] { "HK", "гонконг", "hong kong", "hongkong" },
            new[] { "KR", "корея", "кореи", "korea", "seoul", "сеул" },
            new[] { "TR", "турц", "turkey", "türkiye", "istanbul", "стамбул" },
            new[] { "KZ", "казахстан", "kazakhstan", "almaty", "алматы", "астана" },
            new[] { "EE", "эстони", "estonia", "tallinn", "таллин" },
            new[] { "LV", "латви", "latvia", "riga", "рига" },
            new[] { "LT", "литв", "lithuania", "vilnius", "вильнюс" },
            new[] { "CH", "швейцари", "switzerland", "zurich", "цюрих" },
            new[] { "AT", "австри", "austria", "vienna", "вена" },
            new[] { "CZ", "чехи", "czech", "prague", "прага" },
            new[] { "IT", "итали", "italy", "milan", "милан" },
            new[] { "ES", "испани", "spain", "madrid", "мадрид" },
            new[] { "PT", "португал", "portugal", "lisbon" },
            new[] { "BE", "бельги", "belgium", "brussels" },
            new[] { "IE", "ирланд", "ireland", "dublin" },
            new[] { "RO", "румыни", "romania", "bucharest" },
            new[] { "HU", "венгри", "hungary", "budapest" },
            new[] { "BG", "болгари", "bulgaria", "sofia" },
            new[] { "RS", "серби", "serbia", "belgrade" },
            new[] { "MD", "молдов", "moldova", "chisinau" },
            new[] { "UA", "украин", "ukraine", "kyiv", "kiev", "киев" },
            new[] { "GE", "грузи", "georgia", "tbilisi", "тбилиси" },
            new[] { "AM", "армени", "armenia", "yerevan", "ереван" },
            new[] { "AE", "оаэ", "эмират", "uae", "emirates", "dubai", "дубай" },
            new[] { "IL", "израил", "israel", "tel aviv" },
            new[] { "IN", "индия", "индии", "india", "mumbai" },
            new[] { "AU", "австрали", "australia", "sydney" },
            new[] { "BR", "бразили", "brazil", "sao paulo" },
            new[] { "RU", "росси", "russia", "moscow", "москва" },
        };

        static readonly Dictionary<string, string> CountryNames = new Dictionary<string, string>
        {
            { "NL", "Нидерланды" }, { "DE", "Германия" }, { "FI", "Финляндия" }, { "SE", "Швеция" }, { "NO", "Норвегия" }, { "DK", "Дания" },
            { "PL", "Польша" }, { "FR", "Франция" }, { "GB", "Великобритания" }, { "US", "США" }, { "CA", "Канада" }, { "JP", "Япония" },
            { "SG", "Сингапур" }, { "HK", "Гонконг" }, { "KR", "Южная Корея" }, { "TR", "Турция" }, { "KZ", "Казахстан" }, { "EE", "Эстония" },
            { "LV", "Латвия" }, { "LT", "Литва" }, { "CH", "Швейцария" }, { "AT", "Австрия" }, { "CZ", "Чехия" }, { "IT", "Италия" },
            { "ES", "Испания" }, { "PT", "Португалия" }, { "BE", "Бельгия" }, { "IE", "Ирландия" }, { "RO", "Румыния" }, { "HU", "Венгрия" },
            { "BG", "Болгария" }, { "RS", "Сербия" }, { "MD", "Молдова" }, { "UA", "Украина" }, { "GE", "Грузия" }, { "AM", "Армения" },
            { "AE", "ОАЭ" }, { "IL", "Израиль" }, { "IN", "Индия" }, { "AU", "Австралия" }, { "BR", "Бразилия" }, { "RU", "Россия" },
        };

        public static string CountryName(string code) { string n; return code != null && CountryNames.TryGetValue(code, out n) ? n : null; }

        // Картинка флага из ресурсов лаунчера; null — флага нет
        static readonly Dictionary<string, System.Windows.Media.ImageSource> flags = new Dictionary<string, System.Windows.Media.ImageSource>();
        public static System.Windows.Media.ImageSource Flag(string code)
        {
            if (code == null) return null;
            System.Windows.Media.ImageSource img;
            if (flags.TryGetValue(code, out img)) return img;
            using (Stream s = System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream("flag-" + code.ToLowerInvariant() + ".png"))
            {
                if (s != null)
                {
                    System.Windows.Media.Imaging.BitmapImage b = new System.Windows.Media.Imaging.BitmapImage();
                    b.BeginInit(); b.StreamSource = s; b.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad; b.EndInit(); b.Freeze();
                    img = b;
                }
            }
            flags[code] = img;
            return img;
        }

        // Двухбуквенный код страны по названию сервера: флаг-эмодзи, «[NL]», название страны или города; null — не понять
        public static string CountryCode(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            // флаг-эмодзи — пара «региональных букв» U+1F1E6..U+1F1FF (в UTF-16 — суррогатные пары)
            for (int i = 0; i + 3 < name.Length; i++)
            {
                int a = char.IsSurrogatePair(name, i) ? char.ConvertToUtf32(name, i) : 0;
                if (a < 0x1F1E6 || a > 0x1F1FF || !char.IsSurrogatePair(name, i + 2)) continue;
                int b = char.ConvertToUtf32(name, i + 2);
                if (b >= 0x1F1E6 && b <= 0x1F1FF) return "" + (char)('A' + a - 0x1F1E6) + (char)('A' + b - 0x1F1E6);
            }
            string lower = name.ToLowerInvariant();
            foreach (string[] c in Countries)
                for (int k = 1; k < c.Length; k++)
                    if (StartsWord(lower, c[k])) return c[0];
            // код отдельным словом: «NL-1», «[DE] Server», «Server FI»
            foreach (string token in name.Split(new[] { ' ', '-', '_', '|', '[', ']', '(', ')', '.', ',', '#' }, StringSplitOptions.RemoveEmptyEntries))
                if (token.Length == 2 && Countries.Any(c => c[0] == token.ToUpperInvariant()) && token == token.ToUpperInvariant()) return token;
            return null;
        }

        // Слово (или корень) встречается в начале какого-нибудь слова: «германия» — да, «скорее» для «коре» — нет
        static bool StartsWord(string text, string word)
        {
            for (int i = text.IndexOf(word); i >= 0; i = text.IndexOf(word, i + 1))
                if (i == 0 || !char.IsLetter(text[i - 1])) return true;
            return false;
        }

        // Название без флагов-эмодзи (Windows рисует их просто буквами)
        public static string DisplayName(string name)
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < name.Length; i++)
            {
                if (char.IsSurrogatePair(name, i))
                {
                    int cp = char.ConvertToUtf32(name, i);
                    if (cp >= 0x1F1E6 && cp <= 0x1F1FF) { i++; continue; }
                }
                sb.Append(name[i]);
            }
            string s = sb.ToString().Trim();
            return s.Length > 0 ? s : name;
        }

        // ---------- Пинг серверов ----------
        public const int PingUdp = -2;   // hysteria2 и tuic работают по UDP — TCP-пинг к ним ничего не скажет

        // ---------- Статистика трафика (Clash API ядра, только для лаунчера: 127.0.0.1 и секретный ключ) ----------
        static int apiPort;
        static string apiSecret;
        static readonly System.Net.Http.HttpClient Api = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(2) };

        static void NewApiEndpoint()
        {
            System.Net.Sockets.TcpListener l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            l.Start();
            apiPort = ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            apiSecret = Guid.NewGuid().ToString("N");
        }

        // ---------- Честная проверка серверов: настоящий запрос через каждый сервер ----------
        public const string TestUrl = "https://www.gstatic.com/generate_204";
        const string BackupProbeUrl = "https://www.cloudflare.com/cdn-cgi/trace";

        static async Task<string> ApiGet(int port, string secret, string path, int timeoutMs)
        {
            using (var handler = new System.Net.Http.HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
            using (System.Net.Http.HttpClient c = new System.Net.Http.HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(timeoutMs) })
            {
                System.Net.Http.HttpRequestMessage req = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, "http://127.0.0.1:" + port + path);
                req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", secret);
                using (System.Net.Http.HttpResponseMessage r = await c.SendAsync(req))
                    return r.IsSuccessStatusCode ? await r.Content.ReadAsStringAsync() : null;
            }
        }

        // Задержка запроса через сервер (мс), -1 — сайт через него не открылся
        static async Task<int> Delay(int port, string secret, string outbound, string target = TestUrl)
        {
            try
            {
                string json = await ApiGet(port, secret, "/proxies/" + outbound + "/delay?timeout=6000&url=" + Uri.EscapeDataString(target), 8000);
                if (json == null) return -1;
                Dictionary<string, object> d = new JavaScriptSerializer().DeserializeObject(json) as Dictionary<string, object>;
                object v;
                return d != null && d.TryGetValue("delay", out v) ? Convert.ToInt32(v) : -1;
            }
            catch { return -1; }
        }

        // Проверка всех серверов сразу: отдельное ядро без VPN-адаптера (прав администратора не нужно), через каждый сервер — запрос к TestUrl.
        // Для серверов xhttp на время проверки поднимается свой Xray, и запрос идёт через него
        public static async Task<int[]> Delays(IList<VpnServer> servers)
        {
            return await ProbeDelays(servers, false);
        }

        internal static bool AlternateXray(string link)
        {
            if (string.IsNullOrEmpty(link) || !link.StartsWith("vless://", StringComparison.OrdinalIgnoreCase)) return false;
            try
            {
                var query = Query(new Uri(link.Split('#')[0]));
                string type = Get(query, "type", "tcp").ToLowerInvariant();
                return (type == "tcp" || type == "raw") && Get(query, "headerType", "none") == "none";
            }
            catch { return false; }
        }

        internal static async Task<int[]> ProbeDelays(IList<VpnServer> servers, bool confirm, System.Threading.CancellationToken cancel = default(System.Threading.CancellationToken))
        {
            // у каждого xhttp-сервера свой процесс Xray: на большой подписке их были бы десятки сразу — тогда проверяем по 10 серверов
            if (servers.Count > 10 && servers.Count(s => NeedsXray(s.Link)) > 8)
            {
                List<int> all = new List<int>();
                for (int i = 0; i < servers.Count; i += 10) all.AddRange(await ProbeDelays(servers.Skip(i).Take(10).ToList(), confirm, cancel));
                return all.ToArray();
            }
            int[] result = new int[servers.Count];
            // AmneziaWG через тестовое ядро sing-box не проверить — у таких серверов «UDP», как у hysteria2
            for (int i = 0; i < servers.Count; i++) if (Awg.IsAwg(servers[i].Link)) result[i] = PingUdp;
            if (servers.All(s => Awg.IsAwg(s.Link))) return result;
            cancel.ThrowIfCancellationRequested();
            await InstallTestCores(servers);
            cancel.ThrowIfCancellationRequested();
            if (confirm && servers.Any(s => AlternateXray(s.Link)) && XrayVersion == null)
                await InstallXray(await XrayLatest());
            List<int> tested = new List<int>();
            List<Process> xrays = new List<Process>();
            Process proc = null;
            try
            {
                List<object> outbounds = TestOutbounds(servers, tested, xrays, confirm);
                for (int i = 0; i < servers.Count; i++) if (!Awg.IsAwg(servers[i].Link) && !tested.Contains(i))
                    result[i] = ServerList.Unconfirmed;
                if (tested.Count == 0) return result;
                int port = FreePort();
                string secret = Guid.NewGuid().ToString("N");
                cancel.ThrowIfCancellationRequested();
                proc = StartTestCore("test.json", TestConfig(outbounds, null, null, port, secret));
                using (cancel.Register(() => StopTestCore(proc)))
                {
                    if (!await WaitTestCore(proc, port, secret))
                    {
                        foreach (int i in tested) result[i] = ServerList.Unconfirmed;
                        return result;
                    }
                    string target = confirm ? BackupProbeUrl : TestUrl;
                    int[] ms = await Task.WhenAll(tested.Select(i => Delay(port, secret, "s" + i, target)));
                    for (int j = 0; j < tested.Count; j++) result[tested[j]] = ms[j];
                }
            }
            finally { StopTestCore(proc); KillAll(xrays); }
            return result;
        }

        static async Task InstallTestCores(IList<VpnServer> servers)
        {
            await EnsureInstalled();
            if (servers.Any(s => NeedsXray(s.Link)) && XrayVersion == null) await InstallXray(await XrayLatest());
        }

        // Выходы тестового ядра: s0, s1… по индексу сервера; для xhttp — свой Xray. AmneziaWG и ключи с ошибкой — не в tested
        static List<object> TestOutbounds(IList<VpnServer> servers, List<int> tested, List<Process> xrays, bool confirm = false)
        {
            List<object> outbounds = new List<object>();
            for (int i = 0; i < servers.Count; i++)
            {
                Dictionary<string, object> o;
                if (Awg.IsAwg(servers[i].Link)) continue;
                if (NeedsXray(servers[i].Link) || (confirm && AlternateXray(servers[i].Link)))
                {
                    Process xr = StartTestXray(servers[i].Link, i, out o, confirm);
                    if (xr == null) continue;
                    xrays.Add(xr);
                }
                else
                {
                    try { o = WireGuard.IsLink(servers[i].Link) ? WireGuard.FromLink(servers[i].Link) : BuildOutbound(servers[i].Link); } catch { continue; }
                }
                o["tag"] = "s" + i;
                outbounds.Add(o);
                tested.Add(i);
            }
            return outbounds;
        }

        // Настройки тестового ядра: без VPN-адаптера (прав администратора не нужно); inbounds/rules — для замера скорости
        public static string TestConfig(List<object> outbounds, List<object> inbounds, List<object> rules, int apiPort, string secret)
        {
            var endpoints = outbounds.OfType<Dictionary<string, object>>().Where(o => S(o, "type") == "wireguard").ToArray();
            List<object> outs = outbounds.Except(endpoints).ToList();
            outs.Add(new Dictionary<string, object> { { "type", "direct" }, { "tag", "direct" } });
            Dictionary<string, object> route = new Dictionary<string, object> { { "final", "direct" }, { "auto_detect_interface", true } };
            if (rules != null) route["rules"] = rules.ToArray();
            Dictionary<string, object> cfg = new Dictionary<string, object>
            {
                { "log", new Dictionary<string, object> { { "level", "error" }, { "output", Path.Combine(Dir, "test.log") } } },
                { "outbounds", outs.ToArray() },
                { "route", route },
                { "experimental", new Dictionary<string, object> { { "clash_api", new Dictionary<string, object> { { "external_controller", "127.0.0.1:" + apiPort }, { "secret", secret } } } } },
            };
            if (endpoints.Length > 0)
            {
                cfg["endpoints"] = endpoints;
                cfg["dns"] = new Dictionary<string, object> { { "servers", new[] { new Dictionary<string, object> { { "type", "local" }, { "tag", "local" } } } } };
                route["default_domain_resolver"] = "local";
            }
            if (inbounds != null) cfg["inbounds"] = inbounds.ToArray();
            return new JavaScriptSerializer().Serialize(cfg);
        }

        static readonly object testCoreGate = new object();
        static readonly Dictionary<int, Process> testCores = new Dictionary<int, Process>();

        static void StopTestCore(Process process)
        {
            if (process == null) return;
            lock (testCoreGate)
            {
                int id = process.Id;
                try { if (!process.HasExited) { process.Kill(); process.WaitForExit(2000); } }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
                if (process.HasExited) testCores.Remove(id);
            }
        }

        internal static void StopTestCores()
        {
            Process[] running;
            lock (testCoreGate) running = testCores.Values.ToArray();
            foreach (var process in running) StopTestCore(process);
        }

        static Process StartTestCore(string file, string config)
        {
            string path = Path.Combine(Dir, file);
            Util.WritePrivateText(path, config);
            return StartTestProcess(Exe, "run -c \"" + path + "\" -D \"" + Dir + "\"");
        }

        static Process StartTestProcess(string exe, string args)
        {
            lock (testCoreGate)
            {
                var process = Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Dir });
                testCores.Add(process.Id, process);
                return process;
            }
        }

        // Ждём, пока тестовое ядро начнёт отвечать (до 6 секунд); false — ядро сразу остановилось
        static async Task<bool> WaitTestCore(Process proc, int port, string secret)
        {
            for (int i = 0; i < 40; i++)
            {
                await Task.Delay(150);
                if (proc.HasExited) return false;
                try { if (await ApiGet(port, secret, "/version", 500) != null) return true; } catch { }
            }
            return false;   // отсутствие ответа API не подтверждает запуск ядра
        }

        // ---------- Скорость серверов ----------
        public const string SpeedUrl = "https://speed.cloudflare.com/__down?bytes=50000000";   // больше 50 МБ Cloudflare не отдаёт (403); скачался раньше — скорость по фактическому времени

        // Скорость загрузки через серверы (Мбит/с), по очереди: у каждого сервера в тестовом ядре свой локальный прокси.
        // -1 — через сервер не скачалось. progress — после каждого сервера (индекс в servers, результат). Работающий VPN не трогается
        public static async Task<double[]> Speeds(IList<VpnServer> servers, int seconds, Action<int, double> progress, int parallel = 1)
        {
            return await MeasureSpeed(servers, seconds, progress, parallel, System.Threading.CancellationToken.None);
        }

        internal static async Task<double[]> MeasureSpeed(IList<VpnServer> servers, int seconds, Action<int, double> progress, int parallel, System.Threading.CancellationToken cancel)
        {
            double[] result = Enumerable.Repeat(-1.0, servers.Count).ToArray();
            cancel.ThrowIfCancellationRequested();
            await InstallTestCores(servers);
            cancel.ThrowIfCancellationRequested();
            List<int> tested = new List<int>();
            List<Process> xrays = new List<Process>();
            Process proc = null;
            try
            {
                List<object> outbounds = TestOutbounds(servers, tested, xrays);
                if (tested.Count == 0) return result;
                Dictionary<int, int> ports = new Dictionary<int, int>();
                List<object> inbounds = new List<object>(), rules = new List<object>();
                foreach (int i in tested)
                {
                    ports[i] = FreePort();
                    inbounds.Add(new Dictionary<string, object> { { "type", "mixed" }, { "tag", "in" + i }, { "listen", "127.0.0.1" }, { "listen_port", ports[i] } });
                    rules.Add(new Dictionary<string, object> { { "inbound", new[] { "in" + i } }, { "outbound", "s" + i } });
                }
                int port = FreePort();
                string secret = Guid.NewGuid().ToString("N");
                cancel.ThrowIfCancellationRequested();
                proc = StartTestCore("speed.json", TestConfig(outbounds, inbounds, rules, port, secret));
                using (cancel.Register(() => StopTestCore(proc)))
                {
                    if (!await WaitTestCore(proc, port, secret)) return result;
                    for (int first = 0; first < tested.Count; first += parallel)
                    {
                        cancel.ThrowIfCancellationRequested();
                        await Task.WhenAll(tested.Skip(first).Take(parallel).Select(async i =>
                        {
                            result[i] = await Download(ports[i], seconds);
                            if (!cancel.IsCancellationRequested && progress != null) progress(i, result[i]);
                        }));
                    }
                }
            }
            finally { StopTestCore(proc); KillAll(xrays); }
            return result;
        }

        // Качаем тестовый файл через локальный прокси seconds секунд; время считаем с первого байта, чтобы не мерить задержку соединения
        static async Task<double> Download(int proxyPort, int seconds)
        {
            try
            {
                System.Net.Http.HttpClientHandler h = new System.Net.Http.HttpClientHandler { Proxy = new System.Net.WebProxy("http://127.0.0.1:" + proxyPort), UseProxy = true };
                using (System.Net.Http.HttpClient c = new System.Net.Http.HttpClient(h) { Timeout = TimeSpan.FromSeconds(seconds + 15) })
                using (System.Net.Http.HttpResponseMessage r = await c.GetAsync(SpeedUrl, System.Net.Http.HttpCompletionOption.ResponseHeadersRead))
                {
                    if (!r.IsSuccessStatusCode) return -1;
                    using (Stream s = await r.Content.ReadAsStreamAsync())
                    {
                        byte[] buf = new byte[1 << 16];
                        Stopwatch sw = null;
                        long counted = 0;
                        DateTime deadline = DateTime.Now.AddSeconds(seconds + 10);   // включая ожидание первого байта
                        while (true)
                        {
                            double left = sw == null ? (deadline - DateTime.Now).TotalMilliseconds : seconds * 1000 - sw.Elapsed.TotalMilliseconds;
                            if (left <= 0) break;
                            Task<int> read = s.ReadAsync(buf, 0, buf.Length);
                            if (await Task.WhenAny(read, Task.Delay((int)left)) != read) break;
                            int n = read.Result;
                            if (n == 0) break;
                            if (sw == null) sw = Stopwatch.StartNew(); else counted += n;
                        }
                        if (sw == null || sw.Elapsed.TotalSeconds < 0.5 || counted == 0) return -1;
                        return counted * 8 / sw.Elapsed.TotalSeconds / 1000000;
                    }
                }
            }
            catch { return -1; }
        }

        static void KillAll(IEnumerable<Process> procs) { foreach (Process p in procs) StopTestCore(p); }

        // Временный Xray для проверки одного сервера xhttp: SOCKS на свободном порту; outbound — как до него дойти из тестового ядра
        static Process StartTestXray(string link, int index, out Dictionary<string, object> outbound, bool confirm = false)
        {
            outbound = null;
            try
            {
                int port = FreePort();
                string path = Path.Combine(Dir, "xray-test-" + index + ".json");
                Util.WritePrivateText(path, XrayClientConfig(link, port, confirm && AlternateXray(link)));
                Process p = StartTestProcess(XrayExe, "run -c \"" + path + "\"");
                outbound = new Dictionary<string, object> { { "type", "socks" }, { "server", "127.0.0.1" }, { "server_port", port }, { "version", "5" } };
                return p;
            }
            catch { return null; }
        }

        // Запрос через явно выбранный выход подключения. Правила TUN и системный HTTP-прокси не участвуют.
        // Одна и та же цель на протяжении всей серии. Резервный сайт исказил бы разброс.
        internal static async Task<int> QualityProbe()
        {
            int port = apiPort;
            string secret = apiSecret;
            if (port <= 0) return Awg.Running ? await Awg.BoundDelay() : -1;
            return await Delay(port, secret, "proxy");
        }

        public static async Task<int> VerifyTraffic()
        {
            int port = apiPort;
            string secret = apiSecret;
            if (port <= 0) return Awg.Running ? await Awg.BoundDelay() : -1;
            int delay = await Delay(port, secret, "proxy");
            if (delay >= 0 || port != apiPort || secret != apiSecret) return delay;
            return await Delay(port, secret, "proxy", BackupProbeUrl);
        }

        // Текущие соединения через ядро: сайт, программа, через VPN или напрямую
        public class Connection { public string Host, Process, ProcessPath, Route, Rule, Protocol; public long Bytes; public DateTime Start; }

        public static async Task<List<Connection>> Connections()
        {
            List<Connection> list = new List<Connection>();
            if (apiPort == 0) return null;
            try
            {
                int port = apiPort;
                string secret = apiSecret;
                string json = await ApiGet(port, secret, "/connections", 2000);
                if (port != apiPort || secret != apiSecret || json == null) return null;
                var d = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(json) as Dictionary<string, object>;
                object value;
                object[] conns = d != null && d.TryGetValue("connections", out value) ? value as object[] : null;
                if (conns == null) return null;
                foreach (object o in conns)
                {
                    Dictionary<string, object> c = o as Dictionary<string, object>;
                    if (c == null) continue;
                    if (!c.TryGetValue("metadata", out value)) continue;
                    var m = value as Dictionary<string, object>;
                    if (m == null) continue;
                    object[] chains = c.ContainsKey("chains") ? c["chains"] as object[] : null;
                    string host = S(m, "host").Length > 0 ? S(m, "host") : S(m, "destinationIP");
                    string proc = Path.GetFileName(S(m, "processPath"));
                    DateTime start;
                    DateTime.TryParse(S(c, "start"), out start);
                    list.Add(new Connection
                    {
                        Host = host + (S(m, "destinationPort").Length > 0 && S(m, "destinationPort") != "443" && S(m, "destinationPort") != "80" ? ":" + S(m, "destinationPort") : ""),
                        Process = proc, ProcessPath = S(m, "processPath"), Route = ConnectionRoute(chains), Rule = S(c, "rule"),
                        Protocol = S(m, "network").ToUpperInvariant(),
                        Bytes = Convert.ToInt64(c.ContainsKey("download") ? c["download"] : 0) + Convert.ToInt64(c.ContainsKey("upload") ? c["upload"] : 0),
                        Start = start,
                    });
                }
            }
            catch { return null; }
            return list;
        }

        internal static string ConnectionRoute(object[] chains)
        {
            if (chains != null && chains.Any(value => "proxy".Equals(value) || (value is string && ((string)value).StartsWith("app-out-", StringComparison.Ordinal)))) return "proxy";
            return chains != null && chains.Contains("direct") ? "direct" : "unknown";
        }

        // ---------- Подписка: список серверов и сведения о трафике и сроке (заголовок subscription-userinfo) ----------
        public class SubscriptionInfo { public long Used, Total; public DateTime? Expire; }

        static async Task<string> FetchSubscription(string url, Action<string> receiveInfo)
        {
            using (System.Net.Http.HttpClient c = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(20) })
            {
                c.DefaultRequestHeaders.UserAgent.ParseAdd("v2rayN/7.0");
                using (System.Net.Http.HttpResponseMessage r = await c.GetAsync(url))
                {
                    var endpoint = r.RequestMessage.RequestUri;
                    if (!SubscriptionFlag(r, "x-hwid-not-supported") || endpoint.Scheme != Uri.UriSchemeHttps)
                        return await ReadSubscription(r, receiveInfo);

                    using (var bound = new System.Net.Http.HttpClient(new System.Net.Http.HttpClientHandler { AllowAutoRedirect = false }) { Timeout = c.Timeout })
                    {
                        bound.DefaultRequestHeaders.UserAgent.ParseAdd("v2rayN/7.0");
                        bound.DefaultRequestHeaders.Add("X-HWID", SubscriptionDeviceId(endpoint));
                        bound.DefaultRequestHeaders.Add("X-Device-OS", "Windows");
                        using (var registered = await bound.GetAsync(endpoint))
                            return await ReadSubscription(registered, receiveInfo);
                    }
                }
            }
        }

        static string SubscriptionHeader(System.Net.Http.HttpResponseMessage response, string name)
        {
            IEnumerable<string> values;
            return response.Headers.TryGetValues(name, out values) ? values.FirstOrDefault() : null;
        }

        static bool SubscriptionFlag(System.Net.Http.HttpResponseMessage response, string name)
        {
            return string.Equals(SubscriptionHeader(response, name), "true", StringComparison.OrdinalIgnoreCase);
        }

        static async Task<string> ReadSubscription(System.Net.Http.HttpResponseMessage response, Action<string> receiveInfo)
        {
            if (SubscriptionFlag(response, "x-hwid-limit") || SubscriptionFlag(response, "x-hwid-max-devices-reached"))
                throw new InvalidOperationException("Лимит устройств в подписке исчерпан. Удалите неиспользуемое устройство у провайдера.");
            if (SubscriptionFlag(response, "x-hwid-issue") || SubscriptionFlag(response, "x-hwid-not-supported"))
                throw new InvalidOperationException("Провайдер отклонил идентификатор устройства. Проверьте устройства в личном кабинете VPN.");
            response.EnsureSuccessStatusCode();
            if (receiveInfo != null) receiveInfo(SubscriptionHeader(response, "subscription-userinfo"));
            return await response.Content.ReadAsStringAsync();
        }

        static readonly object SubscriptionDeviceLock = new object();
        static string SubscriptionDeviceId(Uri endpoint)
        {
            lock (SubscriptionDeviceLock)
            using (var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\ZapretLauncher\SubscriptionDevices"))
            {
                string origin = endpoint.GetLeftPart(UriPartial.Authority);
                string id = key.GetValue(origin) as string;
                if (id != null) return id;
                id = Guid.NewGuid().ToString("N");
                key.SetValue(origin, id);
                return id;
            }
        }

        // "upload=1; download=2; total=3; expire=1700000000" → использовано, всего, до какого числа
        public static SubscriptionInfo ParseUserInfo(string header)
        {
            if (string.IsNullOrEmpty(header)) return null;
            Dictionary<string, long> v = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (string part in header.Split(';'))
            {
                string[] kv = part.Split('=');
                long n;
                if (kv.Length == 2 && long.TryParse(kv[1].Trim(), out n)) v[kv[0].Trim()] = n;
            }
            long up, down, total, expire;
            v.TryGetValue("upload", out up); v.TryGetValue("download", out down); v.TryGetValue("total", out total); v.TryGetValue("expire", out expire);
            SubscriptionInfo info = new SubscriptionInfo { Used = up + down, Total = total };
            // заголовок присылает провайдер: число за пределами дат (например, миллисекунды вместо секунд) — срок не показываем, а не падаем
            if (expire > 0 && expire < 253402300000) info.Expire = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(expire).ToLocalTime();
            return info;
        }

        // Сколько байт прошло через VPN с момента подключения; null — ядро не отвечает
        public static async Task<long[]> Traffic()
        {
            if (apiPort == 0) return Awg.Traffic();   // у AmneziaWG — счётчики его адаптера
            try
            {
                System.Net.Http.HttpRequestMessage req = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, "http://127.0.0.1:" + apiPort + "/connections");
                req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiSecret);
                using (System.Net.Http.HttpResponseMessage r = await Api.SendAsync(req))
                {
                    if (!r.IsSuccessStatusCode) return null;
                    Dictionary<string, object> d = new JavaScriptSerializer().DeserializeObject(await r.Content.ReadAsStringAsync()) as Dictionary<string, object>;
                    if (d == null) return null;
                    return new[] { Convert.ToInt64(d["downloadTotal"]), Convert.ToInt64(d["uploadTotal"]) };
                }
            }
            catch { return null; }
        }

        // ---------- Конфигурация ----------
        // split — через VPN только выбранные домены и программы; ru — российское напрямую, остальное через VPN; all — весь трафик через VPN
        const string RuleSetBase = "https://raw.githubusercontent.com/SagerNet/";
        internal static readonly string[] RuSuffixes = { ".ru", ".su", ".xn--p1ai" };   // .рф

        public static string BuildConfig(VpnServer server, string mode, IList<string> domains, IList<string> apps)
        {
            ProfileProbe probe;
            return BuildProfileConfig(server, mode, domains, apps, new VpnAppProfile[0], new VpnServer[0], 0, null, out probe);
        }

        internal static string BuildProfileConfig(VpnServer server, string mode, IList<string> domains, IList<string> apps,
            VpnAppProfile[] profiles, IList<VpnServer> available, int probePort, string probeSecret, out ProfileProbe probe)
        {
            bool all = mode == "all", ru = mode == "ru";
            bool hasPinnedApps = profiles.Any(profile => profile.Server != VpnAppProfile.Direct);
            bool dualStack = hasPinnedApps && !Awg.IsAwg(server.Link);
            Func<Dictionary<string, object>, Dictionary<string, object>> viaVpn = r => { r["outbound"] = "proxy"; return r; };
            List<object> routeRules = new List<object>
            {
                new Dictionary<string, object> { { "action", "sniff" } },
                new Dictionary<string, object> { { "protocol", "dns" }, { "action", "hijack-dns" } },
                // проверка серверов (отдельное ядро и временные Xray), сам Xray и туннель AmneziaWG ходят к серверам напрямую — иначе трафик пошёл бы по кругу через VPN
                new Dictionary<string, object> { { "process_name", new[] { "sing-box.exe", "xray.exe", "amneziawg.exe" } }, { "outbound", "direct" } },
            };
            // служба AmneziaWG — системная, её имя процесса sing-box может и не узнать: сервер туннеля — напрямую ещё и по адресу
            string[] awgServer = Awg.IsAwg(server.Link) ? Awg.EndpointIps(Awg.ConfOf(server.Link)) : new string[0];
            if (awgServer.Length > 0) routeRules.Insert(3, new Dictionary<string, object> { { "ip_cidr", awgServer.Select(ip => ip + (ip.IndexOf(':') >= 0 ? "/128" : "/32")).ToArray() }, { "outbound", "direct" } });
            var outbounds = new List<object>();
            var endpoints = new List<object>();
            var inbounds = new List<object>();
            bool wg = WireGuard.IsLink(server.Link);
            if (wg) endpoints.Add(WireGuard.FromLink(server.Link));
            else outbounds.Add(Awg.IsAwg(server.Link) ? Awg.ChainOutbound(Awg.ConfOf(server.Link)) : BuildOutbound(server.Link));
            outbounds.Add(new Dictionary<string, object> { { "type", "direct" }, { "tag", "direct" } });
            probe = AddAppProfiles(profiles, available, probePort, probeSecret, routeRules, outbounds, endpoints, inbounds);
            // An unattributed TUN flow cannot safely fall through to a direct or different exit.
            if (hasPinnedApps)
                routeRules.Add(new Dictionary<string, object> { { "type", "logical" }, { "mode", "and" },
                    { "rules", new object[] {
                        new Dictionary<string, object> { { "inbound", new[] { "tun-in" } } },
                        new Dictionary<string, object> { { "process_path_regex", ".+" }, { "invert", true } }
                    } }, { "action", "reject" } });
            routeRules.Add(new Dictionary<string, object> { { "ip_is_private", true }, { "outbound", "direct" } });
            List<object> dnsRules = new List<object>();
            if (!all)
            {
                // списки «через VPN» работают и в режиме «Россия напрямую» — например, для российского сайта, которому нужен VPN
                if (domains.Count > 0)
                {
                    routeRules.Add(viaVpn(new Dictionary<string, object> { { "domain_suffix", domains.ToArray() } }));
                    dnsRules.Add(new Dictionary<string, object> { { "domain_suffix", domains.ToArray() }, { "server", "remote" } });
                }
                string[] names = apps.Where(app => !Routes.IsAppPath(app)).ToArray();
                string[] paths = apps.Where(Routes.IsAppPath).ToArray();
                if (names.Length > 0) routeRules.Add(viaVpn(new Dictionary<string, object> { { "process_name", names } }));
                if (paths.Length > 0) routeRules.Add(viaVpn(new Dictionary<string, object> { { "process_path", paths } }));
            }
            List<object> ruleSets = new List<object>();
            if (ru)
            {
                // базы SagerNet: российские сайты и российские IP-адреса; скачиваются напрямую и обновляются раз в неделю
                ruleSets.Add(new Dictionary<string, object> { { "type", "remote" }, { "tag", "geosite-ru" }, { "format", "binary" }, { "url", RuleSetBase + "sing-geosite/rule-set/geosite-category-ru.srs" }, { "download_detour", "direct" }, { "update_interval", "7d" } });
                ruleSets.Add(new Dictionary<string, object> { { "type", "remote" }, { "tag", "geoip-ru" }, { "format", "binary" }, { "url", RuleSetBase + "sing-geoip/rule-set/geoip-ru.srs" }, { "download_detour", "direct" }, { "update_interval", "7d" } });
                routeRules.Add(new Dictionary<string, object> { { "domain_suffix", RuSuffixes }, { "outbound", "direct" } });
                routeRules.Add(new Dictionary<string, object> { { "rule_set", new[] { "geosite-ru", "geoip-ru" } }, { "outbound", "direct" } });
                dnsRules.Add(new Dictionary<string, object> { { "domain_suffix", RuSuffixes }, { "server", "local" } });
                dnsRules.Add(new Dictionary<string, object> { { "rule_set", new[] { "geosite-ru" } }, { "server", "local" } });
            }

            Dictionary<string, object> route = new Dictionary<string, object>
            {
                { "rules", routeRules.ToArray() },
                { "final", all || ru ? "proxy" : "direct" },
                { "auto_detect_interface", true },
                { "find_process", true },   // имя программы у каждого соединения — для журнала соединений
                { "default_domain_resolver", "local" },
            };
            if (ruleSets.Count > 0) route["rule_set"] = ruleSets.ToArray();

            Dictionary<string, object> tun = new Dictionary<string, object>
            {
                { "type", "tun" }, { "tag", "tun-in" }, { "interface_name", InterfaceName }, { "address", dualStack ? new[] { "172.19.0.1/30", "fd4a:5a50:5245:5400::1/126" } : new[] { "172.19.0.1/30" } },
                { "mtu", 9000 }, { "auto_route", true }, { "strict_route", all || ru }, { "stack", "mixed" },
            };
            // туннель AmneziaWG выбирает сеть для своих пакетов по маршруту «для всего» (0.0.0.0/0). Если его займёт sing-box,
            // пакеты туннеля пойдут по кругу через sing-box и VPN не заработает. Поэтому трафик забираем двумя половинами —
            // всё так же идёт через sing-box, а маршрут «для всего» остаётся у настоящей сети
            if (Awg.IsAwg(server.Link)) tun["route_address"] = new[] { "0.0.0.0/1", "128.0.0.0/1" };
            inbounds.Insert(0, tun);
            List<object> dnsServers = new List<object>();
            string wgDns = wg ? WireGuard.Dns(server.Link) : null;
            dnsServers.Add(new Dictionary<string, object> { { "type", wgDns == null ? "https" : "udp" }, { "tag", "remote" }, { "server", wgDns ?? "1.1.1.1" }, { "detour", "proxy" } });
            dnsServers.Add(new Dictionary<string, object> { { "type", "local" }, { "tag", "local" } });

            Dictionary<string, object> cfg = new Dictionary<string, object>
            {
                { "log", new Dictionary<string, object> { { "level", "warn" }, { "output", LogFile }, { "timestamp", true } } },
                { "dns", new Dictionary<string, object>
                    {
                        { "servers", dnsServers.ToArray() },
                        { "rules", dnsRules.ToArray() },
                        { "final", all || ru ? "remote" : "local" },
                        { "strategy", dualStack ? "prefer_ipv4" : "ipv4_only" },
                    } },
                { "inbounds", inbounds.ToArray() },
                { "outbounds", outbounds.ToArray() },
                { "route", route },
            };
            if (endpoints.Count > 0) cfg["endpoints"] = endpoints.ToArray();
            Dictionary<string, object> experimental = new Dictionary<string, object>();
            if (apiPort > 0) experimental["clash_api"] = new Dictionary<string, object> { { "external_controller", "127.0.0.1:" + apiPort }, { "secret", apiSecret } };
            if (ru) experimental["cache_file"] = new Dictionary<string, object> { { "enabled", true }, { "path", Path.Combine(Dir, "cache.db") } };   // базы не скачиваются заново при каждом запуске
            if (experimental.Count > 0) cfg["experimental"] = experimental;
            return new JavaScriptSerializer().Serialize(cfg);
        }

        // Проверка конфигурации самим ядром; null — всё в порядке, иначе текст ошибки
        public static string Check(string configPath)
        {
            string output;
            int code = Util.Run(Exe, "check -c \"" + configPath + "\"", out output, 20000, Encoding.UTF8, Dir);
            return code == 0 ? null : (output.Trim().Length > 0 ? output.Trim() : "sing-box check: код " + code);
        }

        // Запуск: конфигурация → проверка → ядро в фоне; ждём, пока появится адаптер VPN
        public static async Task Start(VpnServer server, string mode, IList<string> domains, IList<string> apps,
            VpnAppProfile[] profiles, IList<VpnServer> available)
        {
            // AmneziaWG: в режиме «Весь трафик» — только его туннель; в остальных — туннель без маршрутов как выход для sing-box
            bool awg = Awg.IsAwg(server.Link);
            if (awg && mode == "all" && profiles.Length == 0)
            {
                await Stop();
                await Awg.Start(server, false);
                return;
            }
            await EnsureInstalled();
            await Stop();
            if (awg) await Awg.Start(server, true);
            Exception error = null;
            try
            {
                NewApiEndpoint();
                if (NeedsXray(server.Link)) await StartXray(server.Link);
                ProfileProbe probe;
                string config = BuildProfileConfig(server, mode, domains, apps, profiles, available,
                    profiles.Any(profile => profile.Server != VpnAppProfile.Direct) ? FreePort() : 0, Guid.NewGuid().ToString("N"), out probe);
                await StartCore(config);
                activeProfileProbe = probe;
            }
            catch (Exception e) { error = e; }
            if (error == null) return;
            // После отказа не оставляем выход AmneziaWG или вспомогательный Xray.
            try { await Stop(); }
            catch (Exception cleanup) { Log.Write("VPN: не удалось очистить состояние после ошибки: " + cleanup.Message); }
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
        }

        // Older versions could leave a reject-only core running across an update.
        static readonly string LockMarker = Path.Combine(Dir, "locked.txt");
        public static bool Locked { get { return File.Exists(LockMarker) && Processes().Length > 0; } }

        static async Task StartCore(string config)
        {
            Util.WritePrivateText(ConfigFile, config);
            string error = await Task.Run(() => Check(ConfigFile));
            if (error != null) throw new Exception("Настройки VPN не прошли проверку: " + error);
            // прошлый журнал ядра оставляем рядом: после переключения сервера ещё видно, что было не так
            try { if (File.Exists(LogFile)) File.Copy(LogFile, Path.Combine(Dir, "sing-box.prev.log"), true); File.Delete(LogFile); } catch { }
            ProcessStartInfo psi = new ProcessStartInfo(Exe, "run -c \"" + ConfigFile + "\" -D \"" + Dir + "\"") { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Dir };
            Process proc = Process.Start(psi);
            await WaitForAdapter(proc, InterfaceName);
        }

        static bool TunnelReady(string interfaceName = InterfaceName)
        {
            return System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                .Any(n => n.Name == interfaceName && n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up);
        }

        static async Task WaitForAdapter(Process proc, string interfaceName)
        {
            for (int i = 0; i < 50; i++)
            {
                await Task.Delay(200);
                if (proc.HasExited) throw new Exception("Ядро VPN остановилось сразу после запуска: " + LastLogLine());
                if (TunnelReady(interfaceName)) return;
            }
            if (proc.HasExited) throw new Exception("Ядро VPN остановилось: " + LastLogLine());
            try { proc.Kill(); proc.WaitForExit(5000); } catch { }
            throw new Exception("Адаптер VPN не появился — подключение отменено");
        }

        internal static void StopProcesses(Process[] processes, int timeout)
        {
            foreach (var process in processes)
                try { if (!process.HasExited) process.Kill(); }
                catch (InvalidOperationException) { if (!process.HasExited) throw; }
                catch (System.ComponentModel.Win32Exception) { if (!process.HasExited) throw; }
            foreach (var process in processes)
                if (!process.WaitForExit(timeout)) throw new TimeoutException("Ядро VPN не остановилось за отведённое время.");
        }

        public static async Task Stop()
        {
            activeProfileProbe = null;
            Process[] procs = Processes();
            procs = procs.Concat(XrayProcesses()).ToArray();
            await Task.Run(() => StopProcesses(procs, 5000));
            await Awg.Stop();
            for (int i = 0; i < 20 && TunnelReady(); i++) await Task.Delay(100);
            if (Processes().Length > 0 || XrayProcesses().Length > 0 || TunnelReady())
                throw new InvalidOperationException("VPN всё ещё работает. Проверьте процессы и сетевой адаптер.");
            apiPort = 0;
            xrayPort = 0;
            try { File.Delete(LockMarker); } catch { }
        }

        public static string LastLogLine()
        {
            try
            {
                string last = File.ReadAllLines(LogFile).LastOrDefault(l => l.Trim().Length > 0);
                return last ?? "журнал ядра пуст";
            }
            catch { return "журнал ядра недоступен"; }
        }
    }
}
