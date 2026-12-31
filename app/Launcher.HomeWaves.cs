using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace ZapretLauncher
{
    partial class Launcher
    {
        Canvas homeWaves;
        Image waveUpper, waveLower;
        Color? waveColor;
        ClockGroup waveClock;
        bool wavesPlaying;

        void UpdateHomeWaves(string brushKey, double load, bool checking)
        {
            if (homeWaves == null)
            {
                homeWaves = E<Canvas>("HomeWaves");
                // Сетка макета 820 × 236. Запас справа и снизу скрыт за границами холста.
                ScaleTransform scale = new ScaleTransform();
                Canvas art = new Canvas { Width = 820, Height = 236, RenderTransform = scale };
                waveUpper = WaveLayer();
                waveLower = WaveLayer();
                art.Children.Add(waveUpper);
                art.Children.Add(waveLower);
                homeWaves.Children.Add(art);
                Action resize = delegate
                {
                    scale.ScaleX = homeWaves.ActualWidth / 820;
                    scale.ScaleY = homeWaves.ActualHeight / 236;
                };
                homeWaves.SizeChanged += delegate { resize(); };
                resize();
            }

            // При смене темы значение ресурса может измениться при том же ключе.
            Color color = Theme.Color(brushKey);
            if (waveColor != color)
            {
                Point center = new Point(0.79, 0.53);
                RadialGradientBrush glow = new RadialGradientBrush(color, WaveTint(color, 0))
                {
                    Center = center, GradientOrigin = center, RadiusX = 0.235, RadiusY = 0.54, Opacity = 0.18
                };
                glow.Freeze();
                homeWaves.Background = glow;
                waveUpper.Source = DrawWaveLayer(color, 0);
                waveLower.Source = DrawWaveLayer(color, 16);
                waveColor = color;
            }

            if (!HomeMotionActive)
            {
                if (wavesPlaying) waveClock.Controller.Pause();
                wavesPlaying = false;
                return;
            }

            if (waveClock == null) waveClock = StartWaveMotion();
            else if (!wavesPlaying) waveClock.Controller.Resume();
            wavesPlaying = true;
            double traffic = double.IsNaN(load) ? 0 : Math.Min(1, Math.Max(0, load));
            double speed = checking ? 2.2 : 1 + traffic;
            if (waveClock.Controller.SpeedRatio != speed) waveClock.Controller.SpeedRatio = speed;
        }

        // Изгибы рисуем только при смене цвета. В движении WPF сдвигает два готовых слоя.
        static Image WaveLayer()
        {
            return new Image { Stretch = Stretch.None, CacheMode = new BitmapCache(1.5), RenderTransform = new TranslateTransform() };
        }

        static Color WaveTint(Color color, double opacity)
        {
            color.A = (byte)Math.Round(color.A * opacity);
            return color;
        }

        static DrawingImage DrawWaveLayer(Color color, int first)
        {
            LinearGradientBrush ink = new LinearGradientBrush { EndPoint = new Point(1, 0) };
            ink.GradientStops.Add(new GradientStop(WaveTint(color, 0), 0));
            ink.GradientStops.Add(new GradientStop(WaveTint(color, 0.35), 0.46));
            ink.GradientStops.Add(new GradientStop(color, 0.72));
            ink.GradientStops.Add(new GradientStop(WaveTint(color, 0), 0.86));
            Pen pen = new Pen(ink, 1);
            DrawingGroup group = new DrawingGroup();
            using (DrawingContext dc = group.Open())
            {
                // Одинаковое начало координат для обоих DrawingImage независимо от границ кривых.
                dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, 880, 290));
                for (int i = first; i < first + 16; ++i)
                {
                    double y = i * 2.5;
                    StreamGeometry line = new StreamGeometry();
                    using (StreamGeometryContext g = line.Open())
                    {
                        g.BeginFigure(new Point(130, 202 + y), false, false);
                        g.BezierTo(new Point(380, 247 - y), new Point(381, 21 + 2.35 * y), new Point(549, 120 + 0.84 * y), true, true);
                        g.BezierTo(new Point(717, 219 - 0.67 * y), new Point(739, 21 + 1.6 * y), new Point(870, 90 - y), true, true);
                    }
                    double strength = Math.Sin(i / 9.0 + 1.6);
                    dc.PushOpacity(0.1 + 0.48 * strength * strength);
                    dc.DrawGeometry(null, pen, line);
                    dc.Pop();
                }
            }
            DrawingImage image = new DrawingImage(group);
            image.Freeze();
            return image;
        }

        static DoubleAnimation WaveDrift(double distance, double seconds)
        {
            return new DoubleAnimation(-distance, distance, new Duration(TimeSpan.FromSeconds(seconds)))
            {
                AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
            };
        }

        ClockGroup StartWaveMotion()
        {
            ParallelTimeline motion = new ParallelTimeline();
            Timeline.SetDesiredFrameRate(motion, 30);
            motion.Children.Add(WaveDrift(14, 5.2));
            motion.Children.Add(WaveDrift(-5, 3.6));
            motion.Children.Add(WaveDrift(-10, 4.4));
            motion.Children.Add(WaveDrift(6, 4.9));
            ClockGroup clock = (ClockGroup)motion.CreateClock(true);
            waveUpper.RenderTransform.ApplyAnimationClock(TranslateTransform.XProperty, (AnimationClock)clock.Children[0]);
            waveUpper.RenderTransform.ApplyAnimationClock(TranslateTransform.YProperty, (AnimationClock)clock.Children[1]);
            waveLower.RenderTransform.ApplyAnimationClock(TranslateTransform.XProperty, (AnimationClock)clock.Children[2]);
            waveLower.RenderTransform.ApplyAnimationClock(TranslateTransform.YProperty, (AnimationClock)clock.Children[3]);
            return clock;
        }
    }
}
