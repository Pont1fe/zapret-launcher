using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace ZapretLauncher
{
    public sealed class VpnMeasurement
    {
        public string Id { get; set; }
        public int? Delay { get; set; }
        public double? Mbps { get; set; }
    }

    public sealed class VpnMeasurementReport
    {
        public int Version { get; set; }
        public string CheckedUtc { get; set; }
        public List<VpnMeasurement> Results { get; set; }

        internal static VpnMeasurementReport Read(string path)
        {
            if (new FileInfo(path).Length > 1024 * 1024) throw new InvalidDataException();
            var report = new JavaScriptSerializer().Deserialize<VpnMeasurementReport>(File.ReadAllText(path));
            DateTimeOffset checkedAt;
            if (report == null || report.Version != 1 || report.Results == null ||
                !DateTimeOffset.TryParseExact(report.CheckedUtc, "o", CultureInfo.InvariantCulture, DateTimeStyles.None, out checkedAt) ||
                report.Results.Any(row => row == null || row.Id == null || row.Id.Length != 64 || row.Id.Any(c => !Uri.IsHexDigit(c)) ||
                    (row.Delay.HasValue && (row.Delay < Vpn.PingUdp || row.Delay > 60000)) ||
                    (row.Mbps.HasValue && (double.IsNaN(row.Mbps.Value) || double.IsInfinity(row.Mbps.Value) || row.Mbps < -1 || row.Mbps > 100000))))
                throw new InvalidDataException();
            return report;
        }
    }

    partial class Launcher
    {
        static readonly string VpnMeasurementPath = Path.Combine(Paths.Root, "vpn-measurements.json");
        bool vpnMeasurementsLoaded, vpnAnsweredOnly;
        readonly Dictionary<string, string> importedVpnDelays = new Dictionary<string, string>();

        void LoadVpnMeasurements()
        {
            if (vpnMeasurementsLoaded) return;
            vpnMeasurementsLoaded = true;
            if (!File.Exists(VpnMeasurementPath)) return;
            try { ApplyVpnMeasurements(VpnMeasurementReport.Read(VpnMeasurementPath), false); }
            catch { Log.Write("VPN: не удалось прочитать сохранённые замеры серверов"); }
        }

        void ImportVpnMeasurements()
        {
            if (vpnPinging || vpnSpeedTesting) return;
            var dialog = new OpenFileDialog { Filter = "JSON (*.json)|*.json", CheckFileExists = true };
            if (dialog.ShowDialog(window) != true) return;
            try
            {
                VpnMeasurementReport report = VpnMeasurementReport.Read(dialog.FileName);
                int matched = ApplyVpnMeasurements(report, true);
                if (matched == 0) Text("VpnCheckStatus").Text = T("Нет совпадений с серверами в лаунчере");
            }
            catch { Text("VpnCheckStatus").Text = T("Не удалось загрузить результаты проверки серверов"); }
            RefreshVpnUi();
        }

        int ApplyVpnMeasurements(VpnMeasurementReport report, bool import)
        {
            var rows = new Dictionary<string, VpnMeasurement>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in report.Results)
                if (row.Delay.HasValue) rows[row.Id] = row;
            var matches = cfg.VpnServers.Select(s => new { Server = s, Id = VpnAppProfile.ServerId(s.Link) })
                .Where(x => x.Id != null && rows.ContainsKey(x.Id)).ToList();
            if (matches.Count == 0) return 0;
            if (import) Util.WriteAtomicText(VpnMeasurementPath, new JavaScriptSerializer().Serialize(report));
            string importedVpnDate = DateTimeOffset.Parse(report.CheckedUtc, CultureInfo.InvariantCulture).ToLocalTime().ToString("g");
            foreach (var match in matches)
            {
                var row = rows[match.Id];
                vpnPing[match.Server.Link] = row.Delay.Value;
                vpnRetryLatency.Remove(match.Server.Link);
                importedVpnDelays[match.Server.Link] = importedVpnDate;
                speedChecked.Remove(match.Server.Link);
                if (row.Mbps.HasValue) vpnSpeed[match.Server.Link] = row.Mbps.Value;
                else vpnSpeed.Remove(match.Server.Link);
            }
            if (import)
            {
                vpnSource = matches.GroupBy(x => x.Server.SubscriptionId ?? "").OrderByDescending(g => g.Count()).First().Key;
                vpnTab = null;
                vpnFavoritesOnly = false;
                E<System.Windows.Controls.Primitives.ToggleButton>("VpnFavoritesOnly").IsChecked = false;
                vpnAnsweredOnly = matches.Any(x => rows[x.Id].Delay >= 0);
                E<System.Windows.Controls.Primitives.ToggleButton>("VpnAnsweredOnly").IsChecked = vpnAnsweredOnly;
            }
            Text("VpnCheckStatus").Text = T("Загружены замеры серверов") + ": " + matches.Count + " · " +
                importedVpnDate;
            return matches.Count;
        }
    }
}
