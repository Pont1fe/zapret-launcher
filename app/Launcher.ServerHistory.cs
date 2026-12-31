using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace ZapretLauncher
{
    // В историю попадают только собственные завершённые замеры, по одной записи на день и выход.
    internal sealed class ServerDay
    {
        public int Day { get; set; }
        public int Attempts { get; set; }
        public int Replies { get; set; }
        public long TotalMs { get; set; }
        public int Downloads { get; set; }
        public double TotalMbps { get; set; }

        internal static ServerDay Summary(IEnumerable<ServerDay> days, int first)
        {
            var result = new ServerDay();
            foreach (var day in days.Where(d => d.Day >= first))
            {
                result.Attempts += day.Attempts;
                result.Replies += day.Replies;
                result.TotalMs += day.TotalMs;
                result.Downloads += day.Downloads;
                result.TotalMbps += day.TotalMbps;
            }
            return result;
        }
    }

    internal sealed class ServerJournal
    {
        const int MaxBytes = 16 * 1024 * 1024;
        readonly string file;
        readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = MaxBytes };
        Dictionary<string, List<ServerDay>> entries;
        bool dirty;

        internal ServerJournal(string file) { this.file = file; }

        void Load()
        {
            if (entries != null) return;
            try
            {
                if (File.Exists(file) && new FileInfo(file).Length <= MaxBytes)
                    entries = json.Deserialize<Dictionary<string, List<ServerDay>>>(File.ReadAllText(file));
            }
            catch (Exception) { Log.Write("VPN: не удалось прочитать историю серверов"); }
            if (entries == null) entries = new Dictionary<string, List<ServerDay>>();
        }

        internal void Record(string id, int day, int delay, double speed)
        {
            bool downloaded = speed > 0 && !double.IsInfinity(speed);
            if (id == null || (delay < -1 && !downloaded)) return;
            Load();
            List<ServerDay> days;
            if (!entries.TryGetValue(id, out days) || days == null) entries[id] = days = new List<ServerDay>();
            var sample = days.FirstOrDefault(d => d != null && d.Day == day);
            if (sample == null) days.Add(sample = new ServerDay { Day = day });
            if (delay >= -1) sample.Attempts++;
            if (delay >= 0) { sample.Replies++; sample.TotalMs += delay; }
            if (downloaded) { sample.Downloads++; sample.TotalMbps += speed; }
            dirty = true;
        }

        internal void Save(int today, HashSet<string> current)
        {
            Load();
            foreach (var id in entries.Keys.ToList())
            {
                var days = entries[id];
                if (days != null && days.RemoveAll(d => d == null || d.Day < today - 29 || d.Day > today ||
                    d.Replies < 0 || d.Attempts < d.Replies || d.TotalMs < 0 || d.Downloads < 0 || d.TotalMbps < 0) > 0)
                    dirty = true;
                if (days == null || days.Count == 0 || id.Length != 64 || !id.All(Uri.IsHexDigit) ||
                    (current != null && !current.Contains(id)))
                {
                    entries.Remove(id);
                    dirty = true;
                }
            }
            if (!dirty) return;
            Util.WritePrivateText(file, json.Serialize(entries));
            dirty = false;
        }

        internal ServerDay[] Read(string id, int today)
        {
            Load();
            List<ServerDay> days;
            if (id == null || !entries.TryGetValue(id, out days) || days == null) return new ServerDay[0];
            // Снимок для окна не должен меняться во время следующего замера.
            return days.Where(d => d != null && d.Day >= today - 29 && d.Day <= today)
                .Select(d => new ServerDay { Day = d.Day, Attempts = d.Attempts, Replies = d.Replies,
                    TotalMs = d.TotalMs, Downloads = d.Downloads, TotalMbps = d.TotalMbps }).ToArray();
        }
    }

    partial class Launcher
    {
        readonly ServerJournal serverJournal = new ServerJournal(Path.Combine(Paths.Root, "vpn-history.json"));
        Task historyWork = Task.CompletedTask;

        // Все операции с журналом выполняются по очереди вне потока WPF.
        void QueueHistory(Action action)
        {
            historyWork = historyWork.ContinueWith(previous =>
            {
                try { action(); }
                catch (Exception) { Log.Write("VPN: не удалось обновить историю серверов"); }
            }, TaskScheduler.Default);
        }

        static int LocalDay(DateTime date) { return (int)(date.Date.Ticks / TimeSpan.TicksPerDay); }

        void PruneServerHistory()
        {
            if (DemoMode) return;
            var links = cfg.VpnServers.Select(s => s.Link).ToArray();
            int today = LocalDay(DateTime.Today);
            QueueHistory(() => serverJournal.Save(today, new HashSet<string>(links.Select(VpnAppProfile.ServerId))));
        }

        void SaveMeasurements(Dictionary<string, int> delays, Dictionary<string, double> downloads)
        {
            if (DemoMode || exiting) return;
            int today = LocalDay(DateTime.Today);
            var live = new HashSet<string>(cfg.VpnServers.Select(s => s.Link));
            QueueHistory(() =>
            {
                if (delays != null)
                    foreach (var p in delays.Where(p => live.Contains(p.Key) && p.Value >= -1))
                        serverJournal.Record(VpnAppProfile.ServerId(p.Key), today, p.Value, 0);
                if (downloads != null)
                    foreach (var p in downloads.Where(p => live.Contains(p.Key) && p.Value > 0))
                        serverJournal.Record(VpnAppProfile.ServerId(p.Key), today, -2, p.Value);
                serverJournal.Save(today, null);
            });
        }

        static string HistorySummary(ServerDay day)
        {
            string replies = day.Attempts == 0 ? "—" : day.Replies + "/" + day.Attempts;
            string delay = day.Replies == 0 ? "—" : Math.Round((double)day.TotalMs / day.Replies) + " " + T("мс");
            string speed = day.Downloads == 0 ? "—" : Formats.Mbps(day.TotalMbps / day.Downloads);
            return T("Ответы") + " " + replies + "   ·   " + delay + "   ·   " + speed;
        }

        async void ShowServerHistory(VpnServer server, Window owner)
        {
            var date = DateTime.Today;
            int today = LocalDay(date);
            string id = VpnAppProfile.ServerId(server.Link);
            ServerDay[] days = null;
            QueueHistory(() => days = serverJournal.Read(id, today));
            await historyWork;
            if (quitting || exiting || !owner.IsVisible || !cfg.VpnServers.Contains(server)) return;
            var panel = new StackPanel { Width = 456 };
            var dialog = Dialog.Host(owner, T("История за 30 дней"), panel);
            panel.Children.Add(AppProfileText(ServerTitle(server), true));
            if (days == null || days.Length == 0)
                panel.Children.Add(AppProfileText(T(days == null ? "Не удалось открыть историю." :
                    "История появится после проверки отклика или скорости этого сервера.")));
            else
            {
                panel.Children.Add(AppProfileText(T("Средний отклик и скорость по успешным замерам во всех сетях.")));
                panel.Children.Add(AppProfileText(T("7 дней") + "     " + HistorySummary(ServerDay.Summary(days, today - 6))));
                panel.Children.Add(AppProfileText(T("30 дней") + "   " + HistorySummary(ServerDay.Summary(days, today - 29))));
                var chart = new UniformGrid { Rows = 1, Columns = 30, Height = 62, Margin = new Thickness(0, 8, 0, 4) };
                for (int i = 29; i >= 0; i--)
                {
                    var day = days.FirstOrDefault(d => d.Day == today - i);
                    bool measured = day != null && day.Attempts > 0;
                    double ratio = measured ? (double)day.Replies / day.Attempts : 0;
                    var bar = new Border { CornerRadius = new CornerRadius(3), VerticalAlignment = VerticalAlignment.Bottom,
                        Height = measured ? 6 + 56 * ratio : 3 };
                    bar.SetResourceReference(Border.BackgroundProperty, !measured ? "Muted" : ratio == 1 ? "Ok" : ratio == 0 ? "Fail" : "Wait");
                    string tip = date.AddDays(-i).ToString("d") + "   " + (day == null ? T("Нет замеров") : HistorySummary(day));
                    var cell = new Border { Child = bar, Padding = new Thickness(1, 0, 1, 0), ToolTip = tip,
                        Background = System.Windows.Media.Brushes.Transparent };
                    System.Windows.Automation.AutomationProperties.SetName(cell, tip);
                    chart.Children.Add(cell);
                }
                panel.Children.Add(chart);
                panel.Children.Add(AppProfileText(date.AddDays(-29).ToString("dd.MM") + "   ·   " +
                    T("Доля ответов по дням") + "   ·   " + date.ToString("dd.MM")));
            }
            var close = AppProfileButton("Закрыть");
            close.HorizontalAlignment = HorizontalAlignment.Right;
            close.Click += delegate { dialog.Close(); };
            panel.Children.Add(close);
            dialog.ShowDialog();
        }
    }
}
