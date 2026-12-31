// Точка входа: один экземпляр (повторный запуск открывает окно), --autostart, --uninstall, --restarted
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

[assembly: AssemblyTitle("Zapret Launcher")]
[assembly: AssemblyProduct("Zapret Launcher")]
[assembly: AssemblyCompany("Pont1fe")]
[assembly: AssemblyCopyright("Copyright (c) 2026 Pont1fe")]
[assembly: AssemblyDescription("Запуск и автообновление zapret-discord-youtube")]
[assembly: AssemblyVersion(ZapretLauncher.AppVersion.Value)]
[assembly: AssemblyFileVersion(ZapretLauncher.AppVersion.Value)]
[assembly: AssemblyInformationalVersion(ZapretLauncher.AppVersion.Display)]

namespace ZapretLauncher
{
    static class AppVersion
    {
        internal static bool IsTest { get { return Display != Value; } }
        public const string Value = "4.4.0";
#if TEST_BUILD
        public const string Display = Value + "-test";
#else
        public const string Display = Value;
#endif
    }

    static class App
    {
        internal const string MutexName = @"Global\ZapretLauncher";
        const string ShowEventName = @"Global\" + Consts.TaskName + "Show";
        static Mutex mutex;
        static bool owned;

        [STAThread]
        static int Main(string[] args)
        {
            Qr.RegisterResolver();   // до первого обращения к встроенной библиотеке QR
            bool autostart = args.Contains("--autostart");
            bool uninstall = args.Contains("--uninstall");
            bool restarted = args.Contains("--restarted");
            Config cfg = Config.Load();
            I18n.Init(cfg.Language);

            // приложение, общие стили и тема нужны до первого окна и диалога
            Application app = new Application();
            app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("styles.xaml"))
                app.Resources.MergedDictionaries.Add((ResourceDictionary)System.Windows.Markup.XamlReader.Load(s));
            Theme.Apply(cfg.Theme, cfg.Transparent, cfg.Accent, File.Exists(Paths.Wallpaper));

            if (uninstall) return args.Contains("--quiet") ? Uninstaller.Quiet() : Uninstaller.Interactive();

            bool created;
            mutex = new Mutex(true, MutexName, out created);
            if (!created && restarted)
            {
                // после самообновления старый экземпляр ещё может завершаться
                try { created = mutex.WaitOne(TimeSpan.FromSeconds(10)); } catch (AbandonedMutexException) { created = true; }
            }
            if (!created)
            {
                EventWaitHandle show;
                if (EventWaitHandle.TryOpenExisting(ShowEventName, out show)) { using (show) show.Set(); }
                else Dialog.Show(null, I18n.T("Закройте запущенную версию Zapret Launcher и повторите запуск."));
                return 0;
            }
            owned = true;
            if (Environment.GetEnvironmentVariable("ZAPRETLAUNCHER_DEMO") != "1")
            {
                try { InstallDirectorySecurity.SecureInstallation(Paths.Root); }
                catch (Exception e)
                {
                    Dialog.Show(null, e.Message, "Zapret Launcher", MessageBoxButton.OK, MessageBoxImage.Error);
                    ReleaseMutex();
                    return 1;
                }
                SelfUpdate.CleanupOld();
            }
            // ошибка вне окна (фоновый поток) закрывает процесс — успеваем записать, что случилось
            AppDomain.CurrentDomain.UnhandledException += (s, e) =>
            {
                Exception ex = e.ExceptionObject as Exception;
                if (ex == null) return;
                try { Log.Write("Лаунчер аварийно закрылся: " + ex); } catch { }
                Report.SaveCrash(ex, cfg);
            };

            app.DispatcherUnhandledException += (s, e) =>
            {
                Log.Write("Непредвиденная ошибка: " + e.Exception);
                Dialog.Show(null, I18n.T(e.Exception.Message), "Zapret Launcher", MessageBoxButton.OK, MessageBoxImage.Error);
                e.Handled = true;
            };
            Window splash = autostart ? null : Splash.Show();
            Launcher launcher = new Launcher(autostart, cfg);
            if (splash != null) Splash.Close(splash);

            EventWaitHandle showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
            ThreadPool.RegisterWaitForSingleObject(showEvent, delegate
            {
                app.Dispatcher.BeginInvoke(new Action(launcher.ShowWindow));
            }, null, -1, false);

