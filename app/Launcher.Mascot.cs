// Талисман главной. Выражение лица и наклон головы видны и при отключённой анимации.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace ZapretLauncher
{
    partial class Launcher
    {
        // Состояние обхода и сайтов. При потере VPN главная отдельно передаёт alert.
        public static string MascotMood(string state, bool checking, bool busy, List<SiteResult> res)
        {
            if (busy || checking) return "busy";
            if (state == "off") return "sleep";
            if (state == "error") return "sad";
            if (state == "pause" || res == null || res.Count == 0) return "calm";
            return res.All(r => r.Ok) ? "happy" : "sad";
        }

        public static string MascotTip(string mood)
        {
            return mood == "sleep" ? "Сплю — обход выключен" : mood == "busy" ? "Секунду, проверяю…" : mood == "sad" ? "Что-то не открывается"
                 : mood == "alert" ? "Нет связи с VPN" : mood == "happy" ? "Всё открывается!" : "Всё спокойно";
        }

        Path robotEyes, robotGlow, robotHead;
        SolidColorBrush robotTint;
        Ellipse robotLamp, robotLampGlow;
        Ellipse[] robotDots;
        TextBlock mascotZ;
        Canvas robotFace, robotHalo;
        ScaleTransform mascotBlink;
        RotateTransform robotTilt, robotSpin;
        TranslateTransform robotLook, mascotHop, mascotZMove, robotFloat;
        DispatcherTimer mascotBlinkTimer;
        string mascotMood, mascotLook, mascotPlaying;
        readonly Random mascotRnd = new Random();

        static Color Mix(Color a, Color b, double t) { return Color.FromRgb((byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t)); }

        static Geometry Pair(double x1, double x2, double y, double w, double h, double r)
        {
            GeometryGroup g = new GeometryGroup();
            g.Children.Add(new RectangleGeometry(new Rect(x1, y, w, h), r, r));
            g.Children.Add(new RectangleGeometry(new Rect(x2, y, w, h), r, r));
            return g;
        }

        static Ellipse Dot(double cx, double cy, double r)
        {
            Ellipse e = new Ellipse { Width = r * 2, Height = r * 2 };
            Canvas.SetLeft(e, cx - r);
            Canvas.SetTop(e, cy - r);
            return e;
        }

        static Rectangle Box(double x, double y, double w, double h, double r, Brush fill)
        {
            Rectangle b = new Rectangle { Width = w, Height = h, RadiusX = r, RadiusY = r, Fill = fill };
            Canvas.SetLeft(b, x);
            Canvas.SetTop(b, y);
            return b;
        }

        void BuildMascot()
        {
            // Координаты макета 240 × 210. Viewbox масштабирует рисунок целиком вместе с ореолом.
            Canvas art = new Canvas { Width = 240, Height = 210 };
            robotTint = new SolidColorBrush();
            Ellipse reflection = new Ellipse { Width = 112, Height = 12, Fill = robotTint, Opacity = 0.17, Effect = new BlurEffect { Radius = 9 } };
            Canvas.SetLeft(reflection, 65);
            Canvas.SetTop(reflection, 182);
            art.Children.Add(reflection);

            robotSpin = new RotateTransform(0, 120, 107);
            robotHalo = new Canvas { Width = 240, Height = 210, RenderTransform = robotSpin };
            robotHalo.Children.Add(new Path { Data = new EllipseGeometry(new Point(120, 107), 95, 95),
                Stroke = robotTint, StrokeThickness = 3, StrokeDashArray = new DoubleCollection { 0.34, 3 }, Opacity = 0.24 });
            robotHalo.Children.Add(new Path { Data = Geometry.Parse("M33,67 A96,96 0 0 1 75,22 M207,147 A96,96 0 0 1 165,192"),
                Stroke = robotTint, StrokeThickness = 2.5, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round });
            art.Children.Add(robotHalo);

            LinearGradientBrush shell = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0.28, 1),
                GradientStops = {
                    new GradientStop(Color.FromRgb(0x98, 0xA5, 0xB6), 0),
                    new GradientStop(Color.FromRgb(0x57, 0x64, 0x75), 0.19),
                    new GradientStop(Color.FromRgb(0x30, 0x37, 0x47), 0.58),
                    new GradientStop(Color.FromRgb(0x1B, 0x21, 0x2F), 1)
                } };
            shell.Freeze();
            robotTilt = new RotateTransform(0, 120, 107);
            robotFloat = new TranslateTransform();
            mascotHop = new TranslateTransform();
            Canvas body = new Canvas { Width = 240, Height = 210, RenderTransform = new TransformGroup { Children = { robotTilt, robotFloat, mascotHop } } };
            art.Children.Add(body);

            body.Children.Add(Box(116, 28, 8, 28, 4, shell));
            robotLampGlow = Dot(120, 27, 13);
            robotLampGlow.Fill = robotTint;
            robotLampGlow.Effect = new BlurEffect { Radius = 10, KernelType = KernelType.Gaussian };
            robotLampGlow.Opacity = 0.6;
            robotLamp = Dot(120, 27, 10);
            body.Children.Add(robotLampGlow);
            body.Children.Add(robotLamp);
            Brush rim = new SolidColorBrush(Color.FromRgb(0x10, 0x17, 0x20));
            foreach (double x in new[] { 27.0, 188.0 })
            {
                Rectangle ear = Box(x, 84, 25, 46, 10, shell);
                ear.Stroke = rim;
                ear.StrokeThickness = 2;
                body.Children.Add(ear);
            }
            body.Children.Add(new Path { Data = Geometry.Parse("M31,98 V115 M209,98 V115"), Stroke = robotTint,
                StrokeThickness = 3, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round });
            robotHead = new Path { Data = new RectangleGeometry(new Rect(39, 49, 162, 118), 44, 44), Fill = shell,
                Stroke = new SolidColorBrush(Color.FromArgb(153, 0x78, 0x85, 0x95)),
                Effect = new DropShadowEffect { BlurRadius = 12, ShadowDepth = 5, Direction = 270 } };
            body.Children.Add(robotHead);
            body.Children.Add(new Path { Data = Geometry.Parse("M63,56 Q120,44 177,56"), Stroke = robotTint, StrokeThickness = 2, Opacity = 0.55 });

            LinearGradientBrush screen = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0.42, 1),
                GradientStops = {
                    new GradientStop(Color.FromRgb(0x1D, 0x30, 0x40), 0),
                    new GradientStop(Color.FromRgb(0x0B, 0x12, 0x1E), 0.5),
                    new GradientStop(Color.FromRgb(0x08, 0x0C, 0x12), 1)
                } };
            body.Children.Add(new Path { Data = new RectangleGeometry(new Rect(49, 60, 142, 94), 35, 35), Fill = screen, Stroke = rim, StrokeThickness = 3 });
            body.Children.Add(new Path { Data = Geometry.Parse("M55,99 Q55,65 88,65 H156 Q177,65 182,85 Q101,76 55,118 Z"),
                Fill = new LinearGradientBrush(Color.FromArgb(44, 238, 246, 255), Color.FromArgb(0, 221, 236, 255), 90) });
            body.Children.Add(new Path { Data = Pair(68, 158, 122, 14, 3, 1.5), Fill = robotTint, Opacity = 0.55 });

            // Глаза и свечение движутся вместе, а индикатор проверки остаётся на месте.
            robotLook = new TranslateTransform();
            mascotBlink = new ScaleTransform(1, 1, 120, 105);
            robotFace = new Canvas { RenderTransform = new TransformGroup { Children = { mascotBlink, robotLook } } };
            robotGlow = new Path { StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round, Opacity = 0.75,
                                   Effect = new BlurEffect { Radius = 10, KernelType = KernelType.Gaussian } };
            robotEyes = new Path { StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round };
            robotFace.Children.Add(robotGlow);
            robotFace.Children.Add(robotEyes);
            body.Children.Add(robotFace);
            robotDots = new[] { Dot(109, 129, 2.7), Dot(120, 129, 2.7), Dot(131, 129, 2.7) };
            foreach (Ellipse d in robotDots) body.Children.Add(d);

            mascotZ = new TextBlock { Text = "z", FontSize = 24, FontWeight = FontWeights.Bold };
            mascotZ.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            mascotZMove = new TranslateTransform();
            mascotZ.RenderTransform = mascotZMove;
            Canvas.SetLeft(mascotZ, 146);
            Canvas.SetTop(mascotZ, 11);
            art.Children.Add(mascotZ);

            E<Border>("Mascot").Child = new Viewbox { Child = art };
            mascotBlinkTimer = new DispatcherTimer();
            mascotBlinkTimer.Tick += delegate { Blink(); mascotBlinkTimer.Interval = TimeSpan.FromMilliseconds(2500 + mascotRnd.Next(3500)); };
        }

        void UpdateMascot(string mood)
        {
            if (robotEyes == null) BuildMascot();
            E<Border>("Mascot").ToolTip = mood == "alert" ? Text("HomeHeadline").Text : T(MascotTip(mood));
            bool warning = mood == "alert" || mood == "sad";
            Color glow = Theme.Color(warning ? "Wait" : "Accent");
            string look = mood + glow + Theme.Dark;
            if (mascotLook == look) { RefreshMascotMotion(); return; }

            bool react = mascotPlaying != null && mood != mascotMood;
            mascotMood = mood;
            mascotLook = look;
            ((DropShadowEffect)robotHead.Effect).Color = Theme.Dark ? Colors.Black : Color.FromRgb(0x30, 0x2A, 0x50);
            ((DropShadowEffect)robotHead.Effect).Opacity = Theme.Dark ? 0.5 : 0.25;
            robotTilt.Angle = mood == "alert" ? -7 : 0;
            robotFloat.Y = mood == "alert" ? 6 : 0;
            robotLook.Y = mood == "sad" ? 3 : 0;
            robotHalo.Opacity = mood == "busy" ? 1 : warning || mood == "sleep" ? 0.16 : 0.55;

            robotTint.Color = mood == "sleep" ? Color.FromRgb(0x54, 0x61, 0x72) : glow;
            Color lamp = robotTint.Color;
            robotLamp.Fill = new RadialGradientBrush { Center = new Point(0.35, 0.2), GradientOrigin = new Point(0.35, 0.2),
                RadiusX = 0.75, RadiusY = 0.75, GradientStops = {
                    new GradientStop(Mix(lamp, Colors.White, mood == "sleep" ? 0.25 : 0.88), 0),
                    new GradientStop(lamp, 0.55), new GradientStop(Color.FromArgb(153, lamp.R, lamp.G, lamp.B), 1)
                } };
            robotLampGlow.Visibility = mood == "sleep" ? Visibility.Collapsed : Visibility.Visible;
            mascotZ.Visibility = mood == "sleep" ? Visibility.Visible : Visibility.Collapsed;
            Brush eye = new SolidColorBrush(Mix(glow, Colors.White, Theme.Dark ? 0.19 : 0.32));
            foreach (Ellipse d in robotDots) { d.Fill = eye; d.Visibility = mood == "busy" ? Visibility.Visible : Visibility.Collapsed; }

            Geometry expression;
            double stroke = 0;
            switch (mood)
            {
                case "happy":
                    expression = Geometry.Parse("M76,110 Q87,86 99,110 M141,110 Q152,86 164,110");
                    stroke = 9;
                    break;
                case "alert":
                    expression = Geometry.Parse("M78,104 L98,96 M142,96 L162,104 M111,128 Q120,119 129,128");
                    stroke = 7;
                    break;
                case "sad":
                    expression = Geometry.Parse("M78,100 L98,93 V111 Q98,115 94,115 H82 Q78,115 78,111 Z M142,93 L162,100 V111 Q162,115 158,115 H146 Q142,115 142,111 Z");
                    break;
                case "sleep":
                    expression = Geometry.Parse("M76,110 H98 M142,110 H164");
                    stroke = 6;
                    break;
                case "busy":
                    expression = Pair(80, 148, 91, 12, 25, 6);
                    break;
                default:
                    expression = Pair(77, 145, 90, 18, 28, 8);
                    break;
            }
            robotEyes.Data = robotGlow.Data = expression;
            robotEyes.StrokeThickness = stroke;
            robotEyes.Stroke = stroke > 0 ? eye : null;
            robotEyes.Fill = stroke > 0 ? null : eye;
            robotEyes.Opacity = mood == "sleep" ? 0.45 : 1;
            robotGlow.StrokeThickness = stroke + 4;
            robotGlow.Stroke = robotTint;
            robotGlow.Fill = stroke > 0 ? null : robotTint;
            robotGlow.Visibility = mood == "sleep" ? Visibility.Collapsed : Visibility.Visible;

            RefreshMascotMotion();
            if (!react || mascotPlaying == null) return;
            // Короткий отклик только при реальной смене настроения, без повтора при возврате на главную.
            if (mood == "sad")
                mascotHop.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0, 4, TimeSpan.FromMilliseconds(65))
                    { AutoReverse = true, RepeatBehavior = new RepeatBehavior(3), FillBehavior = FillBehavior.Stop });
            else if (mood == "happy" || mood == "alert" || mood == "busy")
                mascotHop.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, mood == "alert" ? 5 : -7, TimeSpan.FromMilliseconds(145))
                    { AutoReverse = true, EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }, FillBehavior = FillBehavior.Stop });
        }

        void RefreshMascotMotion()
        {
            if (robotEyes == null) return;
            string playing = HomeMotionActive ? mascotMood : null;
            if (playing == mascotPlaying) return;
            mascotPlaying = playing;

            // Снять и циклы, и незавершённые одноразовые движения. Вернутся базовые значения позы.
            mascotBlinkTimer.Stop();
            mascotBlink.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            mascotHop.BeginAnimation(TranslateTransform.XProperty, null);
            mascotHop.BeginAnimation(TranslateTransform.YProperty, null);
            robotFloat.BeginAnimation(TranslateTransform.YProperty, null);
            robotSpin.BeginAnimation(RotateTransform.AngleProperty, null);
            robotLook.BeginAnimation(TranslateTransform.XProperty, null);
            robotLampGlow.BeginAnimation(UIElement.OpacityProperty, null);
            foreach (Ellipse d in robotDots) d.BeginAnimation(UIElement.OpacityProperty, null);
            mascotZMove.BeginAnimation(TranslateTransform.YProperty, null);
            mascotZ.BeginAnimation(UIElement.OpacityProperty, null);
            if (playing == null) return;

            if (playing == "sleep")
            {
                mascotZMove.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(5, -12, TimeSpan.FromSeconds(2.4)) { RepeatBehavior = RepeatBehavior.Forever });
                mascotZ.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(1, 0, TimeSpan.FromSeconds(2.4)) { RepeatBehavior = RepeatBehavior.Forever });
                return;
            }
            if (playing == "alert") return;
            if (playing != "sad")
            {
                DoubleAnimation hover = new DoubleAnimation(1, -5, TimeSpan.FromSeconds(2.6)) { AutoReverse = true,
                    RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } };
                Timeline.SetDesiredFrameRate(hover, 30);
                robotFloat.BeginAnimation(TranslateTransform.YProperty, hover);
            }
            if (playing == "busy")
            {
                robotSpin.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1.7)) { RepeatBehavior = RepeatBehavior.Forever });
                robotLook.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(-11, 11, TimeSpan.FromSeconds(1.4))
                    { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } });
                robotLampGlow.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.2, 0.8, TimeSpan.FromMilliseconds(500))
                    { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever });
                for (int i = 0; i < robotDots.Length; i++)
                    robotDots[i].BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(1, 0.2, TimeSpan.FromMilliseconds(450))
                        { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, BeginTime = TimeSpan.FromMilliseconds(150 * i) });
                return;
            }
            mascotBlinkTimer.Interval = TimeSpan.FromMilliseconds(3000);
            mascotBlinkTimer.Start();
        }

        void Blink()
        {
            if (!HomeMotionActive) { RefreshMascotMotion(); return; }
            mascotBlink.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1, 0.08, TimeSpan.FromMilliseconds(90))
                { AutoReverse = true, FillBehavior = FillBehavior.Stop });
        }
    }
}
