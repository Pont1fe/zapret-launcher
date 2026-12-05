using System;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;

namespace ZapretLauncher
{
    internal static class InstallDirectorySecurity
    {
        static readonly SecurityIdentifier Administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        static readonly SecurityIdentifier SystemAccount = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        static readonly SecurityIdentifier Users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        const string TrustedInstaller = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
        const FileSystemRights WriteRights = FileSystemRights.WriteData | FileSystemRights.AppendData |
            FileSystemRights.WriteAttributes | FileSystemRights.WriteExtendedAttributes | FileSystemRights.Delete |
            FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;

        static bool Trusted(IdentityReference sid)
        {
            return sid.Equals(Administrators) || sid.Equals(SystemAccount) || sid.Value == TrustedInstaller;
        }

        internal static bool OthersCanWrite(FileSystemSecurity acl)
        {
            return acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().Any(rule =>
                rule.AccessControlType == AccessControlType.Allow && !Trusted(rule.IdentityReference) &&
                (rule.FileSystemRights & WriteRights) != 0);
        }

        internal static bool NeedsLock(FileSystemSecurity acl)
        {
            return !Trusted(acl.GetOwner(typeof(SecurityIdentifier))) || OthersCanWrite(acl);
        }

        internal static bool OthersCanRead(FileSystemSecurity acl)
        {
            return acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().Any(rule =>
                rule.AccessControlType == AccessControlType.Allow && !Trusted(rule.IdentityReference) &&
                (rule.FileSystemRights & FileSystemRights.ReadData) != 0);
        }

        internal static void SetPrivateRules(FileSystemSecurity acl, InheritanceFlags inherit)
        {
            acl.SetAccessRuleProtection(true, false);
            foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, false, typeof(SecurityIdentifier)))
                acl.RemoveAccessRuleSpecific(rule);
            acl.AddAccessRule(new FileSystemAccessRule(Administrators, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            acl.AddAccessRule(new FileSystemAccessRule(SystemAccount, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
            {
                if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                    acl.SetOwner(Administrators);
                else
                    acl.AddAccessRule(new FileSystemAccessRule(identity.User, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            }
        }

        internal static void CreatePrivateDirectory(string path)
        {
            var acl = new DirectorySecurity();
            SetPrivateRules(acl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit);
            Directory.CreateDirectory(path, acl);
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
        static extern bool MoveFileEx(string source, string destination, int flags);

        internal static void PublishPrivateFile(string source, string destination)
        {
            // Rename preserves the private ACL of the new file, including when replacing a legacy public file.
            if (!MoveFileEx(source, destination, 0x1 | 0x8))
                throw new System.ComponentModel.Win32Exception(System.Runtime.InteropServices.Marshal.GetLastWin32Error());
        }

        static bool LauncherEntry(string path)
        {
            string name = Path.GetFileName(path).ToLowerInvariant();
            return name.StartsWith("zapretlauncher") || name.StartsWith("zapret.") || name.StartsWith("vpn-download") ||
                name.StartsWith("launcher.") || name.StartsWith("telegram-hosts.") || name.StartsWith("hosts.backup") ||
                new[] { "zapret", "vpn", "tgproxy", "temp", "history.txt", "wallpaper.img", "start.bat", "crash.txt", "crash.prev.txt" }.Contains(name);
        }

        internal static void SecureInstallation(string root)
        {
            root = Path.GetFullPath(root).TrimEnd('\\');
            if (root.Length <= Path.GetPathRoot(root + "\\").TrimEnd('\\').Length)
                throw new IOException("Выберите отдельную папку для Zapret Launcher.");
            for (DirectoryInfo parent = new DirectoryInfo(root); parent != null; parent = parent.Parent)
                if ((parent.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("В пути установки есть ссылка: " + parent.FullName);
            string[] entries = Directory.GetFileSystemEntries(root);
            if (NeedsLock(Directory.GetAccessControl(root)) && entries.Any(path => !LauncherEntry(path)))
                throw new IOException("Для защиты файлов поместите Zapret Launcher в отдельную папку.");
            Secure(root, false);
            foreach (string entry in entries.Where(LauncherEntry))
            {
                string name = Path.GetFileName(entry);
                bool secret = name.Equals("vpn", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("launcher.json", StringComparison.OrdinalIgnoreCase);
                Secure(entry, true, secret);
            }
        }

        static void Secure(string path, bool recursive, bool secret = false)
        {
            FileAttributes attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Папка установки и её файлы не должны быть ссылками: " + path);
            bool directory = (attributes & FileAttributes.Directory) != 0;
            FileSystemSecurity current = directory ? (FileSystemSecurity)Directory.GetAccessControl(path) : File.GetAccessControl(path);
            if (NeedsLock(current) || (secret && OthersCanRead(current)))
            {
                FileSystemSecurity secured = directory ? (FileSystemSecurity)new DirectorySecurity() : new FileSecurity();
                var inherit = directory ? InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit : InheritanceFlags.None;
                SetPrivateRules(secured, inherit);
                if (!secret) secured.AddAccessRule(new FileSystemAccessRule(Users, FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));
                if (directory) Directory.SetAccessControl(path, (DirectorySecurity)secured);
                else File.SetAccessControl(path, (FileSecurity)secured);
                current = directory ? (FileSystemSecurity)Directory.GetAccessControl(path) : File.GetAccessControl(path);
                if (NeedsLock(current) || (secret && OthersCanRead(current))) throw new IOException("Не удалось защитить файл или папку установки: " + path);
            }
            if (directory && recursive)
                foreach (string child in Directory.EnumerateFileSystemEntries(path))
                    Secure(child, true, secret);
        }
    }
}
