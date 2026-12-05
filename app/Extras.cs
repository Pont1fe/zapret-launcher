// Дополнительно к обходу: резервная копия настроек и защищённый DNS (DNS через HTTPS)
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace ZapretLauncher
{
    // Резервная копия: настройки лаунчера и пользовательские файлы zapret (списки доменов, Game Filter) в одном JSON-файле.
    // Автокопия лежит в %APPDATA%\ZapretLauncher — вне папки лаунчера, поэтому переживает удаление и переустановку
    static class SettingsBackup
    {
        public static readonly string AutoFile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ZapretLauncher", "backup.json");

        public static void Save(string path)
        {
            Dictionary<string, object> data = new Dictionary<string, object>();
            data["app"] = "ZapretLauncher";
            data["version"] = Consts.Version;
            data["created"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
            data["config"] = File.Exists(Paths.Config) ? File.ReadAllText(Paths.Config, Encoding.UTF8) : "";
            Dictionary<string, string> files = new Dictionary<string, string>();
            foreach (string f in Consts.UserFiles)
            {
                string full = Paths.InZapret(f);
                if (File.Exists(full)) files[f] = File.ReadAllText(full, Encoding.UTF8);
            }
            data["files"] = files;
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Serialize(data);
            Util.WritePrivateText(path, json);
        }

        // Тихая автокопия — не чаще раза в 10 минут
        static DateTime lastAuto = DateTime.MinValue;
        public static void Auto()
        {
            if ((DateTime.Now - lastAuto).TotalMinutes < 10 || !File.Exists(Paths.Config)) return;
            lastAuto = DateTime.Now;
            try
            {
                string directory = Path.GetDirectoryName(AutoFile);
                if (Directory.Exists(directory) && (File.GetAttributes(directory) & FileAttributes.ReparsePoint) == 0)
                    foreach (string file in Directory.EnumerateFiles(directory, "before-rollback-*.zlbackup"))
                        if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0 &&
                            InstallDirectorySecurity.OthersCanRead(File.GetAccessControl(file)))
                            Util.WritePrivateText(file, File.ReadAllText(file, Encoding.UTF8));
                Save(AutoFile);
            }
            catch (Exception e) { Log.Write("Резервная копия: " + e.Message); }
        }

        // Дата создания копии или null, если файл не похож на копию лаунчера
        public static string Describe(string path)
        {
            try
            {
                Dictionary<string, object> d = Read(path);
                return d == null ? null : (d.ContainsKey("created") ? d["created"] as string : "?");
            }
            catch { return null; }
        }

        static Dictionary<string, object> Read(string path)
        {
            if (!File.Exists(path)) return null;
            Dictionary<string, object> d = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(File.ReadAllText(path, Encoding.UTF8)) as Dictionary<string, object>;
            if (d == null || !"ZapretLauncher".Equals(d.ContainsKey("app") ? d["app"] : null) || !(d.ContainsKey("config") && d["config"] is string)) return null;
            return d;
        }

        // Восстанавливает настройки и файлы zapret; после этого лаунчер нужно перезапустить
        public static void Restore(string path)
        {
            Dictionary<string, object> d = Read(path);
            if (d == null) throw new Exception("Это не файл резервной копии Zapret Launcher");
            string config = (string)d["config"];
            if (config.Length > 0)
            {
                Config imported = new JavaScriptSerializer().Deserialize<Config>(config);
                if (imported == null || !Zapret.SafeStrategyName(imported.Strategy) ||
                    (imported.NetworkProfiles != null && imported.NetworkProfiles.Values.Any(p => p == null || !Zapret.SafeStrategyName(p.Strategy))) ||
                    (!string.IsNullOrEmpty(imported.LauncherRepo) && imported.LauncherRepo != Consts.LauncherRepo))
                    throw new Exception("Резервная копия содержит небезопасные настройки запуска");
            }
            Dictionary<string, object> files = d.ContainsKey("files") ? d["files"] as Dictionary<string, object> : null;
            var values = new Dictionary<string, string>();
            if (files != null)
                foreach (KeyValuePair<string, object> kv in files)
                {
                    // только известные файлы — никаких путей из самого файла копии
                    if (!Consts.UserFiles.Contains(kv.Key) || !(kv.Value is string)) continue;
                    values.Add(Paths.InZapret(kv.Key), (string)kv.Value);
                }
            var previous = values.Keys.ToDictionary(file => file, file => File.Exists(file) ? File.ReadAllBytes(file) : null);
            var applied = new List<string>();
            try
            {
                foreach (var entry in values)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(entry.Key));
                    Util.WriteAtomicText(entry.Key, entry.Value);
                    applied.Add(entry.Key);
                }
                if (config.Length > 0) Util.WritePrivateText(Paths.Config, config);
            }
            catch (Exception error)
            {
                var failures = new List<Exception>();
                foreach (string file in applied)
                    try
                    {
                        if (previous[file] == null) File.Delete(file);
                        else File.WriteAllBytes(file, previous[file]);
                    }
                    catch (Exception rollback) { failures.Add(rollback); }
                if (failures.Count == 0) throw;
                failures.Insert(0, error);
                throw new AggregateException("Не удалось полностью откатить восстановление настроек.", failures);
            }
            Log.Write("Настройки восстановлены из резервной копии от " + (d.ContainsKey("created") ? d["created"] : "?"));
        }
    }

    // Защищённый DNS: адреса публичного DNS на сетевых адаптерах + шифрование DNS через HTTPS (Windows 11).
    // Помогает, когда провайдер блокирует сайты подменой DNS-ответов
    static class SecureDns
    {
        public static void RunChecked(string arguments, Func<string, Tuple<int, string>> runner = null)
        {
            Tuple<int, string> result;
            if (runner != null) result = runner(arguments);
            else { string output; int code = Util.Run("netsh.exe", arguments, out output); result = Tuple.Create(code, output); }
            if (result.Item1 != 0) throw new IOException("DNS: netsh (" + result.Item1 + "): " + result.Item2);
        }
        public class Provider { public string Name, Template; public string[] V4, V6; }

        public static readonly Dictionary<string, Provider> Providers = new Dictionary<string, Provider>
        {
            { "cloudflare", new Provider { Name = "Cloudflare", Template = "https://cloudflare-dns.com/dns-query", V4 = new[] { "1.1.1.1", "1.0.0.1" }, V6 = new[] { "2606:4700:4700::1111", "2606:4700:4700::1001" } } },
            { "google", new Provider { Name = "Google", Template = "https://dns.google/dns-query", V4 = new[] { "8.8.8.8", "8.8.4.4" }, V6 = new[] { "2001:4860:4860::8888", "2001:4860:4860::8844" } } },
            { "quad9", new Provider { Name = "Quad9", Template = "https://dns.quad9.net/dns-query", V4 = new[] { "9.9.9.9", "149.112.112.112" }, V6 = new[] { "2620:fe::fe", "2620:fe::9" } } },
            { "adguard", new Provider { Name = "AdGuard", Template = "https://dns.adguard-dns.com/dns-query", V4 = new[] { "94.140.14.14", "94.140.15.15" }, V6 = new[] { "2a10:50c0::ad1:ff", "2a10:50c0::ad2:ff" } } },
        };

        // Шифрование DNS в Windows есть с Windows 11 (сборка 22000)
        public static bool EncryptionSupported { get { return Environment.OSVersion.Version.Build >= 22000; } }

        // Настоящие адаптеры с интернетом (не VPN и не виртуальные)
        static List<NetworkInterface> Adapters()
        {
            List<NetworkInterface> list = new List<NetworkInterface>();
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                int index;
                try { index = ni.GetIPProperties().GetIPv4Properties().Index; } catch { continue; }
                bool gateway = ni.GetIPProperties().GatewayAddresses.Any(g => !g.Address.Equals(IPAddress.Any) && !g.Address.Equals(IPAddress.IPv6Any));
                if (gateway && Conflicts.IsRealAdapter(ni, index)) list.Add(ni);
            }
            return list;
        }

        static string Q(string s) { return "\"" + s.Replace("\"", "") + "\""; }

        // DNS на адаптере прописан вручную (Pi-hole, рабочий или свой DNS). Выключение возвращает «автоматически» —
        // такой DNS потерялся бы, поэтому эти адаптеры не трогаем. Свой DNS лаунчер перед сменой провайдера сначала снимает
        static bool ManualDns(NetworkInterface ni)
        {
            foreach (string stack in new[] { "Tcpip", "Tcpip6" })
                using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + stack + @"\Parameters\Interfaces\" + ni.Id))
                    if (k != null && !string.IsNullOrWhiteSpace(k.GetValue("NameServer") as string)) return true;
            return false;
        }

        // Включает DNS выбранного провайдера; возвращает имена адаптеров, на которых он включён, в skipped — где DNS прописан вручную
        public static List<string> Enable(string key, List<string> skipped)
        {
            Provider p = Providers[key];
            if (EncryptionSupported)
                foreach (string ip in p.V4.Concat(p.V6))
                {
                    // запись о шифровании для сервера: Windows сама будет ходить к нему по HTTPS.
                    // udpfallback=yes — если HTTPS к серверу недоступен, DNS не пропадёт совсем
                    Util.Run("netsh.exe", "dns delete encryption server=" + ip);
                    RunChecked("dns add encryption server=" + ip + " dohtemplate=" + p.Template + " autoupgrade=yes udpfallback=yes");
                }
            List<string> names = new List<string>();
            try
            {
            foreach (NetworkInterface ni in Adapters())
            {
                if (ManualDns(ni)) { skipped.Add(ni.Name); continue; }
                string n = Q(ni.Name);
                names.Add(ni.Name);
                RunChecked("interface ipv4 set dnsservers name=" + n + " source=static address=" + p.V4[0] + " register=none validate=no");
                RunChecked("interface ipv4 add dnsservers name=" + n + " address=" + p.V4[1] + " index=2 validate=no");
                if (ni.Supports(NetworkInterfaceComponent.IPv6))
                {
                    RunChecked("interface ipv6 set dnsservers name=" + n + " source=static address=" + p.V6[0] + " register=none validate=no");
                    RunChecked("interface ipv6 add dnsservers name=" + n + " address=" + p.V6[1] + " index=2 validate=no");
                }
            }
            }
            catch (Exception change)
            {
                try { Disable(names); }
                catch (Exception restore)
                {
                    var error = new AggregateException(change, restore);
                    error.Data["DnsAdapters"] = names;
                    throw error;
                }
                throw;
            }
            Util.Run("ipconfig.exe", "/flushdns");
            return names;
        }

        // Возвращает автоматический DNS (от роутера или провайдера) на адаптерах, где его меняли
        public static void Disable(IEnumerable<string> adapters)
        {
            List<Exception> errors = new List<Exception>();
            foreach (string name in adapters)
            {
                try
                {
                    RunChecked("interface ipv4 set dnsservers name=" + Q(name) + " source=dhcp");
                    NetworkInterface ni = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n => n.Name == name);
                    if (ni != null && ni.Supports(NetworkInterfaceComponent.IPv6)) RunChecked("interface ipv6 set dnsservers name=" + Q(name) + " source=dhcp");
                }
                catch (Exception e) { errors.Add(e); }
            }
            Util.Run("ipconfig.exe", "/flushdns");
            if (errors.Count > 0) throw new AggregateException(errors);
        }

        // Работает ли DNS после переключения: имена известных сайтов должны находиться
        public static async Task<bool> Works()
        {
            foreach (string host in new[] { "ya.ru", "www.microsoft.com", "github.com" })
            {
                try
                {
                    Task<IPAddress[]> t = Dns.GetHostAddressesAsync(host);
                    if (await Task.WhenAny(t, Task.Delay(4000)) == t && !t.IsFaulted && t.Result.Length > 0) return true;
                }
                catch { }
            }
            return false;
        }
    }
}
