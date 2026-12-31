// Ядро: пути, настройки, журнал, общие утилиты и GitHub API
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace ZapretLauncher
{
    static class Paths
    {
        public static readonly string Exe = Assembly.GetExecutingAssembly().Location;
        public static readonly string Root = Path.GetDirectoryName(Exe);
        public static readonly string Zapret = Path.Combine(Root, "zapret");
        public static readonly string Backup = Path.Combine(Root, "zapret.old");
        public static readonly string Temp = Path.Combine(Root, "temp");
        public static readonly string Config = Path.Combine(Root, "launcher.json");
        public static readonly string Log = Path.Combine(Root, "launcher.log");
        public static readonly string History = Path.Combine(Root, "history.txt");
        public static readonly string Wallpaper = Path.Combine(Root, "wallpaper.img");   // своя картинка за окном (любой формат, что читает Windows)
        public static readonly string HostsCache = Path.Combine(Root, "telegram-hosts.txt");
        public static readonly string HostsBackup = Path.Combine(Root, "hosts.backup");
        public static readonly string TgDir = Path.Combine(Root, "tgproxy");
        public static readonly string TgData = Path.Combine(TgDir, "TgWsProxy_data");
        public static readonly string TgAsset = Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE") == "ARM64"
            ? "TgWsProxy_windows_arm64.exe" : "TgWsProxy_windows.exe";
        public static readonly string TgExe = Path.Combine(TgDir, TgAsset);
        public static readonly string Hosts = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"drivers\etc\hosts");
        public static readonly string DesktopShortcut = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Consts.Shortcut);
        public static readonly string StartMenuShortcut = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), Consts.Shortcut);

        public static string InZapret(string relative) { return Path.Combine(Zapret, relative); }
    }

    static class Consts
    {
        public const string Version = AppVersion.Value;
        public const string ZapretRepo = "Flowseal/zapret-discord-youtube";
        public const string TgRepo = "Flowseal/tg-ws-proxy";
        public const string LauncherRepo = "Pont1fe/zapret-launcher";
#if TEST_BUILD
        public const string TaskName = "ZapretLauncherTest";
        public const string Shortcut = "Zapret Launcher Test.lnk";
#else
        public const string TaskName = "ZapretLauncher";
        public const string Shortcut = "Zapret Launcher.lnk";
#endif
        public const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + TaskName;
        public const string IpsetPlaceholder = "203.0.113.113/32";
        public const string IpsetUrl = "https://raw.githubusercontent.com/Flowseal/zapret-discord-youtube/refs/heads/main/.service/ipset-service.txt";
        public const string HostsUrl = "https://raw.githubusercontent.com/Flowseal/zapret-discord-youtube/main/.service/hosts";
        public const string HostsBegin = "# BEGIN " + TaskName + " Telegram";
        public const string HostsEnd = "# END " + TaskName + " Telegram";
        public static readonly string[] TgDomains = { "telegram.org", "t.me", "telegram.me", "telegram.dog", "telegram.space", "telesco.pe", "tg.dev", "cdn-telegram.org" };
        public static readonly string[] TgHostsDefault = new[] {
            "my.telegram.org", "desktop.telegram.org", "macos.telegram.org", "oauth.telegram.org", "oauth.tg.dev",
            "cdn.telesco.pe", "cdn1.telesco.pe", "cdn2.telesco.pe", "cdn3.telesco.pe", "cdn4.telesco.pe", "cdn5.telesco.pe", "cdn6.telesco.pe",
            "core.telegram.org", "zws4.web.telegram.org", "vesta.web.telegram.org", "vesta-1.web.telegram.org", "venus-1.web.telegram.org",
            "telegram.me", "telegram.dog", "telegram.space", "telesco.pe", "tg.dev", "telegram.org", "t.me", "api.telegram.org",
            "td.telegram.org", "venus.web.telegram.org", "web.telegram.org", "kws2-1.web.telegram.org", "kws2.web.telegram.org",
            "kws4-1.web.telegram.org", "kws4.web.telegram.org", "zws2-1.web.telegram.org", "zws2.web.telegram.org", "zws4-1.web.telegram.org"
        }.Select(h => "149.154.167.220 " + h).ToArray();
        // Файлы, которые пользователь мог изменить: переносятся при обновлении и откате zapret
        public static readonly string[] UserFiles = {
            @"lists\list-general-user.txt", @"lists\list-exclude-user.txt", @"lists\ipset-exclude-user.txt", @"utils\game_filter.enabled", @"utils\youtube_ws.enabled"
        };
    }

    public class NetProfile
    {
        public string Name { get; set; }
        public string Strategy { get; set; }
        public string Updated { get; set; }
    }

    // launcher.json — совместим с PowerShell-версией лаунчера
    public class Config
    {
        public string Strategy { get; set; }
        public bool AutoUpdate { get; set; }
        public bool StartOnOpen { get; set; }
        public bool Watchdog { get; set; }
        public bool VpnPause { get; set; }
        public bool NetworkProfilesEnabled { get; set; }
        public bool Telegram { get; set; }
        public bool TelegramLinked { get; set; }
        public bool Toasts { get; set; }
        public string Language { get; set; }   // auto / ru / en
        public string Theme { get; set; }      // dark / light / system
        public bool Transparent { get; set; }  // фон Mica (Windows 11)
        public bool OnboardingDone { get; set; }
        public string Accent { get; set; }     // teal / blue / violet / green / orange / pink / system
        public int Scale { get; set; }         // масштаб интерфейса, %: 90 / 100 / 115 / 130
        public double WindowWidth { get; set; }
        public double WindowHeight { get; set; }
        public bool WindowMaximized { get; set; }
        public bool Compact { get; set; }      // не используется: компактный вид убран; поле остаётся, чтобы старый config.json читался как есть
        public string SecureDns { get; set; }  // "" — выключен; cloudflare / google / quad9 / adguard
        public List<string> DnsAdapters { get; set; }   // адаптеры, на которых лаунчер поменял DNS (чтобы вернуть как было)
        public string IpsetUpdated { get; set; }        // когда список IPSet обновлялся автоматически (yyyy-MM-dd)
        // Встроенный VPN (sing-box)
        public bool VpnOn { get; set; }                  // пользователь хочет, чтобы VPN был включён
        public List<VpnServer> VpnServers { get; set; }
        public int VpnSelected { get; set; }
        public List<VpnSubscription> VpnSubscriptions { get; set; }
        public string VpnSubscription { get; set; }      // адрес подписки, если серверы добавлены из неё
        public string VpnMode { get; set; }              // split — только выбранное, all — весь трафик
        public List<string> VpnDomains { get; set; }     // сайты через VPN (режим split)
        public List<ConnectionPreset> ConnectionPresets { get; set; }
        public string SelectedPreset { get; set; }
        public ConnectionPreset TrialBackup { get; set; }
        public int HiddenHomeSections { get; set; }
        public bool ReduceMotion { get; set; }
        public bool HomeRoutesCollapsed { get; set; }
        public List<VpnAppProfile> VpnAppProfiles { get; set; }
        public List<string> VpnApps { get; set; }        // программы через VPN (режим split), например Spotify.exe
        public string VpnSubInfo { get; set; }          // заголовок subscription-userinfo: трафик и срок подписки
        public string VpnSubUpdated { get; set; }       // когда подписка обновлялась (yyyy-MM-dd HH:mm)
        public string VpnSubWarned { get; set; }        // о каких этапах подписки уже напомнили (ключи через |, см. Launcher.SubscriptionWarnings)
        public bool VpnHelpDone { get; set; }           // подсказку «Как начать» на странице VPN закрыли
        public bool VpnAutoBest { get; set; }            // при подключении выбирать самый быстрый сервер и уходить с упавшего
        public string VpnAutoSource { get; set; }
        public List<string> VpnAutoCountries { get; set; }
        public bool VpnAutoFallback { get; set; }
        public VpnRouteDraft PendingVpnRoutes { get; set; }
        public bool VpnKillSwitch { get; set; }
        public List<string> VpnProtectedApps { get; set; }
        public bool VpnHideDead { get; set; }            // в списке серверов не показывать те, что при проверке не работали
        public string LastSeenVersion { get; set; }      // для окна «Что нового» после обновления

        // launcher.json не было — первая установка (или после удаления); не сохраняется в файл
        [ScriptIgnore] public static bool Fresh { get; private set; }
        [ScriptIgnore] public static bool Broken { get; private set; }   // launcher.json был, но не прочитался — настройки по умолчанию
        public List<string> Favorites { get; set; }
        public List<string> MySites { get; set; }   // свои сайты для карточек на главной (до трёх); сторож их не учитывает
        public List<string> CollapsedGroups { get; set; }            // свёрнутые группы в списке стратегий
        public Dictionary<string, string> PickScores { get; set; }   // стратегия -> "открылось/всего/среднее мс" из последнего подбора
        public Dictionary<string, string> PickDetails { get; set; }  // стратегия -> "Сайт=мс;Сайт=-1" (-1 — не открылся) из последнего подбора
        public string PickDate { get; set; }
        public List<string> BlockedSites { get; set; }   // не открылись ни с одной стратегией: провайдер режет их по адресу, zapret не поможет
        public string SkipVersion { get; set; }
        public string LauncherRepo { get; set; }
        public Dictionary<string, NetProfile> NetworkProfiles { get; set; }

        public Config()
        {
            Strategy = "general.bat"; AutoUpdate = true; Watchdog = true; VpnPause = true; NetworkProfilesEnabled = true; Toasts = true;
            Language = "auto"; Theme = "dark"; Accent = "violet"; Scale = 100;   // новые установки — фиолетовый акцент
            SkipVersion = ""; LauncherRepo = Consts.LauncherRepo; PickDate = "";
            NetworkProfiles = new Dictionary<string, NetProfile>();
            Favorites = new List<string>();
            MySites = new List<string>();
            CollapsedGroups = new List<string>();
            PickScores = new Dictionary<string, string>();
            PickDetails = new Dictionary<string, string>();
            BlockedSites = new List<string>();
            SecureDns = ""; DnsAdapters = new List<string>(); IpsetUpdated = "";
            VpnServers = new List<VpnServer>(); VpnDomains = new List<string>(); VpnApps = new List<string>(); VpnMode = "split"; VpnSubscription = "";
            VpnSubscriptions = new List<VpnSubscription>();
            VpnProtectedApps = new List<string>();
            ConnectionPresets = new List<ConnectionPreset>();
            VpnAppProfiles = new List<VpnAppProfile>();
        }

        public static Config Load()
        {
            Config c = null;
            string raw = null;
            bool exists = File.Exists(Paths.Config);
            try
            {
                if (exists)
                {
                    raw = File.ReadAllText(Paths.Config, Encoding.UTF8);
                    c = new JavaScriptSerializer().Deserialize<Config>(raw);
                }
            }
            catch (Exception e) { Log.Write("Не удалось прочитать launcher.json: " + e.Message); }
            // файл есть, но не читается (обрезан, пустой): откладываем его и ведём себя как новая установка — лаунчер предложит автокопию
            if (exists && c == null)
            {
                try { Util.WritePrivateText(Paths.Config + ".broken", raw ?? File.ReadAllText(Paths.Config, Encoding.UTF8)); } catch { }
                Log.Write("launcher.json повреждён — сохранён как launcher.json.broken");
                raw = null;
                Broken = true;
            }
            if (c == null) c = new Config();
            // приветствие показываем только новым установкам, не тем, кто уже пользуется лаунчером
            if (raw != null && !raw.Contains("\"OnboardingDone\"")) c.OnboardingDone = true;
            Fresh = raw == null;
            if (c.Favorites == null) c.Favorites = new List<string>();
            if (c.MySites == null) c.MySites = new List<string>();
            if (c.PickScores == null) c.PickScores = new Dictionary<string, string>();
            if (c.PickDetails == null) c.PickDetails = new Dictionary<string, string>();
            if (c.BlockedSites == null) c.BlockedSites = new List<string>();
            if (c.CollapsedGroups == null) c.CollapsedGroups = new List<string>();
            if (c.DnsAdapters == null) c.DnsAdapters = new List<string>();
            if (c.SecureDns == null) c.SecureDns = "";
            if (c.IpsetUpdated == null) c.IpsetUpdated = "";
            if (c.VpnServers == null) c.VpnServers = new List<VpnServer>();
            if (c.VpnDomains == null) c.VpnDomains = new List<string>();
            if (c.VpnApps == null) c.VpnApps = new List<string>();
            if (c.VpnAppProfiles == null) c.VpnAppProfiles = new List<VpnAppProfile>();
            if (c.VpnProtectedApps == null || (raw != null && !raw.Contains("\"VpnProtectedApps\"")))
                c.VpnProtectedApps = c.VpnKillSwitch ? VpnFirewall.AppScope(c.VpnApps).Take(VpnFirewall.MaxApps).ToList() : new List<string>();
            if (c.VpnMode != "all" && c.VpnMode != "ru") c.VpnMode = "split";
            if (c.PendingVpnRoutes != null && !c.PendingVpnRoutes.Valid()) c.PendingVpnRoutes = null;
            if (c.VpnSubscriptions == null) c.VpnSubscriptions = new List<VpnSubscription>();
            if (!string.IsNullOrEmpty(c.VpnSubscription) && !c.VpnSubscriptions.Any(s => s.Url == c.VpnSubscription))
                c.VpnSubscriptions.Add(new VpnSubscription { Id = Guid.NewGuid().ToString("N"), Url = c.VpnSubscription,
                    Info = c.VpnSubInfo, Updated = c.VpnSubUpdated, Warned = c.VpnSubWarned, Legacy = true });
            c.VpnSubscription = "";
            if (c.VpnSelected < 0 || c.VpnSelected >= c.VpnServers.Count) c.VpnSelected = 0;
            if (c.LastSeenVersion == null) c.LastSeenVersion = "";
            if (c.VpnSubInfo == null) c.VpnSubInfo = "";
            if (c.VpnSubUpdated == null) c.VpnSubUpdated = "";
            if (string.IsNullOrEmpty(c.Accent)) c.Accent = "teal";
            if (c.Scale != 90 && c.Scale != 115 && c.Scale != 130) c.Scale = 100;
            if (c.PickDate == null) c.PickDate = "";
            if (string.IsNullOrEmpty(c.Theme)) c.Theme = "dark";
            if (c.NetworkProfiles == null) c.NetworkProfiles = new Dictionary<string, NetProfile>();
            if (string.IsNullOrEmpty(c.LauncherRepo)) c.LauncherRepo = Consts.LauncherRepo;
            if (c.SkipVersion == null) c.SkipVersion = "";
            if (string.IsNullOrEmpty(c.Strategy)) c.Strategy = "general.bat";
            if (string.IsNullOrEmpty(c.Language)) c.Language = "auto";
            if (c.ConnectionPresets == null) c.ConnectionPresets = new List<ConnectionPreset>();
            c.ConnectionPresets.RemoveAll(p => p == null || !p.Valid());
            return c;
        }

        // Чтение конфигурации доступно второму экземпляру. Восстанавливает пробу только владелец мьютекса.
        internal bool RecoverTrial()
        {
            var point = TrialBackup;
            if (point == null) return true;
            if (!point.Valid()) return false;
            var server = point.Resolve(this);
            if ((point.Server != null && server == null) || !point.PermitsServer(this, server)) return false;
            point.Apply(this);
            TrialBackup = null;
            try { Save(); }
            catch { TrialBackup = point; throw; }
            return true;
        }

        public void Save()
        {
            // через временный файл: сбой питания посреди записи не оставит обрезанный launcher.json (в нём ключи VPN)
            try
            {
                Util.WritePrivateText(Paths.Config, new JavaScriptSerializer().Serialize(this));
            }
            catch (Exception e) { Log.Write("Не удалось сохранить launcher.json: " + e.Message); throw; }
        }
    }

    static class Log
    {
        public static event Action<string> Line;
        static readonly object sync = new object();
        const long MaxSize = 1024 * 1024;   // больше 1 МБ — старый журнал уходит в launcher.log.1
        static int writes;
        static readonly Queue<KeyValuePair<long, string>> recent = new Queue<KeyValuePair<long, string>>();

        static void TrimRecent(long now)
        {
            while (recent.Count > 512 || (recent.Count > 0 && now - recent.Peek().Key > Stopwatch.Frequency * 60))
                recent.Dequeue();
        }

        public static string Recent()
        {
            lock (sync)
            {
                TrimRecent(Stopwatch.GetTimestamp());
                return string.Join(Environment.NewLine, recent.Select(entry => entry.Value));
            }
        }

        public static void Write(string message)
        {
            string line;
            lock (sync)
            {
                line = "[" + DateTime.Now.ToString("dd.MM HH:mm:ss") + "] " + I18n.T(message);
                long now = Stopwatch.GetTimestamp();
                recent.Enqueue(new KeyValuePair<long, string>(now, line));
                TrimRecent(now);
                try
                {
                    if (writes++ % 50 == 0 && File.Exists(Paths.Log) && new FileInfo(Paths.Log).Length > MaxSize)
                    {
                        File.Delete(Paths.Log + ".1");
                        File.Move(Paths.Log, Paths.Log + ".1");
                    }
                    File.AppendAllText(Paths.Log, line + "\r\n", Encoding.UTF8);
                }
                catch { }
            }
            Action<string> h = Line;
            if (h != null) h(line);
        }
    }

    // Состояние обхода за последние сутки: по букве на минуту (o — работал, p — пауза из-за VPN, e — ошибка, f — выключен).
    // Минуты, когда лаунчер не работал (компьютер выключен), просто отсутствуют
    static class StateHistory
    {
        static readonly SortedDictionary<DateTime, char> minutes = new SortedDictionary<DateTime, char>();
        static int unsaved;

        public static void Load()
        {
            DateTime from = DateTime.Now.AddHours(-24);
            foreach (string line in Util.ReadLines(Paths.History))
            {
                string[] p = line.Split(' ');
                DateTime t;
                if (p.Length == 2 && p[1].Length == 1 &&
                    DateTime.TryParseExact(p[0], "yyyyMMddHHmm", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out t) && t >= from)
                    minutes[t] = p[1][0];
            }
        }

        public static void Record(string state)
        {
            DateTime now = DateTime.Now;
            DateTime m = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0);
            minutes[m] = state == "on" ? 'o' : state == "pause" ? 'p' : state == "error" ? 'e' : 'f';
            foreach (DateTime old in minutes.Keys.Where(k => k < now.AddHours(-24)).ToList()) minutes.Remove(old);
            if (++unsaved >= 5) Save();
        }

        public static void Save()
        {
            unsaved = 0;
            try { Util.WriteLines(Paths.History, minutes.Select(kv => kv.Key.ToString("yyyyMMddHHmm") + " " + kv.Value)); } catch { }
        }

        public static List<KeyValuePair<DateTime, char>> Last24h()
        {
            DateTime from = DateTime.Now.AddHours(-24);
            return minutes.Where(kv => kv.Key >= from).ToList();
        }
    }

    public class Release
    {
        public string Version;
        public string Url;
        public string Name;
        public string Sha256;   // контрольная сумма файла из GitHub (поле digest); null — GitHub её не дал
    }

    static class Util
    {
        internal static bool ProcessAt(Process process, string path)
        {
            try { return string.Equals(process.MainModule.FileName, path, StringComparison.OrdinalIgnoreCase); }
            catch (InvalidOperationException) { return false; }
            catch (System.ComponentModel.Win32Exception) { return false; }
        }
        public static readonly HttpClient Http = CreateHttp();

        static HttpClient CreateHttp()
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            HttpClient c = new HttpClient();
            c.Timeout = TimeSpan.FromMinutes(5);
            c.DefaultRequestHeaders.UserAgent.ParseAdd("ZapretLauncher/" + Consts.Version);
            return c;
        }

        // Запуск консольной утилиты без окна; возвращает код выхода
        public static int Run(string exe, string args)
        {
            string output;
            return Run(exe, args, out output);
        }

        // output — stdout и stderr вместе; -1 — утилита не уложилась в timeoutMs и снята. Оба потока читаются одновременно:
        // иначе утилита, заполнившая stderr, ждала бы нас, а мы её. Системные утилиты пишут в OEM-866, sing-box и AmneziaWG — в UTF-8
        public static int Run(string exe, string args, out string output, int timeoutMs = 30000, Encoding encoding = null, string workDir = null)
        {
            ProcessStartInfo psi = new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            psi.StandardOutputEncoding = psi.StandardErrorEncoding = encoding ?? Encoding.GetEncoding(866);
            if (workDir != null) psi.WorkingDirectory = workDir;
            using (Process p = Process.Start(psi))
            {
                Task<string> err = p.StandardError.ReadToEndAsync(), outp = p.StandardOutput.ReadToEndAsync();
                if (!p.WaitForExit(timeoutMs)) { try { p.Kill(); } catch { } output = "превышено время ожидания"; return -1; }
                output = outp.Result + err.Result;
                return p.ExitCode;
            }
        }

        public static Task<int> RunAsync(string exe, string args) { return Task.Run(() => Run(exe, args)); }

        public static bool TestNewer(string latest, string local)
        {
            if (string.IsNullOrEmpty(local)) return true;
            if (string.IsNullOrEmpty(latest)) return false;
            Version a, b;
            if (System.Version.TryParse(latest, out a) && System.Version.TryParse(local, out b)) return a > b;
            return latest != local;
        }

        public static async Task<string> GetString(string url, int timeoutSec)
        {
            using (System.Threading.CancellationTokenSource cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(timeoutSec)))
            {
                HttpResponseMessage r = await Http.GetAsync(url, cts.Token);
                r.EnsureSuccessStatusCode();
                return await r.Content.ReadAsStringAsync();
            }
        }

        // Скачивает файл релиза и сверяет SHA-256 с тем, что сообщил GitHub: битая или подменённая загрузка не установится
        public static async Task Download(Release release, string file, System.Threading.CancellationToken cancellation = default(System.Threading.CancellationToken))
        {
            try
            {
                using (var timeout = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(cancellation))
                {
                    timeout.CancelAfter(Http.Timeout);
                    using (HttpResponseMessage r = await Http.GetAsync(release.Url, HttpCompletionOption.ResponseHeadersRead, timeout.Token))
                    {
                        r.EnsureSuccessStatusCode();
                        using (Stream src = await r.Content.ReadAsStreamAsync())
                        using (FileStream dst = File.Create(file))
                        using (timeout.Token.Register(() => src.Dispose()))
                            await src.CopyToAsync(dst, 81920, timeout.Token);
                    }
                }
            }
            catch
            {
                try { File.Delete(file); } catch { }
                cancellation.ThrowIfCancellationRequested();
                throw;
            }
            cancellation.ThrowIfCancellationRequested();
            if (release.Sha256 == null) return;
            string actual = await Task.Run(() =>
            {
                using (FileStream fs = File.OpenRead(file))
                using (System.Security.Cryptography.SHA256 sha = System.Security.Cryptography.SHA256.Create())
                    return string.Concat(sha.ComputeHash(fs).Select(b => b.ToString("x2")));
            });
            if (!actual.Equals(release.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                try { File.Delete(file); } catch { }
                throw new Exception("Контрольная сумма " + release.Name + " не совпала — файл повреждён или подменён, установка отменена");
            }
            Log.Write("Контрольная сумма " + release.Name + " совпала");
        }

        // Последний релиз репозитория; assetMatch выбирает нужный файл
        public static async Task<Release> LatestRelease(string repo, Func<string, bool> assetMatch, System.Threading.CancellationToken cancellation = default(System.Threading.CancellationToken))
        {
            string json;
            using (var timeout = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(cancellation))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                using (var response = await Http.GetAsync("https://api.github.com/repos/" + repo + "/releases/latest", timeout.Token))
                {
                    response.EnsureSuccessStatusCode();
                    json = await response.Content.ReadAsStringAsync();
                }
            }
            Dictionary<string, object> r = (Dictionary<string, object>)new JavaScriptSerializer().DeserializeObject(json);
            string tag = ((string)r["tag_name"]).TrimStart('v');
            foreach (object o in (object[])r["assets"])
            {
                Dictionary<string, object> a = (Dictionary<string, object>)o;
                string name = (string)a["name"];
                if (assetMatch(name))
                {
                    Release rel = new Release();
                    rel.Version = tag; rel.Name = name; rel.Url = (string)a["browser_download_url"];
                    object digest;
                    if (a.TryGetValue("digest", out digest) && digest is string && ((string)digest).StartsWith("sha256:"))
                        rel.Sha256 = ((string)digest).Substring(7);
                    return rel;
                }
            }
            throw new Exception("В релизе " + repo + " " + tag + " нет нужного файла");
        }

        public static void WriteAtomicText(string path, string text) { WriteText(path, text, false); }

        public static void WritePrivateText(string path, string text) { WriteText(path, text, true); }

        static void WriteText(string path, string text, bool secret)
        {
            string tmp = secret ? path + ".tmp-" + Guid.NewGuid().ToString("N") : path + ".tmp";
            try
            {
                byte[] data = new UTF8Encoding(false).GetBytes(text);
                System.Security.AccessControl.FileSecurity acl = null;
                if (secret)
                {
                    acl = new System.Security.AccessControl.FileSecurity();
                    InstallDirectorySecurity.SetPrivateRules(acl, System.Security.AccessControl.InheritanceFlags.None);
                }
                using (FileStream fs = secret
                    ? new FileStream(tmp, FileMode.CreateNew, System.Security.AccessControl.FileSystemRights.Write, FileShare.None, 4096, FileOptions.None, acl)
                    : new FileStream(tmp, FileMode.Create, FileAccess.Write))
                {
                    fs.Write(data, 0, data.Length);
                    fs.Flush(true);
                }
                if (secret) InstallDirectorySecurity.PublishPrivateFile(tmp, path);
                else if (File.Exists(path)) File.Replace(tmp, path, null);
                else File.Move(tmp, path);
            }
            finally { if (File.Exists(tmp)) File.Delete(tmp); }
        }

        public static void WriteLines(string path, IEnumerable<string> lines)
        {
            File.WriteAllLines(path, lines, new UTF8Encoding(false));   // без BOM — так их читают winws и Python
        }

        public static string[] ReadLines(string path)
        {
            return File.Exists(path) ? File.ReadAllLines(path) : new string[0];
        }
    }
}
