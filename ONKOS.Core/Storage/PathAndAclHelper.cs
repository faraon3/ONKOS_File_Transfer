using System;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using ONKOS.Core.Logging;

namespace ONKOS.Core.Storage
{
    public static class PathAndAclHelper
    {
        public static string RootDataDirectory => @"C:\ProgramData\ONKOS";
        public static string SecurityDirectory => Path.Combine(RootDataDirectory, "security");
        public static string InboxDirectory => Path.Combine(RootDataDirectory, "Inbox");

        public static void EnsureSecureDirectories()
        {
            Directory.CreateDirectory(RootDataDirectory);
            Directory.CreateDirectory(SecurityDirectory);
            Directory.CreateDirectory(InboxDirectory);

            ApplySecurityDirectoryAcl(SecurityDirectory);
            ApplyInboxDirectoryAcl(InboxDirectory);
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

                // Usuarios estándar: solo lectura y ejecución (sin escritura ni borrado en seguridad)
                acl.AddAccessRule(new FileSystemAccessRule(usersSid, FileSystemRights.ReadAndExecute, inheritFlags, PropagationFlags.None, AccessControlType.Allow));

                dirInfo.SetAccessControl(acl);
            }
            catch (Exception ex)
            {
                FileLogger.Instance.Warn("Storage.Acl", $"No se pudo aplicar ACL estricta a '{directoryPath}' ({ex.Message}).");
            }
        }

        public static void ApplyInboxDirectoryAcl(string directoryPath)
        {
            if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
                return;

            try
            {
                var dirInfo = new DirectoryInfo(directoryPath);
                var acl = new DirectorySecurity();
                acl.SetAccessRuleProtection(isProtected: false, preserveInheritance: true);

                var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
                var adminsSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
                var localServiceSid = new SecurityIdentifier(WellKnownSidType.LocalServiceSid, null);
                var usersSid = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);

                InheritanceFlags inheritFlags = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;

                acl.AddAccessRule(new FileSystemAccessRule(systemSid, FileSystemRights.FullControl, inheritFlags, PropagationFlags.None, AccessControlType.Allow));
                acl.AddAccessRule(new FileSystemAccessRule(adminsSid, FileSystemRights.FullControl, inheritFlags, PropagationFlags.None, AccessControlType.Allow));
                acl.AddAccessRule(new FileSystemAccessRule(localServiceSid, FileSystemRights.Modify, inheritFlags, PropagationFlags.None, AccessControlType.Allow));
                acl.AddAccessRule(new FileSystemAccessRule(usersSid, FileSystemRights.ReadAndExecute, inheritFlags, PropagationFlags.None, AccessControlType.Allow));

                dirInfo.SetAccessControl(acl);
            }
            catch (Exception ex)
            {
                FileLogger.Instance.Warn("Storage.Acl", $"No se pudo aplicar ACL a '{directoryPath}' ({ex.Message}).");
            }
        }
    }
}