            app.Run();
            ReleaseMutex();
            return 0;
        }

        public static void ReleaseMutex()
        {
            if (!owned) return;
            owned = false;
            try { mutex.ReleaseMutex(); } catch { }
            mutex.Dispose();
        }
    }

    // Заставка при запуске: значок и название, пока главное окно собирается; потом плавно исчезает
    static class Splash
    {
        public static Window Show()
        {
            Window w = new Window
            {
                WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = System.Windows.Media.Brushes.Transparent,
                ResizeMode = ResizeMode.NoResize, Width = 240, Height = 240, Topmost = true, ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.CenterScreen, ShowActivated = false
            };
            System.Windows.Media.TextOptions.SetTextFormattingMode(w, System.Windows.Media.TextFormattingMode.Display);
            System.Windows.Controls.StackPanel content = new System.Windows.Controls.StackPanel { VerticalAlignment = VerticalAlignment.Center };
            content.Children.Add(new System.Windows.Controls.Image { Source = Icons.ToImageSource(Icons.Draw(160, "on")), Width = 80, Height = 80 });
            System.Windows.Controls.TextBlock title = new System.Windows.Controls.TextBlock
            {
                Text = "Zapret Launcher", FontFamily = new System.Windows.Media.FontFamily("Segoe UI"), FontSize = 16, FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 16, 0, 0), Foreground = Theme.Brush("Text")
            };
            System.Windows.Controls.TextBlock version = new System.Windows.Controls.TextBlock
            {
                Text = Consts.Version, FontFamily = new System.Windows.Media.FontFamily("Segoe UI"), FontSize = 11,
                HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 4, 0, 0), Foreground = Theme.Brush("Muted")
            };
            content.Children.Add(title);
            content.Children.Add(version);
            w.Content = new System.Windows.Controls.Border
            {
                Margin = new Thickness(20), CornerRadius = new CornerRadius(28), Background = Theme.Brush("CardRaised"),
                BorderBrush = Theme.Brush("Line"), BorderThickness = new Thickness(1), Child = content,
                Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 24, ShadowDepth = 4, Opacity = 0.35 }
            };
            w.Show();
            // дорисовать заставку сейчас, пока поток не занят сборкой главного окна
            w.Dispatcher.Invoke(System.Windows.Threading.DispatcherPriority.Render, new Action(() => { }));
            return w;
        }

        public static void Close(Window w)
        {
            System.Windows.Media.Animation.DoubleAnimation fade = new System.Windows.Media.Animation.DoubleAnimation(0, new Duration(TimeSpan.FromMilliseconds(220)));
            fade.BeginTime = TimeSpan.FromMilliseconds(150);
            fade.Completed += delegate { w.Close(); };
            w.BeginAnimation(UIElement.OpacityProperty, fade);
        }
    }

    static class Uninstaller
    {
        // Вызов из «Установленных приложений» Windows
        public static int Interactive()
        {
            if (Dialog.Show(null, I18n.T("Удалить Zapret Launcher?\n\nОбход и Telegram-прокси будут остановлены. Удалятся автозапуск, драйвер WinDivert, записи Telegram в hosts, ярлыки и папка ") +
                Paths.Root + I18n.T(" со всеми файлами."), I18n.T("Удаление Zapret Launcher"), MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return 1;
            try
            {
                RemoveInstalled();
                Dialog.Show(null, I18n.T("Zapret Launcher удалён."));
                return 0;
            }
            catch (Exception e)
            {
                Dialog.Show(null, I18n.T("Не удалось удалить полностью: ") + I18n.T(e.Message), "Zapret Launcher", MessageBoxButton.OK, MessageBoxImage.Error);
                return 1;
            }
        }

        // Без вопросов и окон — так удаляют winget и Scoop (QuietUninstallString); итог — код выхода и строка в журнале
        public static int Quiet()
        {
            try { RemoveInstalled(); return 0; }
            catch (Exception e) { Log.Write("Не удалось удалить полностью: " + e.Message); return 1; }
        }

        static void RemoveInstalled()
        {
            using (var guard = new Mutex(false, App.MutexName))
            {
                CloseOtherInstances();
                bool acquired;
                try { acquired = guard.WaitOne(TimeSpan.FromSeconds(4)); } catch (AbandonedMutexException) { acquired = true; }
                if (!acquired) throw new InvalidOperationException(I18n.T("Закройте запущенную версию Zapret Launcher и повторите запуск."));
                try { Remove(true).GetAwaiter().GetResult(); }
                finally { guard.ReleaseMutex(); }
            }
        }

        static void CloseOtherInstances()
        {
            foreach (Process p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(Paths.Exe)))
                if (p.Id != Process.GetCurrentProcess().Id && Util.ProcessAt(p, Paths.Exe)) { try { p.Kill(); p.WaitForExit(3000); } catch { } }
            // и PowerShell-версию лаунчера из той же папки
            try
            {
                using (ManagementObjectSearcher q = new ManagementObjectSearcher("SELECT ProcessId, CommandLine FROM Win32_Process WHERE Name='powershell.exe'"))
                    foreach (ManagementObject o in q.Get())
                    {
                        string cmd = o["CommandLine"] as string;
                        if (cmd != null && cmd.IndexOf(Path.Combine(Paths.Root, "ZapretLauncher.ps1"), StringComparison.OrdinalIgnoreCase) >= 0)
                            try { Process.GetProcessById(Convert.ToInt32(o["ProcessId"])).Kill(); } catch { }
                    }
            }
            catch { }
        }

        // Всё, что лаунчер создаёт в своей папке (Paths, Vpn.Dir, загрузки ядер, SelfUpdate, TaskbarMenu)
        public static readonly string[] OwnDirs = { "zapret", "zapret.old", "zapret.old.previous", "zapret.swap", "temp", "vpn", "tgproxy", "vpn-download", "xray-download", "awg-download" };
        public static readonly string[] OwnFiles = {
            "ZapretLauncher.exe.setup-prev", "vpn-measurements.json", "vpn-history.json",
            "ZapretLauncher.exe", "ZapretLauncher.exe.old", "ZapretLauncher.exe.new", "ZapretLauncher.prev.exe", "ZapretLauncherCmd.exe",
            "launcher.json", "launcher.json.tmp", "launcher.json.broken", "launcher.log", "launcher.log.1", "history.txt", "hosts.backup",
            "site-presets.json", "telegram-hosts.txt", "command.txt", "autostart-task.xml", "crash.txt", "crash.old.txt", "wallpaper.img" };

        public static async Task Remove(bool deleteFiles)
        {
            await Task.Run(() => VpnFirewall.Clear());
            await Zapret.Stop(true);
            await Telegram.StopProxy();
            await Vpn.Stop();
            if (Zapret.Service() != null) await Zapret.RemoveService();
            Autostart.Set(false);
            try { Telegram.SetHosts(false); } catch (Exception e) { Log.Write(e.Message); }
            // защищённый DNS включал лаунчер — возвращаем автоматический DNS
            Config cfg = Config.Load();
            if (cfg.SecureDns.Length > 0) SecureDns.Disable(cfg.DnsAdapters);
            Shell.RemoveShortcuts();
            Shell.RemoveUninstallEntry();
            // папка команд меню панели задач в ProgramData: только свой файл и саму папку, если она пустая (без обхода вглубь — её мог создать кто угодно)
            try { File.Delete(TaskbarMenu.CommandFile); Directory.Delete(Path.GetDirectoryName(TaskbarMenu.CommandFile)); } catch { }
            Log.Write("Автозапуск, службы, ярлыки и записи в hosts удалены");
            // удаляем только свои файлы и папки (лаунчер могли поставить в папку, где лежит что-то ещё), а саму папку — если она опустела
            if (deleteFiles && File.Exists(Paths.Exe))
            {
                Func<string, string> q = name => "\"" + Path.Combine(Paths.Root, name) + "\"";
                string script = "timeout /t 3 /nobreak >nul & " +
                    string.Join(" & ", OwnDirs.Select(d => "rmdir /s /q " + q(d))) + " & " +
                    string.Join(" & ", OwnFiles.Select(f => "del /f /q " + q(f))) + " & rmdir \"" + Paths.Root.TrimEnd('\\') + "\"";
                ProcessStartInfo psi = new ProcessStartInfo("cmd.exe", "/c " + script + " 2>nul");
                psi.WindowStyle = ProcessWindowStyle.Hidden;
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                psi.WorkingDirectory = Path.GetTempPath();
                Process.Start(psi);
            }
        }
    }
}
