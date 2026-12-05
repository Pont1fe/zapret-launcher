using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace ZapretLauncher
{
    // The pointer changes only after the complete payload is on disk. Legacy paths remain readable by older launchers.
    sealed class VpnCoreSlot
    {
        readonly string legacyExe, legacyVersion, root, pointer;
        readonly string executable;
        string active;
        readonly SemaphoreSlim installGate = new SemaphoreSlim(1, 1);

        internal VpnCoreSlot(string legacyExe, string legacyVersion)
        {
            this.legacyExe = legacyExe;
            this.legacyVersion = legacyVersion;
            executable = Path.GetFileName(legacyExe);
            root = Path.Combine(Vpn.Dir, "cores", Path.GetFileNameWithoutExtension(executable));
            pointer = Path.Combine(root, "active.txt");
            Guid id;
            string saved = File.Exists(pointer) ? File.ReadAllText(pointer).Trim() : "";
            if (Guid.TryParseExact(saved, "N", out id) && File.Exists(Path.Combine(root, saved, executable))) active = saved;
        }

        internal string Exe { get { return active == null ? legacyExe : Path.Combine(root, active, executable); } }

        internal string Version
        {
            get
            {
                string file = active == null ? legacyVersion : Path.Combine(root, active, "version.txt");
                return File.Exists(file) && File.Exists(Exe) ? File.ReadAllText(file).Trim() : null;
            }
        }

        internal async Task InstallIfNeeded(Func<string, bool> needed, Func<Task> install)
        {
            await installGate.WaitAsync();
            try
            {
                if (needed(Version)) await install();
            }
            finally { installGate.Release(); }
        }

        void Select(string id)
        {
            Util.WritePrivateText(pointer, id ?? "");
            active = id;
        }

        internal async Task Publish(string source, string version, Func<Task> stop, Func<Task> start)
        {
            string id = Guid.NewGuid().ToString("N");
            string stage = Path.Combine(root, id);
            string previous = active;
            bool switched = false, stopped = false;
            try
            {
                Exception error = null;
                try
                {
                    Directory.CreateDirectory(stage);
                    foreach (string file in Directory.GetFiles(source))
                        File.Copy(file, Path.Combine(stage, Path.GetFileName(file)));
                    using (var image = File.OpenRead(Path.Combine(stage, executable)))
                        if (image.ReadByte() != 'M' || image.ReadByte() != 'Z')
                            throw new InvalidDataException("Invalid VPN core executable: " + executable);
                    File.WriteAllText(Path.Combine(stage, "version.txt"), version);

                    if (stop != null) { stopped = true; await stop(); }
                    Select(id);
                    switched = true;
                    if (start != null) await start();
                }
                catch (Exception e) { error = e; }

                if (error != null)
                {
                    try
                    {
                        if (switched)
                        {
                            try { if (stop != null) await stop(); }
                            finally { Select(previous); }
                        }
                        if (stopped && start != null) await start();
                    }
                    catch (Exception restoreError) { throw new AggregateException(error, restoreError); }
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
                }
            }
            finally
            {
                if (active != id)
                    try { Directory.Delete(stage, true); } catch { }
            }

            foreach (string folder in Directory.GetDirectories(root))
            {
                string name = Path.GetFileName(folder);
                Guid unused;
                if (name == id || name == previous || !Guid.TryParseExact(name, "N", out unused)) continue;
                try { if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) == 0) Directory.Delete(folder, true); }
                catch { }
            }
        }
    }
}
