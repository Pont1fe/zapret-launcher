// Помощник для меню на значке в панели задач: работает без прав администратора, поэтому пункты меню не вызывают UAC.
// Кладёт команду в очередь своего канала в %ProgramData%. Если лаунчер не запущен,
// запускает его через задачу автозапуска (без UAC), а если её нет — обычным способом.
using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;

[assembly: AssemblyTitle("Zapret Launcher command helper")]
[assembly: AssemblyProduct("Zapret Launcher")]

static class Cmd
{
#if TEST_BUILD
    internal const string TaskName = "ZapretLauncherTest";
#else
    internal const string TaskName = "ZapretLauncher";
#endif

    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length == 0) return 1;
        string root = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
        // в папку лаунчера без прав администратора писать нельзя — команда идёт через общую папку ProgramData
        // (лаунчер может работать от другой учётной записи, и её профиль ему не виден)
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), TaskName);
        // Публикуем готовую команду переименованием. У параллельных запусков свои временные файлы.
        string file = Path.Combine(dir, "command-" + DateTime.UtcNow.Ticks.ToString("D19") + "-" + Guid.NewGuid().ToString("N") + ".txt");
        string tmp = file + ".tmp";
        try
        {
            Directory.CreateDirectory(dir);
            if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) return 2;
            File.WriteAllText(tmp, string.Join(" ", args));
            File.Move(tmp, file);
        }
        catch { try { File.Delete(tmp); } catch { } return 2; }

        string exe = Path.Combine(root, "ZapretLauncher.exe");
        foreach (Process process in Process.GetProcessesByName("ZapretLauncher"))
            using (process)
                try { if (string.Equals(process.MainModule.FileName, exe, StringComparison.OrdinalIgnoreCase)) return 0; }
                catch (Exception) { }
        if (Run("schtasks.exe", "/Run /TN " + TaskName) == 0) return 0;
        try { Process.Start(new ProcessStartInfo(Path.Combine(root, "ZapretLauncher.exe")) { UseShellExecute = true }); } catch { }
        return 0;
    }

    static int Run(string exe, string args)
    {
        try
        {
            ProcessStartInfo psi = new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true };
            using (Process p = Process.Start(psi)) { p.WaitForExit(10000); return p.HasExited ? p.ExitCode : -1; }
        }
        catch { return -1; }
    }
}
