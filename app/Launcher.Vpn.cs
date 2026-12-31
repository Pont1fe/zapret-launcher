// Встроенный VPN: подключение, серверы, пинг, трафик, подписки, ключи из буфера обмена и QR-кода
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace ZapretLauncher
{
    partial class Launcher
    {
        // ---------- Встроенный VPN ----------
        bool vpnRunning;                 // обновляется в тике: опрос процессов ядра недешёвый
        int vpnFails;
        DateTime vpnLastStart = DateTime.MinValue;

        VpnServer CurrentServer { get { return cfg.VpnServers.Count == 0 ? null : cfg.VpnServers[Math.Min(cfg.VpnSelected, cfg.VpnServers.Count - 1)]; } }

        // Сервер AmneziaWG в режиме «Весь трафик» работает без sing-box: журнала соединений нет, sing-box ему не нужен
        bool AwgDirect { get { return CurrentServer != null && Awg.IsAwg(CurrentServer.Link) && cfg.VpnMode == "all" && ActiveAppProfiles().Length == 0; } }

        // С каким сервером и в каком режиме VPN подключён на самом деле. Выбранный в списке сервер может отличаться
        // (выбрали, пока VPN переподключался) — тогда сторож VPN переподключает, а карточка пишет «переподключается»
        string vpnActive;
        int vpnRouteRevision;
        int vpnAppliedRevision;
        string VpnKey() { return CurrentServer == null ? null : VpnAppProfile.ServerId(CurrentServer.Link) + "|" + cfg.VpnMode; }
        bool VpnSwitching { get { return vpnRunning && (vpnAppliedRevision != vpnRouteRevision || vpnActive != VpnKey()); } }

        // ---------- Пинг, автовыбор сервера, трафик ----------
        readonly Dictionary<string, int> vpnPing = new Dictionary<string, int>();   // ссылка → мс (-1 нет ответа, -2 UDP)
        readonly Dictionary<string, int> vpnRetryLatency = new Dictionary<string, int>();
        readonly Dictionary<string, double> vpnSpeed = new Dictionary<string, double>();   // ссылка → Мбит/с по последнему замеру (-1 не скачалось)
        bool vpnPinging, vpnSpeedTesting;

        // Скорость: выбранный сервер и до четырёх других из открытой подписки. Качаем через тестовое ядро —
        // работающий VPN не переподключается. AmneziaWG так не проверить (как и пингом)
        async Task SpeedTestServers()
        {
            if (vpnSpeedTesting || vpnPinging || cfg.VpnServers.Count == 0) return;
            List<VpnServer> servers = SpeedScope();
            TextBlock status = Text("VpnCheckStatus");
            if (servers.Count == 0) { status.Text = T("Скорость проверить не на чем: серверы не отвечают (AmneziaWG так не проверить)"); return; }
            previewPaused = false;
            measurementCancel = new System.Threading.CancellationTokenSource();
            var token = measurementCancel.Token;
            vpnSpeedTesting = true;
            RefreshVpnUi();
            int done = 0;
            status.Text = T("Замеряю скорость") + ": 0 / " + servers.Count + "…";
            try
            {
                double[] speeds = await Vpn.MeasureSpeed(servers, 5, (i, mbps) =>
                {
                    if (token.IsCancellationRequested) return;
                    vpnSpeed[servers[i].Link] = mbps;
                    speedChecked[servers[i].Link] = DateTime.Now;
                    status.Text = T("Замеряю скорость") + ": " + (++done) + " / " + servers.Count + "…";
                    UpdateServerValues();
                }, 1, token);
                token.ThrowIfCancellationRequested();
                for (int i = 0; i < servers.Count; i++) vpnSpeed[servers[i].Link] = speeds[i];
                SaveMeasurements(null, servers.Select(s => s.Link).Distinct().ToDictionary(link => link, link => vpnSpeed[link]));
                VpnServer best = servers.Where(s => vpnSpeed.ContainsKey(s.Link) && vpnSpeed[s.Link] > 0).OrderByDescending(s => vpnSpeed[s.Link]).FirstOrDefault();
                status.Text = best == null ? T("Ни через один сервер не скачался тестовый файл")
                                                    : T("Быстрее всех") + ": " + ServerTitle(best) + " — " + Formats.Mbps(vpnSpeed[best.Link]);
                Log.Write("VPN: скорость — " + string.Join(", ", servers.Select(s => Vpn.DisplayName(s.Name) + " " + (vpnSpeed.ContainsKey(s.Link) && vpnSpeed[s.Link] > 0 ? Formats.Mbps(vpnSpeed[s.Link]) : "—"))));
            }
            catch (OperationCanceledException) { status.Text = T("Проверка остановлена"); }
            catch (Exception e) { status.Text = T("Не удалось замерить скорость: ") + Report.SanitizeVpn(e.Message, cfg); }
            finally { measurementCancel.Dispose(); measurementCancel = null; vpnSpeedTesting = false; PruneServerMeasurements(); RefreshVpnUi(); }
        }
        int vpnDeadChecks;
        DateTime vpnHealthDue = DateTime.MinValue;
        long[] vpnTrafficLast;
        DateTime vpnTrafficAt;
        string vpnSpeedText = "";


        List<VpnServer> vpnPreviewCandidates;
        bool vpnPreviewPending;

        void QueueVpnPreview(IEnumerable<VpnServer> shown)
        {
            if (quitting || exiting || vpnPane != "Servers" ||
                E<FrameworkElement>("PageVpn").Visibility != Visibility.Visible) return;
            vpnPreviewCandidates = shown.Where(s => !s.MissingFromSubscription && !vpnPing.ContainsKey(s.Link))
                .GroupBy(s => s.Link).Select(g => g.First()).Take(40).ToList();
            if (!previewPaused && !DemoMode && !vpnPreviewPending && !vpnPinging && !vpnSpeedTesting && vpnPreviewCandidates.Count > 0)
            {
                Task preview = CheckVpnPreview();
            }
        }

        async Task CheckVpnPreview()
        {
            vpnPreviewPending = true;
            bool viewChanged = false;
            try
            {
                await Task.Delay(250);
                if (quitting || exiting || vpnPinging || vpnSpeedTesting || previewPaused || vpnPane != "Servers" ||
                    E<FrameworkElement>("PageVpn").Visibility != Visibility.Visible) return;
                var view = VpnPreviewView();
                var batch = vpnPreviewCandidates;
                await CheckVpnServers(batch, true);
                viewChanged = !view.Equals(VpnPreviewView()) || (vpnAnsweredOnly && batch.Any(s => vpnPing.ContainsKey(s.Link)) && vpnPreviewCandidates.Count > 0);
            }
            catch (Exception e) { Text("VpnCheckStatus").Text = Report.SanitizeVpn(e.Message, cfg); }
            finally { vpnPreviewPending = false; }
            if (viewChanged) RefreshVpnUi();
        }

        Tuple<string, string, string, bool> VpnPreviewView()
        {
            return Tuple.Create(vpnSource, vpnTab, E<TextBox>("VpnSearch").Text, vpnFavoritesOnly);
        }

        List<VpnServer> VpnSourceCandidates()
        {
            return visibleScope.ToList();
        }

        async Task PingVpnSource(bool all)
        {
            if (vpnPinging || vpnSpeedTesting) return;
            previewPaused = false;
            try { await CheckVpnServers(all ? cfg.VpnServers.Where(MatchesVpnSource).Where(s => !s.MissingFromSubscription).ToList() : VpnSourceCandidates(), true); }
            catch (Exception e) { Text("VpnCheckStatus").Text = Report.SanitizeVpn(e.Message, cfg); }
        }

        async Task CheckVpnServers(List<VpnServer> list, bool showProgress)
        {
            if (vpnPinging || list.Count == 0) return;
            vpnPinging = true;
            if (showProgress) measurementCancel = new System.Threading.CancellationTokenSource();
            var token = showProgress ? measurementCancel.Token : System.Threading.CancellationToken.None;
            int ok = 0;
            string checking = T("Проверяю серверы: открываю сайт через каждый…");
            TextBlock status = Text("VpnCheckStatus");
            status.Text = showProgress ? checking + " 0 / " + list.Count : checking;
            try
            {
                RefreshVpnUi();
                int batchSize = showProgress ? 40 : Math.Min(40, list.Count);
                var measured = new Dictionary<string, int>();
                for (int start = 0; start < list.Count; start += batchSize)
                {
                    if (showProgress && (quitting || exiting)) return;
                    var batch = list.GetRange(start, Math.Min(batchSize, list.Count - start));
                    token.ThrowIfCancellationRequested();
                    int[] ms = await Vpn.ProbeDelays(batch, false, token);
                    token.ThrowIfCancellationRequested();
                    for (int i = 0; i < batch.Count; i++)
                    {
                        string link = batch[i].Link;
                        measured[link] = ms[i];
                        importedVpnDelays.Remove(link);
                        vpnRetryLatency.Remove(link);
                        vpnPing[link] = ms[i] == -1 ? ServerList.Unconfirmed : ms[i];
                    }
                    ok += ms.Count(m => m >= 0);
                    if (showProgress && start + batch.Count < list.Count)
                    {
                        status.Text = checking + " " + (start + batch.Count) + " / " + list.Count;
                        UpdateServerValues();
                    }
                }
                var failed = ServerList.FailedCountries(cfg.VpnServers, measured).ToList();
                foreach (var group in failed)
                {
                    token.ThrowIfCancellationRequested();
                    if (quitting || exiting) return;
                    string country = Vpn.CountryCode(group[0].Name);
                    status.Text = T("Перепроверяю страну") + " · " + T(Vpn.CountryName(country) ?? country);
                    UpdateServerValues();
                    var samples = group.GroupBy(s => VpnAppProfile.ServerId(s.Link)).Select(g => g.First())
                        .OrderByDescending(s => Vpn.AlternateXray(s.Link)).Take(3).ToList();
                    try
                    {
                        int[] retry = await Vpn.ProbeDelays(samples, true, token);
                        token.ThrowIfCancellationRequested();
                        for (int j = 0; j < samples.Count; j++)
                        {
                            if (retry[j] < 0) continue;
                            if (Vpn.AlternateXray(samples[j].Link)) vpnRetryLatency[samples[j].Link] = retry[j];
                            else
                            {
                                measured[samples[j].Link] = retry[j];
                            }
                        }
                        if (retry.All(ms => ms == -1))
                        {
                            foreach (var untested in group.Except(samples)) measured[untested.Link] = ServerList.Unconfirmed;
                            continue;
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception e)
                    {
                        Log.Write("VPN: повторная проверка — " + Report.SanitizeVpn(e.Message, cfg));
                    }
                    foreach (var item in group) if (measured[item.Link] == -1) measured[item.Link] = ServerList.Unconfirmed;
                }
                foreach (var result in measured)
                {
                    vpnPing[result.Key] = result.Value;
                    UpdateHistory(result.Key, result.Value);
                }
                SaveMeasurements(measured, null);

                int uncertain = list.Count(s => PingOf(s) == ServerList.Unconfirmed);
                ok = list.Count(s => PingOf(s) >= 0);
                status.Text = T("Работают серверов") + ": " + ok + " " + T("из") + " " + list.Count + ". " +
                    (uncertain > 0 ? T("Нужна проверка") + ": " + uncertain + ". " : "") + T("Время — сколько открывается сайт через сервер");
            }
            catch (OperationCanceledException) { status.Text = T("Проверка остановлена"); }
            finally
            {
                if (showProgress) { measurementCancel.Dispose(); measurementCancel = null; }
                vpnPinging = false;
                PruneServerMeasurements();
                RefreshVpnUi();
            }
        }

        void UpdateHistory(string link, int ms)
        {
            if (ms < -1) return;
            ServerHistory history;
            if (!vpnHistory.TryGetValue(link, out history)) vpnHistory[link] = history = new ServerHistory();
            history.Record(ms);
        }

        int BestServer(int exclude = -1) { return ServerList.Best(cfg.VpnServers, vpnPing, exclude); }

        // Только замеры загрузки на этом ПК. Скорость из имени или импортированного отчёта не участвует.
        bool HasLocalSpeed(VpnServer server)
        {
            double speed = SpeedOf(server);
            int? ping = PingOf(server);
            return !server.MissingFromSubscription && speedChecked.ContainsKey(server.Link) &&
                speed > 0 && !double.IsInfinity(speed) && ping >= 0;
        }

        VpnServer lastPicked;
        string pickMessage;

        async Task SelectBestServer(bool selectedSource = false, bool bySpeed = false)
        {
            if (vpnPinging || vpnSpeedTesting || busy) return;
            TextBlock status = Text("VpnCheckStatus");
            try
            {
                var candidates = selectedSource ? VpnSourceCandidates() : cfg.VpnServers.ToList();
                int best;
                if (bySpeed)
                {
                    var winner = candidates.Where(HasLocalSpeed).OrderByDescending(SpeedOf)
                        .ThenBy(s => ServerList.Rank(PingOf(s))).FirstOrDefault();
                    if (winner == null) { status.Text = T("Сначала измерьте скорость в этом списке."); return; }
                    best = candidates.IndexOf(winner);
                }
                else
                {
                    best = ServerList.Best(candidates, vpnPing);
                    if (!selectedSource || best < 0 || importedVpnDelays.ContainsKey(candidates[best].Link))
                    {
                        var view = VpnPreviewView();
                        previewPaused = false;
                        await CheckVpnServers(candidates, selectedSource);
                        if (previewPaused || busy || (selectedSource && !view.Equals(VpnPreviewView()))) return;
                        if (selectedSource) candidates = VpnSourceCandidates();
                        best = ServerList.Best(candidates, vpnPing);
                    }
                }
                if (quitting || exiting) return;
                int index = best < 0 ? -1 : cfg.VpnServers.IndexOf(candidates[best]);
                if (index < 0) { status.Text = T("Ни один сервер не ответил — проверьте интернет или подписку"); return; }

                VpnServer server = cfg.VpnServers[index];
                int? latency = PingOf(server);
                string metric = (bySpeed ? " · " + Formats.Mbps(SpeedOf(server)) : "") +
                    (latency >= 0 ? " · " + latency + " " + T("мс") : "");
                string reason = T(bySpeed ? "Выбор по скорости" : "Выбор по отклику");
                lastPicked = server;
                status.Text = pickMessage = reason + " · " + ServerTitle(server) + metric;
                if (selectedSource && E<TextBox>("VpnSearch").Text.Trim().Length == 0) vpnTab = Vpn.CountryCode(server.Name) ?? "";
                if (index != cfg.VpnSelected)
                {
                    cfg.VpnSelected = index;
                    Log.Write(reason + " · " + Vpn.DisplayName(server.Name) + metric);
                    await ApplyVpnChanges();
                }
                else RefreshVpnUi();
            }
            catch (Exception e) { status.Text = Report.SanitizeVpn(e.Message, cfg); }
        }

        // Автовыбор: текущий сервер дважды подряд не ответил — переходим на самый быстрый из отвечающих
        async Task VpnHealth()
        {
            if (!cfg.VpnAutoBest || !vpnRunning || busy || vpnPinging || vpnSpeedTesting || vpnHealthChecking || CurrentServer == null || DateTime.Now < vpnHealthDue) return;
            vpnHealthDue = DateTime.Now.AddMinutes(1);
            int generation = vpnHealthGeneration;
            int ms = await Vpn.VerifyTraffic();   // проверочный запрос идёт через VPN
            if (generation != vpnHealthGeneration || !vpnRunning || VpnSwitching || quitting || exiting || busy || !cfg.VpnAutoBest) return;
            if (CurrentServer != null && ms >= -1)
            {
                RecordVpnProbe(ms);
                UpdateHistory(CurrentServer.Link, ms);
                SaveMeasurements(new Dictionary<string, int> { { CurrentServer.Link, ms } }, null);
            }
            if (ms != -1) { vpnDeadChecks = 0; vpnAutoWaiting = false; return; }
            if (++vpnDeadChecks < 2 || cfg.VpnServers.Count < 2) return;
            vpnDeadChecks = 0;
            var previous = CurrentServer;
            int best = await PickAutoServer(cfg.VpnSelected);
            if (best < 0 || generation != vpnHealthGeneration || !cfg.VpnOn || !vpnRunning || busy ||
                quitting || exiting || previous != CurrentServer || VpnSwitching || !cfg.VpnAutoBest) return;
            string from = CurrentServer.Name;
            cfg.VpnSelected = best;
            Notify("VPN: сервер «" + from + "» не отвечает — переключаюсь на «" + CurrentServer.Name + "»");
            await ApplyVpnChanges();
        }

        // Скорость и объём трафика через VPN — раз в пару секунд, пока это видно
        async Task UpdateVpnTraffic()
        {
            if (DemoMode) return;
            DateTime? session = vpnConnectedAt;
            long[] t = vpnRunning ? await Vpn.Traffic() : null;
            if (session != vpnConnectedAt || exiting || quitting) return;
            double? homeRate = null;
            if (t == null) { vpnTrafficLast = null; vpnSpeedText = ""; }
            else
            {
                DateTime now = DateTime.UtcNow;
                if (vpnTrafficLast != null)
                {
                    double sec = Math.Max(0.5, (now - vpnTrafficAt).TotalSeconds);
                    double down = Math.Max(0, t[0] - vpnTrafficLast[0]) * 8 / sec / 1e6, up = Math.Max(0, t[1] - vpnTrafficLast[1]) * 8 / sec / 1e6;
                    if (sec <= HomeTrafficMaxGap && now > vpnTrafficAt && t[0] >= vpnTrafficLast[0] && t[1] >= vpnTrafficLast[1])
                        homeRate = down + up;
                    vpnSpeedText = "↓ " + Formats.Mbps(down) + "  ↑ " + Formats.Mbps(up) + "  ·  " + T("за сессию") + " " + Formats.Bytes(t[0] + t[1]);
                    vpnSpeeds.Add(down);
                    if (vpnSpeeds.Count > 60) vpnSpeeds.RemoveAt(0);
                }
                vpnTrafficLast = t;
                vpnTrafficAt = now;
            }
            if (HomeVisible) RecordHomeRate("HomeVpn", homeVpnRates, vpnRunning ? homeRate : null);
            TextBlock traffic = Text("VpnTraffic");
            traffic.Text = vpnSpeedText;
            traffic.Visibility = vpnSpeedText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            UpdateVpnTimer();
            DrawVpnGraph();

        }

        // Время подключения: «Подключено 1:23:45»
        DateTime? vpnConnectedAt;
        readonly List<double> vpnSpeeds = new List<double>();   // скорость загрузки за последние ~2 минуты, Мбит/с

        void UpdateVpnTimer()
        {
            TextBlock timer = Text("VpnTimer");
            if (!vpnRunning || !vpnConnectedAt.HasValue) { timer.Visibility = Visibility.Collapsed; return; }
            TimeSpan d = DateTime.Now - vpnConnectedAt.Value;
            timer.Text = T("Подключено") + " " + (int)d.TotalHours + ":" + d.ToString(@"mm\:ss");
            timer.Visibility = Visibility.Visible;
        }

        // График скорости загрузки через VPN: линия с заливкой под ней
        void DrawVpnGraph()
        {
            Canvas c = E<Canvas>("VpnGraph");
            c.Visibility = vpnRunning && vpnSpeeds.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            c.Children.Clear();
            double w = c.ActualWidth, h = c.Height;
            if (c.Visibility != Visibility.Visible || w <= 0) return;
            double max = Math.Max(1, vpnSpeeds.Max());
            PointCollection pts = new PointCollection();
            for (int i = 0; i < vpnSpeeds.Count; i++)
                pts.Add(new Point(w * i / Math.Max(1, vpnSpeeds.Count - 1), h - 2 - vpnSpeeds[i] / max * (h - 16)));   // сверху место под подпись пика
            PointCollection area = new PointCollection(pts) { new Point(w, h), new Point(0, h) };
            Polygon fill = new Polygon { Points = area, Opacity = 0.18 };
            fill.SetResourceReference(Shape.FillProperty, "Accent");
            Polyline line = new Polyline { Points = pts, StrokeThickness = 1.6, StrokeLineJoin = PenLineJoin.Round };
            line.SetResourceReference(Shape.StrokeProperty, "Accent");
            c.Children.Add(fill);
            c.Children.Add(line);
            TextBlock peak = new TextBlock { Text = Formats.Mbps(max), FontSize = 10 };
            peak.SetResourceReference(TextBlock.ForegroundProperty, "Faint");
            Canvas.SetRight(peak, 0);
            Canvas.SetTop(peak, -1);
            c.Children.Add(peak);
        }

        // ---------- Ключ из буфера обмена ----------
        string clipLink;

        void CheckClipboard()
        {
            string link = null;
            try
            {
                if (Clipboard.ContainsText())
                {
                    string text = Clipboard.GetText().Trim();
                    string first = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
                    if (Vpn.IsLink(first) && !cfg.VpnServers.Any(s => s.Link == first)) link = text;
                    else if (Awg.LooksLikeConf(text))   // скопировали содержимое файла AmneziaWG — если таких настроек ещё нет
                    {
                        string key = WireGuard.Import(text, null).Link.Split('#')[0];
                        if (!cfg.VpnServers.Any(s => s.Link.Split('#')[0] == key)) link = text;
                    }
                }
            }
            catch { }   // буфер обмена занят другой программой
            clipLink = link;
            E<FrameworkElement>("VpnClipBar").Visibility = link != null ? Visibility.Visible : Visibility.Collapsed;
            if (link != null && Awg.LooksLikeConf(link)) Text("VpnClipText").Text = T("В буфере обмена файл настроек VPN. Добавить?");
            else if (link != null)
            {
                string first = link.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)[0];
                int count = link.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Count(l => Vpn.IsLink(l.Trim()));
                Text("VpnClipText").Text = T("В буфере обмена") + " " + (count > 1 ? count + " " + T("ключа VPN") : T("ключ VPN") + " «" + first.Substring(0, first.IndexOf("://")) + "»") + ". " + T("Добавить?");
            }
        }

        // ---------- Ключ по QR-коду ----------
        async Task AddFromQr(List<string> texts)
        {
            List<string> keys = texts.Where(t => Vpn.IsLink(t.Trim()) || t.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || t.StartsWith("https://", StringComparison.OrdinalIgnoreCase)).ToList();
            if (keys.Count == 0)
            {
                Text("VpnInfo").Text = T(texts.Count == 0 ? "QR-код не найден. Сделайте его крупнее на экране или откройте картинку получше" : "В QR-коде нет ключа VPN");
                return;
            }
            E<TextBox>("VpnInput").Text = string.Join("\n", keys);
            await AddVpnServers();
        }

        async Task QrFromFile()
        {
            Microsoft.Win32.OpenFileDialog dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = T("Картинка с QR-кодом ключа"), Filter = T("Картинки") + " (*.png;*.jpg;*.jpeg;*.bmp;*.gif)|*.png;*.jpg;*.jpeg;*.bmp;*.gif",
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)
            };
            if (dlg.ShowDialog(window) != true) return;
            List<string> texts;
            try { texts = await Task.Run(() => Qr.FromFile(dlg.FileName)); }
            catch (Exception e) { Text("VpnInfo").Text = T("Не удалось открыть картинку: ") + e.Message; return; }
            await AddFromQr(texts);
        }

        // Окно лаунчера на мгновение прячется, чтобы не закрывать QR-код в другом окне
        async Task QrFromScreen()
        {
            window.Hide();
            List<string> texts;
            try
            {
                await Task.Delay(400);
                texts = await Task.Run(() => Qr.FromScreen());
            }
            finally { ShowWindow(); }
            await AddFromQr(texts);
        }

        async Task AddFromClipboard()
        {
            if (clipLink == null) return;
            string text = clipLink;
            clipLink = null;
            E<FrameworkElement>("VpnClipBar").Visibility = Visibility.Collapsed;
            if (Awg.LooksLikeConf(text)) { await AddAwgConf(text, null); return; }   // многострочный текст в однострочное поле не поместится
            E<TextBox>("VpnInput").Text = text;
            await AddVpnServers();
        }

        // ---------- Файл настроек AmneziaWG (в приложении Amnezia: подписка → «Файлы конфигурации») ----------
        async Task AwgFromFile()
        {
            Microsoft.Win32.OpenFileDialog dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = T("Импортировать WireGuard или AmneziaWG"), Filter = T("Файлы настроек") + " (*.conf)|*.conf|" + T("Все файлы") + " (*.*)|*.*",
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
            };
            if (dlg.ShowDialog(window) != true) return;
            string text;
            try { text = System.IO.File.ReadAllText(dlg.FileName); }
            catch (Exception e) { Text("VpnInfo").Text = T("Не удалось открыть файл: ") + e.Message; return; }
            await AddAwgConf(text, dlg.FileName);
        }

        async Task AddAwgConf(string conf, string fileName)
        {
            TextBlock info = Text("VpnInfo");
            VpnServer server;
            try { server = WireGuard.Import(conf, fileName); }
            catch (Exception e) { info.Text = T(e.Message); return; }
            // тот же файл скачали заново (старый Amnezia отключает) — заменяем, а не добавляем второй
            int same = cfg.VpnServers.FindIndex(s => string.IsNullOrEmpty(s.SubscriptionId)
                && (Awg.IsAwg(s.Link) || WireGuard.IsLink(s.Link)) && s.Name == server.Name);
            if (same >= 0)
            {
                var previous = cfg.VpnServers[same];
                if (VpnAppProfile.ServerId(previous.Link) == VpnAppProfile.ServerId(server.Link))
                {
                    server.Alias = previous.Alias;
                    server.Favorite = previous.Favorite;
                }
                cfg.VpnServers[same] = server;
                PruneServerMeasurements();
                PruneServerHistory();
            }
            else if (!cfg.VpnServers.Any(s => s.Link == server.Link)) cfg.VpnServers.Add(server);
            info.Text = T(same >= 0 ? "Сервер обновлён" : "Сервер добавлен") + ": " + Vpn.DisplayName(server.Name) + ". " +
                        T("Ключи хранятся только на этом компьютере, в настройках лаунчера");
            Log.Write("VPN: " + (same >= 0 ? "обновлён" : "добавлен") + " сервер из файла");
            await ApplyVpnChanges();
        }

        async Task StartVpn(bool quiet)
        {
            profileIpChecks = new ProfileIpChecks();
            ResetVpnHealth();
            int attempt = autoPolicyRevision;
            try { await StartVpnCore(quiet); }
            catch (Exception e)
            {
                if (attempt == autoPolicyRevision && cfg.VpnAutoBest && vpnAutoRetryAt.HasValue && !quitting && !exiting)
                    RetryAutoSelection(false);
                vpnRunning = Vpn.Running;
                vpnHealthIssue = ZapretLauncher.VpnHealth.Advice(e.ToString(), true);
                Log.Write("VPN: " + Report.SanitizeVpn(e.Message, cfg));
                RefreshVpnHealthUi();
                throw new Exception(T(vpnHealthIssue), e);
            }
        }

        async Task StartVpnCore(bool quiet)
        {
            bool reconnecting = cfg.VpnOn && vpnConnectedAt.HasValue;
            // автовыбор: перед подключением — самый быстрый сервер
            if (applyingPreset && CurrentServer != null && (CurrentServer.MissingFromSubscription ||
                (cfg.VpnAutoBest && !cfg.VpnAutoFallback && !ServerList.Allowed(cfg, CurrentServer))))
                throw new InvalidOperationException(T("Проверьте сервер и настройки профиля."));
            if (ServerList.RequiresSelection(cfg, CurrentServer, !quiet || (cfg.VpnOn && !vpnConnectedAt.HasValue) || vpnAutoRetryAt.HasValue) && !applyingPreset)
            {
                int policy = autoPolicyRevision;
                if (vpnPinging || vpnSpeedTesting) { RetryAutoSelection(true); return; }
                vpnAutoRetryAt = DateTime.UtcNow;
                int best = await PickAutoServer();
                if (quitting || exiting || !cfg.VpnAutoBest || policy != autoPolicyRevision) return;
                if (best < 0)
                {
                    RetryAutoSelection(false);
                    if (cfg.VpnOn) throw new InvalidOperationException(T("Нет доступных серверов для автовыбора. Проверьте подписку и страны."));
                    return;
                }
                cfg.VpnSelected = best;
            }
            VpnServer server = CurrentServer;
            if (server == null) throw new Exception("Сначала добавьте сервер: вставьте ключ или адрес подписки на странице VPN");
            string other = Conflicts.ActiveVpn();
            if (other != null) throw new Exception(T("Сейчас включён другой VPN") + " (" + other + "). " + T("Выключите его — два VPN одновременно мешают друг другу."));
            vpnLastStart = DateTime.Now;
            string key = VpnKey();
            int revision = vpnRouteRevision;
            string mode = cfg.VpnMode;
            string[] domains = cfg.VpnDomains.ToArray();
            string[] apps = EffectiveVpnApps(cfg.VpnApps, vpnTrialPath, vpnTrialUntil, DateTime.UtcNow, mode);
            var profiles = ActiveAppProfiles();
            string[] scope = ProtectedVpnPaths(cfg.VpnKillSwitch, profiles);
            bool protect = scope.Length > 0;
            apps = apps.Union(scope, StringComparer.OrdinalIgnoreCase).ToArray();
            if (!protect && (VpnFirewall.Enabled || vpnFirewallStartupFailed)) VpnFirewall.Clear();
            if (protect)
            {
                VpnFirewall.ApplyScoped(true, 0, scope);
                cfg.VpnOn = true;
                cfg.Save();
                if (!(mode == "all" && Awg.IsAwg(server.Link) && profiles.Length == 0)) await Vpn.EnsureInstalled();
                if (Awg.IsAwg(server.Link) && Awg.Version == null) await Awg.Install(await Awg.Latest());
                if (Vpn.NeedsXray(server.Link) && Vpn.XrayVersion == null) await Vpn.InstallXray(await Vpn.XrayLatest());
            }
            if (revision != vpnRouteRevision) { vpnRestartPending = true; return; }
            if (protect) VpnFirewall.ApplyScoped(true, 0, scope);
            vpnFirewallStartupFailed = false;
            await Vpn.Start(server, mode, domains, apps, profiles, cfg.VpnServers.ToArray());
            if (revision != vpnRouteRevision)
            {
                cfg.VpnOn = true;
                cfg.Save();
                vpnRestartPending = true;
                vpnRunning = false;
                await Vpn.Stop();
                return;
            }
            // Сведения о выходе относятся к запущенному туннелю, в том числе для профилей без блокировки.
            profileIpChecks = new ProfileIpChecks();
            observedProfileIps.Clear();
            if (protect)
            {
                Exception failure = null;
                try
                {
                    ulong tunnel = VpnFirewall.TunnelLuid();
                    if (tunnel == 0) throw new InvalidOperationException("Адаптер VPN не появился — подключение отменено");
                    VpnFirewall.ApplyWithHolds(true, tunnel, scope, HeldPaths(profiles));
                }
                catch (Exception e) { failure = e; }
                if (failure != null)
                {
                    try { await Vpn.Stop(); }
                    catch (Exception e) { Log.Write("VPN: " + e.Message); }
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
                }
            }
            vpnActive = key;
            vpnAppliedRevision = revision;
            appliedProfileServers = ProfileServerFingerprint();
            vpnRunning = true;
            vpnLocked = false;
            vpnLockShown = false;
            vpnFails = 0;
            vpnAutoRetryAt = null;
            vpnAutoWaiting = false;
            vpnConnectedAt = DateTime.Now;
            BeginVpnSession();
            vpnSpeeds.Clear();
            cfg.VpnHelpDone = true;   // подключились — подсказка «Как начать» больше не нужна
            cfg.VpnOn = true;
            cfg.Save();
            SetConnectionEvent(reconnecting ? "VPN переподключился" : "VPN подключён", Vpn.DisplayName(server.Name) + " · " + T(VpnInfo.ModeName(cfg.VpnMode)));
            Task check = CheckVpnTraffic();
            if (profiles.Any(p => p.RequireExpectedIp)) StartProfileIpCheck();
        }

        int vpnHealthGeneration;
        bool vpnHealthChecking;
        int vpnVerifiedMs = -1;
        string vpnHealthIssue;

        void BeginVpnSession()
        {
            vpnDeadChecks = 0;
            vpnHealthDue = DateTime.Now.AddMinutes(1);
            vpnTrafficLast = null;
            vpnSpeedText = "";
            RecordHomeRate("HomeVpn", homeVpnRates, null);
        }

        void ResetVpnHealth()
        {
            vpnHealthGeneration++;
            if (qualityRun != null) qualityRun.Cancel();
            vpnHealthChecking = false;
            vpnVerifiedMs = -1;
            vpnHealthIssue = null;
            RefreshVpnHealthUi();
        }

        async Task CheckVpnTraffic()
        {
            if (!vpnRunning || vpnHealthChecking || quitting) return;
            ResetVpnHealth();
            int generation = vpnHealthGeneration;
            vpnHealthChecking = true;
            RefreshVpnHealthUi();
            // Сравниваем записи до и после проверки: старая ошибка могла относиться к другому запросу.
            string before = await Task.Run(() => Vpn.LastLogLine());
            int ms = -1;
            try { ms = await Vpn.VerifyTraffic(); }
            catch (Exception) { }
            string after = ms < 0 ? await Task.Run(() => Vpn.LastLogLine()) : null;
            if (generation != vpnHealthGeneration) return;
            vpnHealthChecking = false;
            if (quitting) return;
            vpnVerifiedMs = Vpn.Running ? ms : -1;
            if (vpnVerifiedMs >= 0 && !VpnSwitching && cfg.VpnOn && !applyingPreset && cfg.TrialBackup == null && vpnTrialPath == null) RememberGoodVpn();
            vpnHealthIssue = vpnVerifiedMs < 0 ? ZapretLauncher.VpnHealth.Advice(before == after || AwgDirect ? null : after, false) : null;
            Log.Write(vpnHealthIssue ?? ("Проверочный запрос прошёл через VPN: " + vpnVerifiedMs + " " + T("мс")));
            RefreshVpnHealthUi();
        }

        void RecordVpnProbe(int ms)
        {
            vpnVerifiedMs = ms;
            vpnHealthIssue = ms < 0 ? ZapretLauncher.VpnHealth.Advice(null, false) : null;
            RefreshVpnHealthUi();
        }

        async Task RetryVpnHealth()
        {
            if (busy || quitting) return;
            if (vpnRunning && !VpnSwitching) await CheckVpnTraffic();
            else
            {
                await RunBusy(StartVpnOrLock, "VPN…");
                RefreshVpnUi();
            }
        }

        // Переключатель показывает запрос пользователя, зелёный статус — результат проверки.
        sealed class VpnView
        {
            public bool On, Ready, Verified, Cancel, Blocking;
            public string Title, Action, Color;
        }

        VpnView VpnState()
        {
            bool blocked = VpnProtectionBlocking;
            bool ready = vpnRunning && !VpnSwitching && !blocked;
            bool cancel = vpnAutoRetryAt.HasValue && !cfg.VpnOn && !vpnRunning && !vpnLocked && !blocked;
            bool on = vpnRunning || cfg.VpnOn || vpnLocked || blocked || cancel;
            bool verified = ready && vpnVerifiedMs >= 0;
            return new VpnView {
                On = on, Ready = ready, Verified = verified, Cancel = cancel, Blocking = blocked,
                Title = T(blocked ? "Трафик приостановлен" : verified ? "Подключён" :
                    ready && vpnHealthChecking ? "Проверяю подключение…" :
                    ready && vpnHealthIssue != null ? "Нет ответа через VPN" : ready ? "Туннель запущен" :
                    cancel ? "Ожидаю восстановления" : on ? "VPN переподключается…" : "VPN выключен"),
                Action = T(cancel ? "Отменить ожидание" : on ? "Отключить" : "Подключить"),
                Color = blocked ? "Fail" : verified ? "Ok" : vpnHealthIssue != null ? "Fail" : on ? "Wait" : "Idle"
            };
        }

        VpnView PaintVpnState()
        {
            var state = VpnState();
            Text("HomeVpnName").Text = Text("VpnStatus").Text = state.Title;
            Text("HomeVpnLatency").Text = state.Verified ? vpnVerifiedMs + " " + T("мс") : "";
            E<Ellipse>("HomeVpnDot").SetResourceReference(Shape.FillProperty, state.Color);
            E<Ellipse>("VpnDot").SetResourceReference(Shape.FillProperty, state.Color);
            var chip = E<ToggleButton>("ChipVpn");
            var button = E<Button>("BtnVpnToggle");
            chip.IsChecked = state.On;
            chip.IsEnabled = !busy && !vpnConfirming;
            button.Content = state.Action;
            button.IsEnabled = chip.IsEnabled && (state.On || CurrentServer != null);
            chip.ToolTip = button.IsEnabled || state.On ? state.Action : T("Открыть VPN");
            if (miVpn != null)
            {
                miVpn.Text = state.Cancel ? state.Action : T(state.On ? "Выключить VPN" : "Включить VPN");
                miVpn.Enabled = button.IsEnabled;
            }
            return state;
        }

        void RefreshVpnHealthUi()
        {
            var state = PaintVpnState();
            bool ready = state.Ready;
            Fade(E<UIElement>("VpnCardOn"), state.Verified ? 1 : 0, TimeSpan.FromMilliseconds(180));
            bool issue = vpnHealthIssue != null;
            Text("VpnHealthText").Text = ready && vpnHealthChecking ? T("Проверяю трафик через VPN…")
                : ready && vpnVerifiedMs >= 0 ? T("Проверочный запрос прошёл через VPN") + " · " + vpnVerifiedMs + " " + T("мс")
                : issue ? T(vpnHealthIssue) : T("Трафик через VPN ещё не проверен");
            E<FrameworkElement>("VpnHealthPanel").Visibility = ready || issue ? Visibility.Visible : Visibility.Collapsed;
            Button retry = E<Button>("BtnVpnHealth");
            retry.Content = T(ready ? "Повторить проверку" : "Повторить подключение");
            retry.IsEnabled = !vpnHealthChecking && !busy;
            E<Button>("BtnVpnHealthServers").Visibility = issue && cfg.VpnServers.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        }

        Task StopVpn()
        {
            return StopVpnSafely(Vpn.Stop, () => Task.Run(() => VpnFirewall.Clear()));
        }

        async Task StopVpnSafely(Func<Task> stop, Func<Task> clearProtection)
        {
            ResetVpnHealth();
            CancelAutoWait();
            await stop();
            await clearProtection();
            vpnTrialPath = null;

            cfg.VpnOn = false;
            cfg.Save();
            vpnFirewallStartupFailed = false;
            vpnRunning = false;
            vpnActive = null;
            vpnConnectedAt = null;

            vpnLocked = false;   // выключили сами — блокировка тоже снимается
            vpnLockShown = false;
            SetConnectionEvent("VPN отключён");
            CommitRouteDraft();
        }

        bool vpnConfirming;

        async Task ToggleVpn()
        {
            var state = PaintVpnState();
            if (busy || vpnConfirming || quitting || exiting) return;
            if (state.Cancel && !Vpn.Running)
            {
                CancelAutoWait();
                RefreshVpnUi();
                return;
            }
            bool wasOn = state.On || Vpn.Running;
            if (!wasOn && CurrentServer == null) { E<RadioButton>("NavVpn").IsChecked = true; return; }
            if (wasOn && VpnFirewall.Enabled)
            {
                vpnConfirming = true;
                try
                {
                    if (Ask(T("Отключить VPN и снять защиту? Выбранные приложения смогут выйти в интернет напрямую."),
                        MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
                }
                finally { vpnConfirming = false; PaintVpnState(); }
                if (busy || quitting || exiting) return;
            }
            VpnBusy(true);
            try
            {
                if (wasOn) await RunBusy(StopVpn, "VPN…");
                else await RunBusy(() => StartVpnOrLock(false), "VPN…");
            }
            finally { VpnBusy(false); }
            if (!wasOn && vpnRunning) VpnFlash();
            RefreshVpnUi();
        }

        // Пока VPN подключается — по краю карточки бежит полоска
        bool vpnBusyShown;
        void VpnBusy(bool on)
        {
            vpnBusyShown = on;
            Shape line = E<Shape>("VpnBusyLine");
            if (!MotionEnabled || !WindowActive || pageIndex != 2)
            {
                line.BeginAnimation(Shape.StrokeDashOffsetProperty, null);
                line.BeginAnimation(UIElement.OpacityProperty, null);
                line.Opacity = 0;
                return;
            }
            if (on) line.BeginAnimation(Shape.StrokeDashOffsetProperty, new DoubleAnimation(0, -120, new Duration(TimeSpan.FromSeconds(1.2))) { RepeatBehavior = RepeatBehavior.Forever });
            DoubleAnimation fade = new DoubleAnimation(on ? 1 : 0, new Duration(TimeSpan.FromMilliseconds(200)));
            if (!on) fade.Completed += delegate { if (!vpnBusyShown) line.BeginAnimation(Shape.StrokeDashOffsetProperty, null); };
            line.BeginAnimation(UIElement.OpacityProperty, fade);
        }

        // Подключился — карточка (уже цвета акцента) коротко вспыхивает белым
        void VpnFlash()
        {
            if (!MotionEnabled || !WindowActive || pageIndex != 2) return;
            E<UIElement>("VpnFlash").BeginAnimation(UIElement.OpacityProperty,
                new DoubleAnimation(0.35, 0, new Duration(TimeSpan.FromMilliseconds(700))) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        }

        // Изменились серверы, режим или списки — работающий VPN перезапускаем с новыми настройками
        async Task ApplyVpnChanges(bool persist = true)
        {
            if (!cfg.VpnOn || cfg.VpnMode != "split") vpnTrialPath = null;
            vpnRouteRevision++;
            if (persist) cfg.Save();
            RefreshVpnUi();
            // по cfg.VpnOn, а не vpnRunning: пока VPN переподключается, vpnRunning на мгновение false — и смена сервера терялась
            if (!cfg.VpnOn) return;
            if (busy) vpnRestartPending = true;
            else { await RunBusy(StartVpnOrLock, "VPN…"); RefreshVpnUi(); }
        }

        // Ядро VPN упало, а VPN должен работать — перезапускаем (не чаще раза в 30 секунд, после двух неудач — сдаёмся)
        async Task VpnGuard()
        {
            if (busy || quitting || vpnConfirming || vpnFirewallStartupFailed) return;
            if (cfg.TrialBackup != null && !vpnRunning) return;
            vpnRunning = Vpn.Running;
            RefreshProtectedAppStatuses();
            if (vpnAutoRetryAt.HasValue && cfg.VpnAutoBest && !exiting && !vpnRunning)
            {
                if (cfg.VpnServers.Count == 0) { CancelAutoWait(); RefreshVpnUi(); return; }
                if (DateTime.UtcNow < vpnAutoRetryAt.Value || vpnPinging || vpnSpeedTesting) return;
                await RunBusy(() => StartVpnOrLock(false), "VPN…");
                RefreshVpnUi();
                return;
            }
            vpnLocked = !vpnRunning && (Vpn.Locked || (cfg.VpnOn && VpnFirewall.Enabled));
            if (cfg.VpnOn && VpnSwitching && !busy && !vpnRestartPending)
            {
                // подключён не тот сервер или режим, что выбран (смену не успели применить) — переподключаемся
                await RunBusy(StartVpnOrLock, "VPN…");
                RefreshVpnUi();
                return;
            }
            // При блокировке переподключаемся реже. Политика Windows остаётся включённой.
            if (!cfg.VpnOn || CurrentServer == null) { vpnCheckAfterResume = false; return; }
            if (vpnCheckAfterResume && vpnRunning)
            {
                vpnCheckAfterResume = false;
                int revision = vpnRouteRevision;
                int generation = vpnHealthGeneration;
                int result = await Vpn.VerifyTraffic();
                if (quitting || busy || !cfg.VpnOn || revision != vpnRouteRevision || generation != vpnHealthGeneration || result >= 0) return;
                await RunBusy(StartVpnOrLock, "VPN…");
                return;
            }
            if (vpnRunning || (!vpnCheckAfterResume && (DateTime.Now - vpnLastStart).TotalSeconds < (vpnLocked ? 120 : 30))) return;
            vpnCheckAfterResume = false;
            bool wasLocked = vpnLocked;
            await RunBusy(async () =>
            {
                if (!wasLocked) Log.Write("VPN: ядро не работает — перезапускаю (" + Vpn.LastLogLine() + ")");
                Exception error = null;
                try { await StartVpn(true); }
                catch (Exception e) { error = e; }
                if (error == null) { if (wasLocked && vpnRunning) Notify("VPN снова работает — блокировка снята"); }
                else if (VpnFirewall.Enabled) LockVpn(error.Message);
                else if (++vpnFails >= 2)
                {
                    cfg.VpnOn = false;
                    cfg.Save();
                    Notify("VPN не удалось перезапустить: " + error.Message);
                }
                RefreshVpnUi();
            }, "VPN…");
        }

        // Переподключение после смены сервера, режима или списков: не вышло, а включено «не пускать мимо VPN» — блокировка
        Task StartVpnOrLock() { return StartVpnOrLock(true); }

        async Task StartVpnOrLock(bool quiet)
        {
            Exception error = null;
            try { await StartVpn(quiet); }
            catch (Exception e) { error = e; }
            if (error == null) return;
            if (!VpnFirewall.Enabled) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
            LockVpn(error.Message);
        }

        // ---------- «Не пускать мимо VPN» ----------
        bool vpnLocked;      // Windows продолжает блокировать прямые подключения
        bool vpnLockShown;   // о блокировке уже сообщили — при каждой новой попытке подключиться не повторяем
        bool vpnCheckAfterResume;

        void ApplyVpnFirewall(bool enabled, bool allNetworks = false)
        {
            IEnumerable<VpnAppProfile> profiles = cfg.VpnOn
                ? (allNetworks ? (IEnumerable<VpnAppProfile>)cfg.VpnAppProfiles : ActiveAppProfiles()) : new VpnAppProfile[0];
            string[] scope = ProtectedVpnPaths(enabled, profiles);
            VpnFirewall.ApplyScoped(scope.Length > 0, 0, scope);
            vpnFirewallStartupFailed = false;
        }

        void LockVpn(string reason)
        {
            try
            {
                ApplyVpnFirewall(cfg.VpnKillSwitch);
            }
            catch (Exception e)
            {
                // WFP остаётся включённым даже при отказе запасного ядра блокировки.
                Log.Write("VPN: не удалось включить блокировку — " + e.Message);
                cfg.VpnOn = VpnFirewall.Enabled;
                cfg.Save();
                vpnRunning = false;
                vpnLocked = VpnFirewall.Enabled;
                Notify("VPN не удалось перезапустить: " + reason);
                return;
            }
            vpnRunning = false;
            vpnLocked = VpnFirewall.Enabled;
            if (!vpnLocked || vpnLockShown) return;
            vpnLockShown = true;
            Log.Write("VPN не работает (" + reason + ") — " + LockText());
            SetConnectionEvent(LockText());
            Notify(T("VPN не работает") + " — " + T(LockText()));
        }

        bool vpnFirewallStartupFailed;
        string appliedProfileServers;
        bool VpnProtectionBlocking { get { return VpnFirewall.Enabled && (!vpnRunning || !VpnFirewall.AllowsTunnel); } }

        string VpnProtectionStatus()
        {
            if (vpnFirewallStartupFailed && cfg.VpnKillSwitch) return T("Не удалось восстановить защиту VPN. Повторите подключение вручную.");
            if (VpnProtectionBlocking) return T(LockText());
            if (VpnFirewall.IpHoldCount > 0)
                return T("До подтверждения IP приостановлено программ") + ": " + VpnFirewall.IpHoldCount;
            if (cfg.VpnKillSwitch && cfg.VpnProtectedApps.Count > 0 && VpnFirewall.AppScope(cfg.VpnProtectedApps).Length == 0)
                return T("Файлы защищённых программ не найдены. Укажите актуальные пути к .exe.");
            if (VpnFirewall.Enabled)
                return T("Защита активна для выбранных программ");
            return T(!cfg.VpnKillSwitch ? "Защита выключена" : cfg.VpnProtectedApps.Count == 0 ? "Выберите программы для защиты." : cfg.VpnOn ? "Защита ещё не активна" : "Защита включится при запуске VPN");
        }

        string LockText()
        {
            return "Интернет для выбранных программ на паузе, пока VPN не заработает";
        }

        async Task AddVpnServers()
        {
            string text = E<TextBox>("VpnInput").Text.Trim();
            if (text.Length == 0) return;
            TextBlock info = Text("VpnInfo");
            bool subscription = text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || text.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
            info.Text = T(subscription ? "Загружаю подписку…" : "Проверяю ключ…");
            if (subscription)
            {
                var feed = cfg.VpnSubscriptions.FirstOrDefault(item => item.Url == text)
                    ?? new VpnSubscription { Id = Guid.NewGuid().ToString("N"), Url = text };
                if (!await RefreshSubscription(feed, true)) return;
            }
            else
            {
                List<VpnServer> found;
                try { found = await Vpn.Parse(text); }
                catch (Exception e) { info.Text = T(e.Message); return; }
                VpnServer selected = CurrentServer;
                foreach (VpnServer server in found)
                    if (!cfg.VpnServers.Any(s => s.Link == server.Link && string.IsNullOrEmpty(s.SubscriptionId))) cfg.VpnServers.Add(server);
                info.Text = T("Добавлено серверов") + ": " + found.Count;
                await SaveSubscriptionChanges(selected);
            }
            if (E<TextBox>("VpnInput").Text.Trim() == text) E<TextBox>("VpnInput").Text = "";
        }

        readonly HashSet<string> subscriptionDownloads = new HashSet<string>(StringComparer.Ordinal);
        bool maintainingSubscriptions;

        async Task RunSubscriptionMaintenance(bool refresh)
        {
            if (maintainingSubscriptions || quitting || exiting) return;
            maintainingSubscriptions = true;
            try
            {
                if (refresh) await RefreshSubscriptions();
                else await CheckSubscription();
            }
            catch (Exception e) { Log.Write("VPN: " + Report.SanitizeVpn(e.Message, cfg)); }
            finally { maintainingSubscriptions = false; }
        }

        async Task<bool> RefreshSubscription(VpnSubscription feed, bool add = false, bool manual = false)
        {
            if (applyingPreset || !subscriptionDownloads.Add(feed.Url)) return false;
            try
            {
                string info = null;
                List<VpnServer> found = await Vpn.Parse(feed.Url, value => info = value);
                if (quitting || exiting || applyingPreset) return false;
                if (found.Count == 0) { Text("VpnInfo").Text = T("Список пуст. Сохранены прежние серверы."); return false; }
                if (!cfg.VpnSubscriptions.Contains(feed))
                {
                    if (!add) return false;
                    cfg.VpnSubscriptions.Add(feed);
                }
                VpnServer selected = CurrentServer;
                if (!ReviewFeed(feed, found, manual) || exiting || quitting || applyingPreset || !cfg.VpnSubscriptions.Contains(feed)) return false;
                pendingFeedReviews.Remove(feed.Id);
                feed.ReplaceServers(cfg, found);
                feed.Info = info;
                feed.Updated = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
                Text("VpnInfo").Text = feed.Host + " · " + T("Подписка обновлена, серверов") + ": " + found.Count;
                if (CurrentServer != null && CurrentServer.MissingFromSubscription && CurrentServer.SubscriptionId == feed.Id)
                    Text("VpnInfo").Text += " · " + T("Сервер исчез из подписки") + ". " + T("Выберите замену.");
                await SaveSubscriptionChanges(selected);
                if (cfg.VpnSubscriptions.Contains(feed)) WarnSubscription(feed);
                return true;
            }
            catch (Exception e)
            {
                Text("VpnInfo").Text = feed.Host + " · " + Report.Sanitize(e.Message, feed.Url, Report.ServerHosts(cfg));
                return false;
            }
            finally { subscriptionDownloads.Remove(feed.Url); }
        }

        string ProfileServerFingerprint()
        {
            var used = new HashSet<string>(ActiveAppProfiles().Select(profile => profile.Server));
            return string.Join("|", ProfileServers().Select(server => VpnAppProfile.ServerId(server.Link)).Where(used.Contains).OrderBy(id => id));
        }

        async Task SaveSubscriptionChanges(VpnServer previous)
        {
            PruneServerMeasurements();
            PruneServerHistory();
            VpnServer selected = CurrentServer;
            bool profileServersChanged = cfg.VpnOn && (appliedProfileServers ?? "") != ProfileServerFingerprint();
            if ((previous == null ? null : VpnAppProfile.ServerId(previous.Link)) == (selected == null ? null : VpnAppProfile.ServerId(selected.Link)) && !profileServersChanged)
            {
                cfg.Save();
                RefreshVpnUi();
            }
            else await ApplyVpnChanges();
        }

        async Task RefreshSubscriptions()
        {
            foreach (VpnSubscription feed in cfg.VpnSubscriptions.ToList())
                if (!quitting && !exiting && cfg.VpnSubscriptions.Contains(feed) && feed.IsStale(DateTime.Now, 24))
                    await RefreshSubscription(feed);
        }


        // Флаг страны картинкой; если страну не понять — значок глобуса
        static FrameworkElement FlagElement(string code, double w, double h)
        {
            ImageSource img = Vpn.Flag(code);
            if (img == null)
            {
                TextBlock globe = new TextBlock { Text = "", FontSize = h - 1, Width = w, TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                globe.SetResourceReference(TextBlock.FontFamilyProperty, "Icons");
                globe.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
                return globe;
            }
            Border b = new Border { Width = w, Height = h, CornerRadius = new CornerRadius(3), VerticalAlignment = VerticalAlignment.Center, ClipToBounds = true,
                                    Background = new ImageBrush(img) { Stretch = Stretch.UniformToFill }, BorderThickness = new Thickness(0.5) };
            b.SetResourceReference(Border.BorderBrushProperty, "Line");
            b.ToolTip = T(Vpn.CountryName(code) ?? code);
            return b;
        }

        string vpnSource;
        bool MatchesVpnSource(VpnServer server) { return vpnSource == null || (server.SubscriptionId ?? "") == vpnSource; }
        bool vpnFavoritesOnly;
        string vpnTab;   // открытая вкладка страны в списке серверов ("" — серверы без страны)

        // Вкладка страны: флаг, название, число серверов; открытая подсвечена, у страны текущего сервера — точка
        Border CountryTab(string code, int count, bool open, bool hasCurrent)
        {
            StackPanel content = new StackPanel { Orientation = Orientation.Horizontal };
            FrameworkElement flag = FlagElement(code == "" ? null : code, 20, 14);
            flag.Margin = new Thickness(0, 0, 7, 0);
            content.Children.Add(flag);
            TextBlock name = new TextBlock { Text = T(Vpn.CountryName(code == "" ? null : code) ?? "Другие"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            if (open) name.FontWeight = FontWeights.SemiBold;
            content.Children.Add(name);
            TextBlock n = new TextBlock { Text = " " + count, FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(3, 0, 0, 0) };
            n.SetResourceReference(TextBlock.ForegroundProperty, "Faint");
            content.Children.Add(n);
            if (hasCurrent)
            {
                Ellipse dot = new Ellipse { Width = 6, Height = 6, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0), ToolTip = T("Здесь выбранный сервер") };
                dot.SetResourceReference(Shape.FillProperty, "Accent");
                content.Children.Add(dot);
            }
            Border tab = new Border { Child = content, CornerRadius = new CornerRadius(9), Padding = new Thickness(9, 5, 10, 5), Margin = new Thickness(0, 0, 6, 6), Cursor = Cursors.Hand, BorderThickness = new Thickness(1) };
            tab.SetResourceReference(Border.BackgroundProperty, open ? "AccentSoft" : "Card");
            tab.SetResourceReference(Border.BorderBrushProperty, open ? "Accent" : "Line");
            tab.MouseLeftButtonUp += delegate { if (vpnTab == code) return; vpnTab = code; previewPaused = false; RefreshVpnUi(); };
            return tab;
        }

        async Task RemoveVpnServers(VpnServer server, VpnSubscription feed)
        {
            VpnServer selected = CurrentServer;
            if (cfg.VpnOn && !cfg.VpnServers.Any(item => feed == null ? item != server : item.SubscriptionId != feed.Id) &&
                ProtectedVpnPaths(cfg.VpnKillSwitch, ActiveAppProfiles()).Length > 0)
            {
                Ask("Перед удалением последнего сервера отключите VPN или снимите защиту приложений.");
                return;
            }
            if (feed == null) cfg.VpnServers.Remove(server);
            else
            {
                cfg.VpnSubscriptions.Remove(feed);
                cfg.VpnServers.RemoveAll(s => s.SubscriptionId == feed.Id);
            }
            cfg.VpnSelected = VpnSubscription.Selection(cfg.VpnServers, selected);
            if (cfg.VpnServers.Count == 0) CancelAutoWait();
            if (cfg.VpnServers.Count == 0 && cfg.VpnOn) await RunBusy(StopVpn, "VPN…");
            await SaveSubscriptionChanges(selected);
        }

        Button VpnSourceButton(string name, bool selected, Action choose)
        {
            var button = new Button { Content = new TextBlock { Text = name, TextWrapping = TextWrapping.Wrap },
                HorizontalContentAlignment = HorizontalAlignment.Left, MinHeight = 32, Margin = new Thickness(0, 0, 0, 4) };
            button.SetResourceReference(FrameworkElement.StyleProperty, selected ? "AccentButton" : "GhostButton");
            System.Windows.Automation.AutomationProperties.SetName(button, name);
            button.Click += delegate { choose(); RefreshVpnUi(); };
            return button;
        }

        void RenderSubscription()
        {
            var list = E<StackPanel>("VpnSubscriptionList");
            list.Children.Clear();
            bool manual = cfg.VpnServers.Any(s => string.IsNullOrEmpty(s.SubscriptionId));
            if (vpnSource == "" ? !manual : vpnSource != null && !cfg.VpnSubscriptions.Any(s => s.Id == vpnSource))
                vpnSource = null;
            list.Children.Add(VpnSourceButton(T("Все серверы"), vpnSource == null, () => { vpnSource = null; vpnTab = null; }));
            if (manual && cfg.VpnSubscriptions.Count > 0)
                list.Children.Add(VpnSourceButton(T("Ручные ключи"), vpnSource == "", () => { vpnSource = ""; vpnTab = null; }));
            foreach (VpnSubscription feed in cfg.VpnSubscriptions)
            {
                string title = (cfg.VpnSubscriptions.Count(f => f.Host == feed.Host) > 1 ? SubscriptionTitle(feed) : feed.Host)
                    + " · " + cfg.VpnServers.Count(s => s.SubscriptionId == feed.Id);
                list.Children.Add(VpnSourceButton(title, vpnSource == feed.Id, () => { vpnSource = feed.Id; vpnTab = null; }));
                if (vpnSource != feed.Id) continue;
                var panel = new StackPanel();
                Vpn.SubscriptionInfo info = Vpn.ParseUserInfo(feed.Info);
                if (info != null)
                {
                    string traffic = T("Использовано") + " " + Formats.Bytes(info.Used) + (info.Total > 0
                        ? " " + T("из") + " " + Formats.Bytes(info.Total) : " · " + T("без лимита"));
                    string expires = info.Expire.HasValue ? T("до") + " " + info.Expire.Value.ToString("dd.MM.yyyy") : T("бессрочно");
                    var details = new TextBlock { Text = traffic + " · " + expires, Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap };
                    details.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
                    panel.Children.Add(details);
                    if (info.Total > 0)
                    {
                        double ratio = Math.Max(0, Math.Min(1, (double)info.Used / info.Total));
                        var bar = new Border { CornerRadius = new CornerRadius(3), HorizontalAlignment = HorizontalAlignment.Left };
                        bar.SetResourceReference(Border.BackgroundProperty, ratio > 0.9 ? "Fail" : ratio > 0.75 ? "Wait" : "Accent");
                        var track = new Border { Child = bar, Height = 6, CornerRadius = new CornerRadius(3), Margin = new Thickness(0, 6, 0, 0) };
                        track.SetResourceReference(Border.BackgroundProperty, "IconBg");
                        track.SizeChanged += (sender, e) => bar.Width = e.NewSize.Width * ratio;
                        panel.Children.Add(track);
                    }
                }

                var buttons = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
                var refresh = new Button { Content = T("Обновить"), Margin = new Thickness(0, 0, 4, 0) };
                refresh.SetResourceReference(FrameworkElement.StyleProperty, "GhostButton");
                refresh.Click += async delegate { if (cfg.VpnSubscriptions.Contains(feed)) await RefreshSubscription(feed, false, true); };
                var delete = new Button { Content = T("Удалить") };
                delete.SetResourceReference(FrameworkElement.StyleProperty, "GhostButton");
                delete.Click += async delegate
                {
                    if (subscriptionDownloads.Contains(feed.Url)) return;
                    if (MessageBox.Show(T("Удалить подписку и её серверы?") + "\n" + SubscriptionTitle(feed),
                        "VPN", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes && !subscriptionDownloads.Contains(feed.Url))
                        await RemoveVpnServers(null, feed);
                };
                buttons.Children.Add(refresh);
                buttons.Children.Add(delete);
                panel.Children.Add(buttons);
                var card = new Border { Child = panel, CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 9, 12, 9), Margin = new Thickness(0, 0, 0, 8) };
                card.SetResourceReference(Border.BackgroundProperty, "Card");
                list.Children.Add(card);
            }
        }

        string SubscriptionTitle(VpnSubscription feed)
        {
            return T("Подписка") + " " + (cfg.VpnSubscriptions.IndexOf(feed) + 1) + " · " + feed.Host;
        }

        void WarnSubscription(VpnSubscription feed)
        {
            var warnings = VpnInfo.SubscriptionWarnings(Vpn.ParseUserInfo(feed.Info), DateTime.Now);
            var warned = new HashSet<string>((feed.Warned ?? "").Split('|'));
            foreach (var warning in warnings)
                if (!warned.Contains(warning.Key)) Notify(SubscriptionTitle(feed) + "\n" + warning.Value, new[] { "Открыть VPN", "vpn-page" });
            string joined = string.Join("|", warnings.Keys);
            if (joined != (feed.Warned ?? "")) { feed.Warned = joined; cfg.Save(); }
        }

        async Task CheckSubscription()
        {
            foreach (VpnSubscription feed in cfg.VpnSubscriptions.ToList())
            {
                if (!cfg.VpnSubscriptions.Contains(feed)) continue;
                var warnings = VpnInfo.SubscriptionWarnings(Vpn.ParseUserInfo(feed.Info), DateTime.Now);
                if (feed.IsStale(DateTime.Now, 1) && warnings.Keys.Except((feed.Warned ?? "").Split('|')).Any())
                    await RefreshSubscription(feed);
                if (cfg.VpnSubscriptions.Contains(feed)) WarnSubscription(feed);
            }
        }
    }
}
