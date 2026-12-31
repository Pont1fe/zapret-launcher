// zapret: стратегии, запуск winws, списки, Game Filter, IPSet, установка, обновление и откат
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.ServiceProcess;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace ZapretLauncher
{
    public class GameFilter
    {
        public string Mode = "disabled";
        public string Tcp = "1024-65535";
        public string Udp = "1024-65535";
    }

    static class Zapret
    {
        // Версию спрашивают каждую секунду — service.bat перечитываем, только когда он изменился
        static readonly Dictionary<string, KeyValuePair<DateTime, string>> versionCache = new Dictionary<string, KeyValuePair<DateTime, string>>();

        public static string VersionOf(string dir)
        {
            string svc = Path.Combine(dir, "service.bat");
            if (!File.Exists(svc)) return null;
            DateTime stamp = File.GetLastWriteTimeUtc(svc);
            KeyValuePair<DateTime, string> cached;
            if (versionCache.TryGetValue(svc, out cached) && cached.Key == stamp) return cached.Value;
            Match m = Regex.Match(File.ReadAllText(svc), "set \"LOCAL_VERSION=([^\"]+)\"");
            string version = m.Success ? m.Groups[1].Value : null;
            versionCache[svc] = new KeyValuePair<DateTime, string>(stamp, version);
            return version;
        }

        public static string LocalVersion { get { return VersionOf(Paths.Zapret); } }

        static readonly string[] EngineNames = { "winws2", "winws" };

        internal static string EnginePath(string dir)
        {
            return EngineNames.Select(name => Path.Combine(dir, "bin", name + ".exe")).FirstOrDefault(File.Exists);
        }

        internal static bool NeedsLegacyEngine(string launcherVersion, string dir)
        {
            Version version;
            return Path.GetFileName(EnginePath(dir)) == "winws2.exe" &&
                (!Version.TryParse(launcherVersion, out version) || version < new Version(4, 1, 3));
        }

        internal static bool HasLegacyBackup
        {
            get { return Path.GetFileName(EnginePath(Paths.Backup)) == "winws.exe" && VersionOf(Paths.Backup) != null; }
        }

        internal static Process[] AllWinws()
        {
            return EngineNames.SelectMany(Process.GetProcessesByName).ToArray();
        }

        internal static bool OwnsWinws(Process process)
        {
            return EngineNames.Any(name => Util.ProcessAt(process, Paths.InZapret(Path.Combine("bin", name + ".exe"))));
        }

        public static Process[] Winws() { return AllWinws().Where(OwnsWinws).ToArray(); }

        // Список процессов — дорогой вызов, а Running спрашивают много раз за секунду: ответ живёт 300 мс
        static bool runningCached;
        static int runningAt;
        public static bool Running
        {
            get
            {
                int now = Environment.TickCount;
                if (runningAt == 0 || unchecked(now - runningAt) > 300) { runningCached = Winws().Length > 0; runningAt = now == 0 ? 1 : now; }
                return runningCached;
            }
        }
        static void ResetRunning() { runningAt = 0; }

        // Служба zapret из service.bat (null — не установлена)
        public static ServiceController Service()
        {
            if (AppVersion.IsTest) return null;
            try
            {
                ServiceController s = new ServiceController("zapret");
                ServiceControllerStatus probe = s.Status;   // бросает исключение, если службы нет
                return s;
            }
            catch { return null; }
        }

        public static bool ServiceRunning
        {
            get
            {
                ServiceController s = Service();
                try { return s != null && s.Status == ServiceControllerStatus.Running; } catch { return false; }
            }
        }

        internal static Task SetServiceRunning(bool running)
        {
            return Task.Run(() =>
            {
                using (var service = new ServiceController("zapret"))
                {
                    var target = running ? ServiceControllerStatus.Running : ServiceControllerStatus.Stopped;
                    var pending = running ? ServiceControllerStatus.StartPending : ServiceControllerStatus.StopPending;
                    var status = service.Status;
                    if (status == target) return;
                    if (status != pending)
                    {
                        if (running) service.Start();
                        else service.Stop();
                    }
                    service.WaitForStatus(target, TimeSpan.FromSeconds(15));
                }
            });
        }

        public static List<string> Strategies()
        {
            if (!Directory.Exists(Paths.Zapret)) return new List<string>();
            return Directory.GetFiles(Paths.Zapret, "*.bat")
                .Select(Path.GetFileName)
                .Where(n => !n.StartsWith("service", StringComparison.OrdinalIgnoreCase))
                .OrderBy(n => n.Equals("general.bat", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(n => Regex.Replace(n, @"\d+", m => m.Value.PadLeft(8, '0')), StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        // "general (FAKE TLS AUTO ALT2).bat" -> FAKE TLS AUTO ALT2
        public static string Title(string file)
        {
            Match m = Regex.Match(file ?? "", @"\((.+)\)");
            return m.Success ? m.Groups[1].Value : "Стандартная";
        }

        public static string Badge(string file)
        {
            string title = Title(file);
            if (title == "Стандартная") return "G";
            string[] words = title.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            string badge = words[0].Substring(0, 1);
            if (words.Length > 1 && words[words.Length - 1].StartsWith("ALT")) badge += "A";
            Match d = Regex.Match(title, @"(\d+)$");
            if (d.Success) badge += d.Groups[1].Value;
            return badge;
        }

        public static string Color(string file)
        {
            string t = Title(file);
            if (t.StartsWith("ALT")) return "#7B6CF6";
            if (t.StartsWith("FAKE TLS")) return "#E0901A";
            if (t.StartsWith("SIMPLE FAKE")) return "#14A37F";
            if (t.StartsWith("EXP")) return "#E5484D";
            return "#3B82F6";
        }

        // ---------- Списки (аналог load_user_lists из service.bat) ----------
        public static void InitUserLists()
        {
            string lists = Paths.InZapret("lists");
            if (!Directory.Exists(lists)) return;
            Dictionary<string, string[]> defaults = new Dictionary<string, string[]>();
            defaults["ipset-exclude-user.txt"] = new[] { Consts.IpsetPlaceholder };
            defaults["list-general-user.txt"] = new[] { "# Never leave this file empty", "domain.example.abc" };
            defaults["list-exclude-user.txt"] = new[] { "domain.example.abc" };
            foreach (KeyValuePair<string, string[]> kv in defaults)
            {
                string path = Path.Combine(lists, kv.Key);
                if (!File.Exists(path)) Util.WriteLines(path, kv.Value);
            }
        }

        public static string UserListPath(string kind) { return Paths.InZapret(@"lists\list-" + kind + "-user.txt"); }

        // Домены пользователя без комментариев, заглушки и блока Telegram
        public static List<string> UserDomains(string kind)
        {
            InitUserLists();
            List<string> result = new List<string>();
            bool inBlock = false;
            foreach (string line in Util.ReadLines(UserListPath(kind)))
            {
                string t = line.Trim();
                if (t == Consts.HostsBegin) { inBlock = true; continue; }
                if (t == Consts.HostsEnd) { inBlock = false; continue; }
                if (inBlock || t.Length == 0 || t.StartsWith("#") || t == "domain.example.abc") continue;
                result.Add(t);
            }
            return result;
        }

        public static void SaveUserDomains(string kind, IEnumerable<string> domains)
        {
            string path = UserListPath(kind);
            List<string> block = new List<string>();
            bool inBlock = false;
            foreach (string line in Util.ReadLines(path))
            {
                if (line.Trim() == Consts.HostsBegin) inBlock = true;
                if (inBlock) block.Add(line);
                if (line.Trim() == Consts.HostsEnd) inBlock = false;
            }
            List<string> output = new List<string>();
            if (kind == "general") output.Add("# Never leave this file empty");
            List<string> unique = domains.Where(d => !string.IsNullOrEmpty(d)).Distinct().ToList();
            if (unique.Count > 0) output.AddRange(unique); else output.Add("domain.example.abc");
            output.AddRange(block);
            Util.WriteLines(path, output);
        }

        // "https://www.Example.com/path" -> example.com; кириллические домены — в punycode
        public static string NormalizeDomain(string text)
        {
            string d = (text ?? "").Trim().ToLowerInvariant();
            d = Regex.Replace(d, @"^[a-z][a-z0-9+.-]*://", "");
            d = Regex.Replace(d, @"[/?#].*$", "");
            d = Regex.Replace(d, @":\d+$", "");
            d = Regex.Replace(d, @"^\*\.", "");
            return ValidateDomain(Regex.Replace(d, @"^www\.", ""));
        }

        internal static string ValidateDomain(string d)
        {
            d = d.TrimEnd('.');
            if (d.Length == 0) return null;
            try { d = new IdnMapping().GetAscii(d); } catch { return null; }
            // зона — не из одних цифр, чтобы IP-адреса из списков вроде hosts не принимались за домены
            if (!Regex.IsMatch(d, @"^(?=.{1,253}$)([a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\.)+(?=[a-z0-9-]*[a-z])[a-z0-9-]{2,63}$")) return null;
            return d;
        }

        // ---------- Game Filter (формат utils\game_filter.enabled как в service.bat) ----------
        public static GameFilter ReadGameFilter()
        {
            GameFilter gf = new GameFilter();
            string file = Paths.InZapret(@"utils\game_filter.enabled");
            Regex range = new Regex(@"^\d+(-\d+)?(,\d+(-\d+)?)*$");
            foreach (string line in Util.ReadLines(file))
            {
                string[] kv = line.Split(new[] { '=' }, 2);
                string key = kv[0].Trim().ToLowerInvariant();
                string value = kv.Length > 1 ? kv[1].Trim() : "";
                if (key == "mode" && value.Length > 0) gf.Mode = value;
                else if (key == "all") gf.Mode = "all";
                else if (key == "tcp") { if (value.Length == 0) gf.Mode = "tcp"; else if (range.IsMatch(value)) gf.Tcp = value; }
                else if (key == "udp") { if (value.Length == 0) gf.Mode = "udp"; else if (range.IsMatch(value)) gf.Udp = value; }
            }
            return gf;
        }

        public static void SetGameFilter(string mode)
        {
            GameFilter gf = ReadGameFilter();
            Util.WriteLines(Paths.InZapret(@"utils\game_filter.enabled"), new[] { "mode=" + mode, "tcp=" + gf.Tcp, "udp=" + gf.Udp });
            Log.Write("Game Filter: " + mode);
        }

        // ---------- IPSet: none / loaded / any ----------
        public static string IpsetMode(string dir)
        {
            string file = Path.Combine(dir, @"lists\ipset-all.txt");
            if (!File.Exists(file)) return null;
            string content = File.ReadAllText(file);
            if (string.IsNullOrWhiteSpace(content)) return "any";
            if (content.Contains(Consts.IpsetPlaceholder)) return "none";
            return "loaded";
        }

        public static async Task SetIpset(string mode)
        {
            await SetIpsetIn(Paths.Zapret, mode, FetchIpset);
            Log.Write("IPSet: " + mode);
        }

        internal static async Task SetIpsetIn(string dir, string mode, Func<Task<string>> fetch)
        {
            string file = Path.Combine(dir, @"lists\ipset-all.txt");
            string backup = file + ".backup";
            string current = IpsetMode(dir);
            if (current == mode) return;
            if (current == "loaded") File.Copy(file, backup, true);   // настоящий список храним в .backup
            if (mode == "any") Util.WriteAtomicText(file, "");
            else if (mode == "none") Util.WriteAtomicText(file, Consts.IpsetPlaceholder + Environment.NewLine);
            else if (mode == "loaded")
                Util.WriteAtomicText(file, File.Exists(backup) ? File.ReadAllText(backup) : await fetch());
        }

        static async Task<string> FetchIpset()
        {
            string content = await Util.GetString(Consts.IpsetUrl + "?t=" + DateTime.Now.Ticks, 20);
            string[] lines = content.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToArray();
            if (lines.Length < 10) throw new Exception("Скачанный список IPSet подозрительно короткий — не применяю");
            return string.Join(Environment.NewLine, lines) + Environment.NewLine;
        }

        public static async Task UpdateIpsetList()
        {
            string content = await FetchIpset();
            string file = Paths.InZapret(@"lists\ipset-all.txt");
            Util.WriteAtomicText(IpsetMode(Paths.Zapret) == "loaded" ? file : file + ".backup", content);
            Log.Write("Список IPSet обновлён");
        }

        // ---------- Аргументы стратегии ----------
        // Достаёт из general*.bat аргументы winws.exe и подставляет переменные; null — формат незнакомый
        public static string StrategyArgs(string bat)
        {
            string text = Regex.Replace(File.ReadAllText(bat), @"\^\r?\n", " ");
            string line = text.Split('\n').FirstOrDefault(l => l.Contains("winws.exe\""));
            if (line == null) return null;
            string args = line.Substring(line.IndexOf("winws.exe\"") + "winws.exe\"".Length).TrimEnd('\r');
            GameFilter gf = ReadGameFilter();
            string tcp = gf.Mode == "all" || gf.Mode == "tcp" ? gf.Tcp : "12";
            string udp = gf.Mode == "all" || gf.Mode == "udp" ? gf.Udp : "12";
            args = args.Replace("%BIN%", Paths.InZapret(@"bin\")).Replace("%LISTS%", Paths.InZapret(@"lists\"))
                .Replace("%~dp0", Paths.Zapret + "\\").Replace("%GameFilterTCP%", tcp).Replace("%GameFilterUDP%", udp)
                .Replace("%GameFilter%", tcp);
            args = Regex.Replace(args, @"\^(.)", "$1");   // экранирование cmd: ^! -> !
            if (Regex.IsMatch(args, @"%[^%\s]+%|[&|<>]")) return null;
            return args.Trim();
        }

        public static bool SafeStrategyName(string name)
        {
            return !string.IsNullOrEmpty(name) && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && name == Path.GetFileName(name) &&
                name.EndsWith(".bat", StringComparison.OrdinalIgnoreCase) &&
                !name.StartsWith("service", StringComparison.OrdinalIgnoreCase);
        }

        // ---------- Запуск и остановка ----------
        public static async Task Stop(bool unloadDriver)
        {
            Process[] procs = Winws();
            foreach (Process p in procs) { try { p.Kill(); } catch { } }
            if (procs.Length > 0)
            {
                await Task.Run(() => { foreach (Process p in procs) { try { p.WaitForExit(5000); } catch { } } });
                Log.Write("Обход остановлен");
            }
            ResetRunning();
            if (unloadDriver && AllWinws().Length == 0 && Conflicts.OtherDpiTools().Count == 0) await UnloadDriver();
        }

        public static async Task UnloadDriver()
        {
            foreach (string name in new[] { "WinDivert", "WinDivert14" })
            {
                await Util.RunAsync("sc.exe", "stop " + name);
                await Util.RunAsync("sc.exe", "delete " + name);
            }
        }

        public static async Task RemoveService()
        {
            await Util.RunAsync("sc.exe", "stop zapret");
            await Util.RunAsync("sc.exe", "delete zapret");
            await Task.Delay(500);
            Log.Write("Служба zapret (из service.bat) удалена");
        }

        // Запускает winws со стратегией; бросает исключение, если он не поднялся.
        // fast — для подбора: проверки системы уже сделаны первым запуском, ждём меньше
        public static async Task Start(string strategy, bool fast = false)
        {
            if (!SafeStrategyName(strategy) || !Strategies().Contains(strategy, StringComparer.OrdinalIgnoreCase)) throw new Exception("Недопустимая стратегия");
            string bat = Paths.InZapret(strategy);
            if (!File.Exists(bat)) throw new Exception("Стратегия не найдена: " + strategy);
            string engine = EnginePath(Paths.Zapret);
            if (engine == null) throw new FileNotFoundException("Не найден исполняемый файл ядра zapret.");
            await Stop(false);
            if (!fast)
            {
                // Драйвер от другой установки zapret выгружаем, если им больше никто не пользуется
                if (Conflicts.ForeignWinDivert() != null && Conflicts.OtherDpiTools().Count == 0 && AllWinws().Length == 0)
                {
                    Log.Write("Выгружаю драйвер WinDivert от другой установки zapret");
                    await UnloadDriver();
                }
                InitUserLists();
                await Util.RunAsync("netsh.exe", "interface tcp set global timestamps=enabled");
            }

            bool started = false;
            ProcessStartInfo launch = StrategyProcess(bat, engine);
            try
            {
                using (Process launcher = Process.Start(launch))
                {
                    for (int i = 0; i < 30 && !started; i++) { await Task.Delay(100); started = Winws().Length > 0; }
                    if (started) { await Task.Delay(fast ? 600 : 1500); started = Winws().Length > 0; }
                    if (!started && launch.Arguments == HiddenStrategyCommand && !launcher.HasExited) launcher.Kill();
                }
            }
            finally
            {
                if (launch.Arguments == HiddenStrategyCommand)
                    try { File.Delete(Path.Combine(launch.WorkingDirectory, HiddenStrategyName)); }
                    catch (IOException e) { Log.Write(e.Message); }
                    catch (UnauthorizedAccessException e) { Log.Write(e.Message); }
            }
            ResetRunning();
            if (!started)
                throw new Exception(Path.GetFileName(engine) + ": " + I18n.T("Ядро zapret не запустилось.") + " " +
                    "Чтобы увидеть ошибку, запустите «" + strategy + "» из папки zapret вручную.");
        }

        const string HiddenStrategyName = ".launcher-strategy.cmd";
        const string HiddenStrategyCommand = "/d /c \"" + HiddenStrategyName + "\"";

        internal static ProcessStartInfo StrategyProcess(string bat, string engine)
        {
            // Сценарии zapret2 разворачивают настройки Lua и YouTube WS через service.bat.
            bool zapret2 = Path.GetFileNameWithoutExtension(engine) == "winws2";
            string args = zapret2 ? null : StrategyArgs(bat);
            if (args != null)
                return new ProcessStartInfo(engine, args) {
                    WorkingDirectory = Path.GetDirectoryName(engine), UseShellExecute = false, CreateNoWindow = true
                };

            string directory = Path.GetDirectoryName(bat);
            string command = "/d /c \"\"" + bat + "\"\"";
            if (zapret2)
            {
                string source = File.ReadAllText(bat);
                // /min создаёт отдельную консоль. /b запускает ядро в скрытой консоли cmd.
                string hidden = Regex.Replace(source, @"(?im)^([ \t]*start[ \t]+""[^""\r\n]*""[ \t]+)/min(?=[ \t]+""%BIN%winws2\.exe"")", "$1/b");
                if (hidden != source)
                {
                    Util.WriteAtomicText(Path.Combine(directory, HiddenStrategyName), hidden);
                    command = HiddenStrategyCommand;
                }
            }
            else Log.Write("Незнакомый формат стратегии — запускаю .bat напрямую");
            var psi = new ProcessStartInfo("cmd.exe", command) {
                WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true
            };
            psi.EnvironmentVariables["NO_UPDATE_CHECK"] = "1";
            return psi;
        }

        // ---------- Установка, обновление, откат ----------
        internal static string DistributionDirectory(string extracted)
        {
            foreach (string service in Directory.GetFiles(extracted, "service.bat", SearchOption.AllDirectories))
            {
                string dir = Path.GetDirectoryName(service);
                string engine = EnginePath(dir);
                if (engine == null || !File.Exists(Path.Combine(dir, "general.bat")) || VersionOf(dir) == null)
                    continue;
                if (!new[] { "WinDivert.dll", "WinDivert64.sys", "cygwin1.dll" }.All(name => File.Exists(Path.Combine(dir, "bin", name))))
                    continue;
                if (Path.GetFileNameWithoutExtension(engine) == "winws2" &&
                    !new[] { "blobs.lua", "zapret-lib.lua", "zapret-antidpi.lua", "wssize-compensate.lua", "wssize-retry.lua" }.All(name => File.Exists(Path.Combine(dir, "lua", name))))
                    continue;
                return dir;
            }
            return null;
        }

        public static async Task Install(Release release, Config cfg, Func<string, Task> startBypass, System.Threading.CancellationToken cancellation = default(System.Threading.CancellationToken))
        {
            RecoverInstallation(Paths.Zapret, Paths.Backup);
            Log.Write("Скачиваю " + release.Name + "...");
            if (Directory.Exists(Paths.Temp)) Directory.Delete(Paths.Temp, true);
            Directory.CreateDirectory(Paths.Temp);
            string zip = Path.Combine(Paths.Temp, "release.zip");
            await Util.Download(release, zip, cancellation);
            string extracted = Path.Combine(Paths.Temp, "x");
            await Task.Run(() => ZipFile.ExtractToDirectory(zip, extracted));

            string newDir = DistributionDirectory(extracted);
            if (newDir == null) throw new Exception("Неожиданная структура архива — обновление отменено");
            cancellation.ThrowIfCancellationRequested();
            await InstallPrepared(newDir, release.Version, cfg, startBypass);
            try { Directory.Delete(Paths.Temp, true); } catch { }
        }

        internal static async Task InstallPrepared(string newDir, string version, Config cfg, Func<string, Task> startBypass)
        {
            CheckServiceEngineChange(newDir);

            string previousStrategy = cfg.Strategy;
            bool wasRunning = Running;
            bool serviceWasRunning = ServiceRunning;
            string ipset = IpsetMode(Paths.Zapret);
            if (Directory.Exists(Paths.Zapret))
            {
                CopyUserFiles(Paths.Zapret, newDir);
                SaveStrategy(Paths.Zapret, previousStrategy);
            }
            if (serviceWasRunning) await SetServiceRunning(false);
            await Stop(true);
            Exception installError = null;
            try
            {
                await InstallDirectory(newDir, Paths.Zapret, Paths.Backup, async () =>
                {
                    Exception activationError = null;
                    try
                    {
                        if (ipset == "any" || ipset == "none") await SetIpset(ipset);
                        if (serviceWasRunning) await SetServiceRunning(true);
                        else if (wasRunning) await startBypass(cfg.Strategy);
                    }
                    catch (Exception e) { activationError = e; }
                    if (activationError != null)
                    {
                        if (serviceWasRunning) await SetServiceRunning(false);
                        await Stop(true);
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(activationError).Throw();
                    }
                });
            }
            catch (Exception e) { installError = e; }
            if (installError != null)
            {
                if (cfg.Strategy != previousStrategy) { cfg.Strategy = previousStrategy; cfg.Save(); }
                if (serviceWasRunning) await SetServiceRunning(true);
                else if (wasRunning) await startBypass(cfg.Strategy);
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(installError).Throw();
            }
            cfg.SkipVersion = "";
            cfg.Save();
            Log.Write("Установлена версия zapret " + version);
        }

        static void CheckServiceEngineChange(string next)
        {
            string currentEngine = Path.GetFileName(EnginePath(Paths.Zapret));
            if (currentEngine != Path.GetFileName(EnginePath(next)) && Service() != null)
                throw new InvalidOperationException(I18n.T("Для смены ядра zapret сначала удалите службу zapret через service.bat."));
        }

        const string InstallPending = ".launcher-install-pending";
        const string RollbackPending = ".launcher-rollback-pending";
        const string SavedStrategy = ".launcher-strategy.txt";

        static void SaveStrategy(string dir, string strategy)
        {
            if (SafeStrategyName(strategy)) Util.WriteAtomicText(Path.Combine(dir, SavedStrategy), strategy);
        }

        internal static void RecoverInstallation(string current, string backup)
        {
            string failed = current + ".unverified";
            if (File.Exists(Path.Combine(current, InstallPending)))
            {
                if (Directory.Exists(failed)) Directory.Delete(failed, true);
                Directory.Move(current, failed);
            }
            string swap = current + ".swap";
            if (Directory.Exists(swap))
            {
                if (VersionOf(swap) == null || EnginePath(swap) == null)
                    throw new IOException("Повреждена папка незавершённого отката zapret: " + swap);
                if (Directory.Exists(current) && Directory.Exists(backup))
                    throw new IOException("Найдены три папки незавершённого отката zapret: " + swap);
                if (Directory.Exists(current) && File.Exists(Path.Combine(swap, RollbackPending)))
                    Directory.Move(current, backup);
                if (!Directory.Exists(current)) Directory.Move(swap, current);
                else Directory.Move(swap, backup);
                File.Delete(Path.Combine(current, RollbackPending));
            }
            string held = backup + ".previous";
            if (!Directory.Exists(current))
            {
                string recovery = VersionOf(backup) != null && EnginePath(backup) != null ? backup : held;
                if (VersionOf(recovery) != null && EnginePath(recovery) != null)
                {
                    Directory.Move(recovery, current);
                    Log.Write("Рабочая папка zapret восстановлена после прерванного обновления");
                }
            }
            if (Directory.Exists(current) && !Directory.Exists(backup) && Directory.Exists(held))
                Directory.Move(held, backup);
            if (Directory.Exists(failed))
                try { Directory.Delete(failed, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            versionCache.Clear();
        }

        public static async Task InstallDirectory(string staging, string current, string backup, Func<Task> activate)
        {
            RecoverInstallation(current, backup);
            string held = backup + ".previous";
            if (Directory.Exists(held))
            {
                if (Directory.Exists(current) && Directory.Exists(backup)) Directory.Delete(held, true);
                else throw new IOException("Найдена незавершённая замена папки: " + held);
            }
            bool saved = false, moved = false, installed = false;
            try
            {
                if (Directory.Exists(backup)) { Directory.Move(backup, held); saved = true; }
                if (Directory.Exists(current)) { Directory.Move(current, backup); moved = true; }
                Util.WriteAtomicText(Path.Combine(staging, InstallPending), "");
                Directory.Move(staging, current);
                installed = true;
                versionCache.Clear();
                await activate();
                File.Delete(Path.Combine(current, InstallPending));
            }
            catch
            {
                if (installed) Directory.Move(current, staging);
                if (moved) Directory.Move(backup, current);
                if (saved) Directory.Move(held, backup);
                versionCache.Clear();
                throw;
            }
            if (saved) { try { Directory.Delete(held, true); } catch (Exception e) { Log.Write("Не удалось убрать старую копию: " + e.Message); } }
        }

        static void CopyUserFiles(string from, string to)
        {
            foreach (string f in Consts.UserFiles)
            {
                string src = Path.Combine(from, f);
                if (File.Exists(src)) File.Copy(src, Path.Combine(to, f), true);
            }
        }

        // Меняет местами zapret и zapret.old; новую версию автообновление после этого пропускает
        public static async Task Rollback(Config cfg, Func<string, Task> startBypass)
        {
            RecoverInstallation(Paths.Zapret, Paths.Backup);
            string old = VersionOf(Paths.Backup);
            if (old == null || EnginePath(Paths.Backup) == null) throw new Exception("Нет сохранённой прошлой версии zapret");
            CheckServiceEngineChange(Paths.Backup);
            string current = LocalVersion;
            bool wasRunning = Running;
            bool serviceWasRunning = ServiceRunning;
            string ipset = IpsetMode(Paths.Zapret);
            string previousStrategy = cfg.Strategy;
            string previousSkip = cfg.SkipVersion;
            string saved = Path.Combine(Paths.Backup, SavedStrategy);
            string restoredStrategy = File.Exists(saved) ? File.ReadAllText(saved) : null;
            SaveStrategy(Paths.Zapret, previousStrategy);
            CopyUserFiles(Paths.Zapret, Paths.Backup);
            if (serviceWasRunning) await SetServiceRunning(false);
            await Stop(true);
            string swap = Paths.Zapret + ".swap";
            Exception rollbackError = null;
            try
            {
                Directory.Move(Paths.Zapret, swap);
                Util.WriteAtomicText(Path.Combine(swap, RollbackPending), "");
                Directory.Move(Paths.Backup, Paths.Zapret);
                versionCache.Clear();
                if (SafeStrategyName(restoredStrategy) && File.Exists(Paths.InZapret(restoredStrategy)))
                    cfg.Strategy = restoredStrategy;
                cfg.SkipVersion = current;
                if (ipset != null) await SetIpset(ipset);
                if (serviceWasRunning) await SetServiceRunning(true);
                else if (wasRunning) await startBypass(cfg.Strategy);
                cfg.Save();
                File.Delete(Path.Combine(swap, RollbackPending));
            }
            catch (Exception e) { rollbackError = e; }
            if (rollbackError != null)
            {
                cfg.Strategy = previousStrategy;
                cfg.SkipVersion = previousSkip;
                try
                {
                    if (serviceWasRunning) await SetServiceRunning(false);
                    await Stop(true);
                    RecoverInstallation(Paths.Zapret, Paths.Backup);
                    versionCache.Clear();
                    if (serviceWasRunning) await SetServiceRunning(true);
                    else if (wasRunning) await startBypass(cfg.Strategy);
                    cfg.Save();
                }
                catch (Exception recoveryError) { throw new AggregateException(rollbackError, recoveryError); }
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(rollbackError).Throw();
            }
            Directory.Move(swap, Paths.Backup);
            Log.Write("zapret откатан на версию " + old + " (автообновление пропустит " + current + ")");
        }
    }
}
