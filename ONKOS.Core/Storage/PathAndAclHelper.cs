using System;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace ONKOS.Core.Storage
{
    public static class PathAndAclHelper
    {
        private const long MinFreeSpaceMarginBytes = 50L * 1024L * 1024L;

        public static string RootDataDirectory => @"C:\ProgramData\ONKOS";
        public static string BaseDataFolder => RootDataDirectory;
        public static string SecurityDirectory => Path.Combine(RootDataDirectory, "security");
        public static string LogsFolder => Path.Combine(RootDataDirectory, "logs");
        public static string InboxDirectory
        {
            get
            {
                string commonDocuments = Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments);
                if (string.IsNullOrWhiteSpace(commonDocuments))
                    commonDocuments = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Documents");
                return Path.Combine(commonDocuments, "ONKOS Transfer");
            }
        }
        public static string DefaultInboxFolder => InboxDirectory;

        public static string ProfileFilePath => Path.Combine(RootDataDirectory, "perfil.txt");
        public static string SettingsFilePath => Path.Combine(RootDataDirectory, "ruta_recibidos.txt");
        public static string ContactsFilePath => Path.Combine(RootDataDirectory, "contactos.tsv");
        public static string HistoryFilePath => Path.Combine(RootDataDirectory, "historial_transferencias.tsv");
        public static string UnseenReceivedFilePath => Path.Combine(RootDataDirectory, "recibidos_no_vistos.txt");

        public static void EnsureSecureDirectories()
        {
            Directory.CreateDirectory(RootDataDirectory);
            Directory.CreateDirectory(SecurityDirectory);
            Directory.CreateDirectory(LogsFolder);
            Directory.CreateDirectory(InboxDirectory);

            ApplySecurityDirectoryAcl(SecurityDirectory);
            // Inbox ACL is provisioned by the elevated installer. The LocalService
            // receiver must never attempt to rewrite ACLs on the user's Documents folder.
        }

        public static void EnsureBaseAndLogsFolders()
        {
            Directory.CreateDirectory(RootDataDirectory);
            Directory.CreateDirectory(LogsFolder);
            Directory.CreateDirectory(SecurityDirectory);
            ApplySecurityDirectoryAcl(SecurityDirectory);
        }

        public static void EnsureInboxReady(string folderPath)
        {
            string target = string.IsNullOrWhiteSpace(folderPath)
                ? DefaultInboxFolder
                : Path.GetFullPath(folderPath.Trim());

            Directory.CreateDirectory(target);
            // Permissions are managed by the elevated installer, not by the UI/service.

            try
            {
                string iconSource = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "recibidos.ico");
                string localIcon = Path.Combine(target, "recibidos.ico");
                if (File.Exists(iconSource))
                {
                    if (File.Exists(localIcon))
                        File.SetAttributes(localIcon, FileAttributes.Normal);
                    File.Copy(iconSource, localIcon, true);
                    File.SetAttributes(localIcon, FileAttributes.Hidden | FileAttributes.System);
                }

                string iniPath = Path.Combine(target, "desktop.ini");
                string iconRef = File.Exists(localIcon) ? "recibidos.ico,0" : (iconSource + ",0");
                if (File.Exists(iniPath))
                    File.SetAttributes(iniPath, FileAttributes.Normal);

                File.WriteAllLines(iniPath, new[]
                {
                    "[.ShellClassInfo]",
                    "IconResource=" + iconRef,
                    "IconFile=" + iconRef,
                    "IconIndex=0",
                    "InfoTip=Carpeta de archivos recibidos por ONKOS File Transfer"
                }, Encoding.Unicode);

                File.SetAttributes(iniPath, FileAttributes.Hidden | FileAttributes.System);
                var di = new DirectoryInfo(target);
                di.Attributes = (di.Attributes | FileAttributes.ReadOnly) & ~FileAttributes.Normal;
            }
            catch
            {
            }
        }

        public static bool HasEnoughFreeSpace(string folderPath, long requiredBytes, out string reason)
        {
            reason = string.Empty;
            try
            {
                string full = Path.GetFullPath(string.IsNullOrWhiteSpace(folderPath) ? DefaultInboxFolder : folderPath);
                string root = Path.GetPathRoot(full);
                if (string.IsNullOrWhiteSpace(root))
                    return true;

                var drive = new DriveInfo(root);
                if (!drive.IsReady)
                {
                    reason = $"La unidad '{root}' no está lista.";
                    return false;
                }

                long needed = Math.Max(0L, requiredBytes) + MinFreeSpaceMarginBytes;
                if (drive.AvailableFreeSpace < needed)
                {
                    reason = $"Espacio insuficiente en {root}. Disponible: {drive.AvailableFreeSpace / (1024L * 1024L)} MB.";
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                reason = "No se pudo comprobar el espacio disponible: " + ex.Message;
                return false;
            }
        }

        public static bool IsCurrentProcessElevated()
        {
            try
            {
                using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
                {
                    var principal = new WindowsPrincipal(identity);
                    return principal.IsInRole(WindowsBuiltInRole.Administrator);
                }
            }
            catch
            {
                return false;
            }
        }

        public static void ApplySecurityDirectoryAcl(string directoryPath)
        {
            if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
                return;

            try
            {
                var dirInfo = new DirectoryInfo(directoryPath);
                var acl = new DirectorySecurity();
                acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

                var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
                var adminsSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
                var localServiceSid = new SecurityIdentifier(WellKnownSidType.LocalServiceSid, null);
                var networkServiceSid = new SecurityIdentifier(WellKnownSidType.NetworkServiceSid, null);
                var usersSid = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);

                InheritanceFlags inheritFlags = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;

                acl.AddAccessRule(new FileSystemAccessRule(systemSid, FileSystemRights.FullControl, inheritFlags, PropagationFlags.None, AccessControlType.Allow));
                acl.AddAccessRule(new FileSystemAccessRule(adminsSid, FileSystemRights.FullControl, inheritFlags, PropagationFlags.None, AccessControlType.Allow));
                acl.AddAccessRule(new FileSystemAccessRule(localServiceSid, FileSystemRights.Modify, inheritFlags, PropagationFlags.None, AccessControlType.Allow));
                acl.AddAccessRule(new FileSystemAccessRule(networkServiceSid, FileSystemRights.Modify, inheritFlags, PropagationFlags.None, AccessControlType.Allow));
                acl.AddAccessRule(new FileSystemAccessRule(usersSid, FileSystemRights.ReadAndExecute, inheritFlags, PropagationFlags.None, AccessControlType.Allow));

                dirInfo.SetAccessControl(acl);
            }
            catch
            {
            }
        }

        public static void ApplyInboxDirectoryAcl(string directoryPath)
        {
            // Intentionally left as a no-op.
            // The receiver runs as NT AUTHORITY\\LocalService and does not have
            // WRITE_DAC on CommonDocuments. The elevated installer applies the ACL
            // once using icacls.exe. Reapplying it here caused UnauthorizedAccessException
            // and prevented the receiving service from starting.
        }
    }
}
