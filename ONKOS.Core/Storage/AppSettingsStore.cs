using System;
using System.IO;
using System.Text;
using ONKOS.Core.Logging;

namespace ONKOS.Core.Storage
{
    public static class AppSettingsStore
    {
        private const string SettingsMutex = @"Global\ONKOS_Settings_Lock";

        public static string GetDefaultInboxFolder()
        {
            return PathAndAclHelper.DefaultInboxFolder;
        }

        public static string GetInboxFolder()
        {
            try
            {
                PathAndAclHelper.EnsureBaseAndLogsFolders();

                string saved = string.Empty;
                if (File.Exists(PathAndAclHelper.SettingsFilePath))
                {
                    saved = AtomicFileStore.ReadAllTextShared(
                        PathAndAclHelper.SettingsFilePath,
                        Encoding.UTF8,
                        SettingsMutex).Trim();
                }

                string oldProgramDataInbox = Path.Combine(PathAndAclHelper.RootDataDirectory, "Inbox");
                string oldDesktopInbox = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                    "Archivos Recibidos ONKOS");

                bool wasOldDefault =
                    string.Equals(saved, oldProgramDataInbox, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(saved, oldDesktopInbox, StringComparison.OrdinalIgnoreCase);

                if (!string.IsNullOrWhiteSpace(saved) && !wasOldDefault)
                    return saved;

                string chosen = PathAndAclHelper.DefaultInboxFolder;
                AtomicFileStore.WriteAllTextAtomic(
                    PathAndAclHelper.SettingsFilePath,
                    chosen,
                    Encoding.UTF8,
                    SettingsMutex);

                return chosen;
            }
            catch (Exception ex)
            {
                FileLogger.Instance.Warn(
                    "AppSettingsStore",
                    $"No se pudo leer ruta_recibidos.txt; usando ruta por defecto ({ex.GetType().Name}: {ex.Message}).");
                return PathAndAclHelper.DefaultInboxFolder;
            }
        }

        public static void SetInboxFolder(string folderPath)
        {
            if (string.IsNullOrWhiteSpace(folderPath))
                throw new ArgumentException("La carpeta de recibidos no puede estar vacía.", nameof(folderPath));

            string cleanPath = Path.GetFullPath(folderPath.Trim());
            PathAndAclHelper.EnsureInboxReady(cleanPath);

            string spaceReason;
            if (!PathAndAclHelper.HasEnoughFreeSpace(cleanPath, 0L, out spaceReason))
                throw new IOException(spaceReason);

            AtomicFileStore.WriteAllTextAtomic(
                PathAndAclHelper.SettingsFilePath,
                cleanPath,
                Encoding.UTF8,
                SettingsMutex);

            FileLogger.Instance.Info("AppSettingsStore", "Carpeta de recibidos actualizada: " + cleanPath);
        }

        public static bool TryEnsureInboxReady(out string activeFolder, out string errorMessage)
        {
            activeFolder = PathAndAclHelper.DefaultInboxFolder;
            errorMessage = string.Empty;

            try
            {
                activeFolder = GetInboxFolder();
                PathAndAclHelper.EnsureInboxReady(activeFolder);

                string spaceReason;
                if (!PathAndAclHelper.HasEnoughFreeSpace(activeFolder, 0L, out spaceReason))
                {
                    errorMessage = spaceReason;
                    FileLogger.Instance.Error("AppSettingsStore", errorMessage);
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                errorMessage = "Error preparando carpeta de recibidos: " + ex.Message;
                FileLogger.Instance.Error("AppSettingsStore", errorMessage, ex);
                return false;
            }
        }
    }
}
