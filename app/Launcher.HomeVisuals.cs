using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace ZapretLauncher
{
    partial class Launcher
    {
        bool MotionEnabled { get { return !cfg.ReduceMotion && SystemParameters.ClientAreaAnimation; } }
        bool WindowActive
        {
            get { return !quitting && !exiting && window.IsVisible && window.WindowState != WindowState.Minimized; }
        }
        bool HomeVisible { get { return WindowActive && pageIndex == 0; } }
        bool HomeMotionActive { get { return HomeVisible && MotionEnabled; } }

        string waveBrush = "Accent";
        bool homeChecking;
        bool? lastHomeMotion;
        readonly List<UIElement> shimmeringCards = new List<UIElement>();
        readonly List<TranslateTransform> routePulses = new List<TranslateTransform>();

        void BindHomeVisuals()
        {
            Click("BtnHomeMascot", OpenHomeAdvice);
            ClickSync("BtnHomeMotion", delegate
            {
                cfg.ReduceMotion = !cfg.ReduceMotion;
                cfg.Save();
                RefreshMotionControls();
                RefreshHomeActivity();
            });
            ClickSync("BtnHomeTeal", () => { SetAccent("teal"); SelectAccentSwatch(); });
            ClickSync("BtnHomeViolet", () => { SetAccent("violet"); SelectAccentSwatch(); });
            window.StateChanged += delegate { RefreshHomeActivity(); };
            window.IsVisibleChanged += delegate { RefreshHomeActivity(); };
            SystemParameters.StaticPropertyChanged += MotionSettingsChanged;
            window.Closed += delegate { SystemParameters.StaticPropertyChanged -= MotionSettingsChanged; };
            RefreshMotionControls();
        }

        void MotionSettingsChanged(object sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (args.PropertyName != "ClientAreaAnimation" || exiting) return;
            window.Dispatcher.BeginInvoke(new Action(delegate
            {
                if (exiting) return;
                RefreshMotionControls();
                RefreshHomeActivity();
            }));
        }

        void RefreshMotionControls()
        {
            var motion = E<Button>("BtnHomeMotion");
            motion.Content = MotionEnabled ? "\uE769" : "\uE768";
            motion.IsEnabled = SystemParameters.ClientAreaAnimation;
            ToolTipService.SetShowOnDisabled(motion, true);
            string label = T(!motion.IsEnabled ? "Анимации отключены в Windows" :
                MotionEnabled ? "Приостановить анимации" : "Включить анимации");
            motion.ToolTip = label;
            AutomationProperties.SetName(motion, label);
            E<Ellipse>("HomeTeal").SetResourceReference(Shape.StrokeProperty, cfg.Accent == "teal" ? "Text" : "CardEdge");
            E<Ellipse>("HomeViolet").SetResourceReference(Shape.StrokeProperty, cfg.Accent == "violet" ? "Text" : "CardEdge");
        }

        void RefreshHomeActivity()
        {
            // Первое чтение счётчиков выполняет таймер Dispatcher после запуска окна.
            if (!HomeVisible) UpdateHomeTraffic();
            if (vpnBusyShown) VpnBusy(true);
            bool active = HomeMotionActive;
            if (lastHomeMotion == active) return;
            lastHomeMotion = active;
            RefreshMascotMotion();
            UpdateHomeWaves(waveBrush, HomeTrafficLoad, homeChecking);
            UpdateRouteMotion();
            foreach (var card in shimmeringCards)
            {
                if (active && siteChecking) Shimmer(card);
                else card.BeginAnimation(UIElement.OpacityProperty, null);
            }
            if (homeBusyShown) BusyRing(true);
            foreach (var lane in raceLanes)
                if (lane.Running) AnimateRaceLane(lane);
            if (!exiting) UpdateIllustrations();
        }

        void PaintHomeHero(string bypass, List<SiteResult> sites, VpnView vpn)
        {
            bool held = VpnFirewall.IpHoldCount > 0;
            bool lost = vpn.Blocking || (vpnHealthIssue != null && !vpn.Verified && !vpnHealthChecking);
            bool checking = vpnHealthChecking || (vpn.On && !vpn.Ready && !lost && !vpn.Cancel) || siteChecking || picking;
            bool failed = sites != null && sites.Any(r => !r.Available);
            bool tested = sites != null && sites.Count > 0;
            bool warning = lost || held || bypass == "error" || (!checking && failed);
            string title = vpn.Blocking ? "Трафик приостановлен" :
                lost ? (vpn.Ready ? "Нет ответа через VPN" : "Нет связи с VPN") :
                held ? "Ожидается подтверждение IP" :
                vpn.Cancel ? "Ожидаю восстановления" :
                vpnHealthChecking ? "Проверяю подключение…" :
                vpn.On && !vpn.Ready ? "VPN переподключается…" :
                picking ? "Подбираю стратегию" : siteChecking ? "Проверяю сайты…" :
                bypass == "error" ? "Обход не работает" :
                failed ? "Есть проблемы с доступом" :
                vpn.Ready && !vpn.Verified ? "Туннель запущен" :
                bypass == "pause" ? "Обход на паузе" :
                bypass == "off" ? (vpn.Verified ? "VPN подключён" : "Обход выключен") :
                tested ? "Всё работает" : "Обход включён";
            string signal = vpn.Blocking || held ? "ЗАЩИТА АКТИВНА" : warning ? "НУЖНО ВНИМАНИЕ" :
                checking ? "ПРОВЕРКА" : "СОЕДИНЕНИЕ";
            waveBrush = warning ? "Wait" : "Accent";
            homeChecking = checking;
            var heading = Text("HomeHeadline");
            string translated = T(title);
            if (heading.Text != translated)
            {
                heading.Text = translated;
                if (HomeMotionActive)
                    heading.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.55, 1,
                        TimeSpan.FromMilliseconds(180)) { FillBehavior = FillBehavior.Stop });
            }
            Text("HomeSignalLabel").Text = T(signal);
            Text("HomeSignalLabel").SetResourceReference(TextBlock.ForegroundProperty, warning ? "WarnText" : "AccentHover");
            E<Ellipse>("HomeSignal").SetResourceReference(Shape.FillProperty, waveBrush);
            E<Border>("HomeVpnSurface").SetResourceReference(Border.BorderBrushProperty,
                lost || held ? "WarnBorder" : vpn.Verified ? "AccentBorder" : "CardEdge");
            Text("VpnShield").SetResourceReference(TextBlock.ForegroundProperty, lost || held ? "WarnText" : "AccentHover");
            E<Path>("HomeVpnTrace").SetResourceReference(Shape.StrokeProperty, lost || held ? "Wait" : "AccentHover");
            var bot = E<Button>("BtnHomeMascot");
            var advice = E<Button>("BtnHomeAdvice");
            bot.IsEnabled = advice.IsEnabled;
            AutomationProperties.SetName(bot, T("Робот") + " · " + advice.Content);
            UpdateHomeWaves(waveBrush, HomeTrafficLoad, checking);
            UpdateMascot(lost || held ? "alert" : checking ? "busy" : failed ? "sad" :
                vpn.Verified && (bypass == "off" || bypass == "pause") ? "happy" :
                MascotMood(bypass, siteChecking, busy || picking, sites));
        }

        // Линия иллюстрирует назначенное правило. Здесь нет измерения трафика отдельной программы.
        void ClearRouteMotion()
        {
            foreach (var pulse in routePulses) pulse.BeginAnimation(TranslateTransform.XProperty, null);
            routePulses.Clear();
        }

        void UpdateRouteMotion()
        {
            int index = 0;
            foreach (var pulse in routePulses)
            {
                if (!HomeMotionActive || !E<Expander>("HomeAppRoutes").IsExpanded)
                {
                    pulse.BeginAnimation(TranslateTransform.XProperty, null);
                    continue;
                }
                var run = new DoubleAnimationUsingKeyFrames
                {
                    Duration = TimeSpan.FromSeconds(5.2), RepeatBehavior = RepeatBehavior.Forever,
                    BeginTime = TimeSpan.FromMilliseconds(560 * index++)
                };
                run.KeyFrames.Add(new LinearDoubleKeyFrame(-0.2, KeyTime.FromTimeSpan(TimeSpan.Zero)));
                run.KeyFrames.Add(new LinearDoubleKeyFrame(1.2, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(2.1))));
                Timeline.SetDesiredFrameRate(run, 24);
                pulse.BeginAnimation(TranslateTransform.XProperty, run);
            }
        }

        Button RouteRow(string app, string route, bool held, bool animate)
        {
            string name = System.IO.Path.GetFileName(app);
            var button = new Button { ToolTip = app + "\n" + route };
            button.SetResourceReference(FrameworkElement.StyleProperty, "HomeRouteButton");
            AutomationProperties.SetName(button, name + " · " + route);
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(29) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MaxWidth = 216 });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.25, GridUnitType.Star), MaxWidth = 360 });
            var mark = new TextBlock { Text = held ? "\uE72E" : "\uECAA", FontSize = 15, VerticalAlignment = VerticalAlignment.Center };
            mark.SetResourceReference(TextBlock.FontFamilyProperty, "Icons");
            mark.SetResourceReference(TextBlock.ForegroundProperty, held ? "WarnText" : "AccentHover");
            grid.Children.Add(mark);
            var label = new TextBlock { Text = name, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis };
            Grid.SetColumn(label, 1);
            grid.Children.Add(label);
            var track = new Grid { Margin = new Thickness(12, 0, 16, 0), VerticalAlignment = VerticalAlignment.Center };
            var line = new Border { Height = 1, Margin = new Thickness(0, 0, 14, 0) };
            line.SetResourceReference(Border.BackgroundProperty, held ? "WarnBorder" : "Line");
            track.Children.Add(line);
            if (animate)
            {
                var pulse = new TranslateTransform(-0.2, 0);
                routePulses.Add(pulse);
                Color color = Theme.Color("Accent");
                var streak = new LinearGradientBrush { RelativeTransform = pulse, StartPoint = new Point(0, 0), EndPoint = new Point(1, 0) };
                streak.GradientStops.Add(new GradientStop(Colors.Transparent, 0));
                streak.GradientStops.Add(new GradientStop(color, .095));
                streak.GradientStops.Add(new GradientStop(Colors.Transparent, .11));
                track.Children.Add(new Border { Background = streak, Height = 2, Margin = line.Margin });
            }
            var end = new TextBlock { Text = held ? "\uE769" : "\uE72A", FontSize = 12, HorizontalAlignment = HorizontalAlignment.Right };
            end.SetResourceReference(TextBlock.FontFamilyProperty, "Icons");
            end.SetResourceReference(TextBlock.ForegroundProperty, held ? "WarnText" : "Muted");
            track.Children.Add(end);
            Grid.SetColumn(track, 2);
            grid.Children.Add(track);
            var destination = new TextBlock { Text = route, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Right, FontSize = 12 };
            destination.SetResourceReference(TextBlock.ForegroundProperty, held ? "WarnText" : "TextSub");
            Grid.SetColumn(destination, 3);
            grid.Children.Add(destination);
            button.Content = grid;
            button.Click += delegate { ShowAppTrace(app); };
            return button;
        }
    }
}
