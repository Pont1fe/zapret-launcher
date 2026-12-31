// Мини-графики главной. Счётчики сети включают VPN, поэтому их нельзя складывать с данными ядра.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.NetworkInformation;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Shapes;

namespace ZapretLauncher
{
    partial class Launcher
    {
        readonly List<double> homeNetRates = new List<double>();
        readonly List<double> homeVpnRates = new List<double>();
        Dictionary<string, long[]> homeNetPrevious;
        long homeNetTick;
        bool homeNetReading;
        const double HomeTrafficMaxGap = 8;   // после сна или долгой паузы начинаем заново

        double HomeTrafficLoad
        {
            get
            {
                var rates = homeNetRates.Count > 0 ? homeNetRates : homeVpnRates;
                // Логарифмическая шкала для движения волн от простоя до 100 Мбит/с.
                return rates.Count == 0 ? 0 : Math.Min(1, Math.Log10(1 + rates[rates.Count - 1]) / 2);
            }
        }

        // Только локальная статистика Windows. Виртуальные адаптеры дублируют трафик физических.
        static Dictionary<string, long[]> ReadHomeNetwork()
        {
            var totals = new Dictionary<string, long[]>();
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                    nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                var properties = nic.GetIPProperties();
                int index;
                if (nic.Supports(NetworkInterfaceComponent.IPv4)) index = properties.GetIPv4Properties().Index;
                else if (nic.Supports(NetworkInterfaceComponent.IPv6)) index = properties.GetIPv6Properties().Index;
                else continue;
                if (!Conflicts.IsRealAdapter(nic, index)) continue;
                var stats = nic.GetIPStatistics();
                totals[nic.Id] = new[] { stats.BytesReceived, stats.BytesSent };
            }
            return totals;
        }

        // Сравниваем отдельно по каждому адаптеру. Новый интерфейс или сброс счётчика не создаёт пик.
        static double? HomeNetworkMbps(Dictionary<string, long[]> previous, Dictionary<string, long[]> current, double seconds)
        {
            if (previous == null || current == null || current.Count == 0 || current.Count != previous.Count ||
                seconds <= 0 || seconds > HomeTrafficMaxGap) return null;
            double bytes = 0;
            foreach (var adapter in current)
            {
                long[] before, after = adapter.Value;
                if (!previous.TryGetValue(adapter.Key, out before) || after[0] < before[0] || after[1] < before[1]) return null;
                bytes += (after[0] - before[0]) + (double)(after[1] - before[1]);
            }
            return bytes * 8 / seconds / 1e6;
        }

        // Общий таймер окна. Перечисление устройств и проверку типа адаптера выполняем вне потока WPF.
        async void UpdateHomeTraffic()
        {
            if (DemoMode || exiting || quitting) return;
            bool visible = HomeVisible;
            if (!visible || !vpnRunning || (DateTime.UtcNow - vpnTrafficAt).TotalSeconds > HomeTrafficMaxGap)
                RecordHomeRate("HomeVpn", homeVpnRates, null);
            if (!visible)
            {
                homeNetPrevious = null;
                homeNetTick = 0;
                RecordHomeRate("HomeNet", homeNetRates, null);
                return;
            }

            long previousTick = homeNetTick, start = Stopwatch.GetTimestamp();
            if (homeNetReading || (previousTick != 0 && start - previousTick < 1.8 * Stopwatch.Frequency)) return;
            homeNetTick = start;
            homeNetReading = true;
            Dictionary<string, long[]> current;
            try { current = await Task.Run(() => ReadHomeNetwork()); }
            catch { current = null; }  // во время чтения адаптер мог отключиться
            finally { homeNetReading = false; }
            if (exiting || quitting || !HomeVisible || homeNetTick != start)
            {
                homeNetPrevious = null;
                return;
            }
            homeNetTick = Stopwatch.GetTimestamp();
            double elapsed = (homeNetTick - previousTick) / (double)Stopwatch.Frequency;
            RecordHomeRate("HomeNet", homeNetRates, HomeNetworkMbps(homeNetPrevious, current, elapsed));
            homeNetPrevious = current;
        }

        void RecordHomeRate(string prefix, List<double> samples, double? mbps)
        {
            if (mbps.HasValue)
            {
                samples.Add(mbps.Value);
                if (samples.Count > 17) samples.RemoveAt(0);
            }
            else if (samples.Count == 0) return;
            else samples.Clear();
            RenderHomeTrace(prefix, samples);
        }

        void RenderHomeTrace(string prefix, List<double> samples)
        {
            Text(prefix + "Rate").Text = samples.Count == 0 ? "—" : Formats.Mbps(samples[samples.Count - 1]);
            Path trace = E<Path>(prefix + "Trace");
            if (samples.Count < 2) { trace.Data = null; return; }
            double peak = Math.Max(0.1, samples.Max());
            var line = new StreamGeometry();
            using (var context = line.Open())
            {
                for (int i = 0; i < samples.Count; i++)
                {
                    var point = new Point(2 + (trace.Width - 4) * i / (samples.Count - 1),
                        trace.Height - 3 - samples[i] / peak * (trace.Height - 6));
                    if (i == 0) context.BeginFigure(point, false, false);
                    else context.LineTo(point, true, false);
                }
            }
            line.Freeze();
            trace.Data = line;
        }
    }
}
