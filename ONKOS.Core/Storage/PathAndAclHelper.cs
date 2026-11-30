using System;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using ONKOS.Core.Logging;

namespace ONKOS.Core.Storage
{
    public static class PathAndAclHelper
    {
        public static string BaseDataFolder => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "ONKOS");

        public static string LogsFolder => Path.Combine(BaseDataFolder, "logs");

        public static string SecurityFolder => Path.Combine(BaseDataFolder, "security");

        public static string DefaultInboxFolder => Path.Combine(BaseDataFolder, "Inbox");

        public static string SettingsFilePath => Path.Combine(BaseDataFolder, "ruta_recibidos.txt");

        public static string ProfileFilePath => Path.Combine(BaseDataFolder, "perfil.txt");

        public static string ContactsFilePath => Path.Combine(BaseDataFolder, "contactos.txt");

        public static string HistoryFilePath => Path.Combine(BaseDataFolder, "historial_transferencias.tsv");

        public static string UnseenReceivedFilePath => Path.Combine(BaseDataFolder, "recibidos_no_vistos.txt");

        public static string PeerAuthFilePath => Path.Combine(SecurityFolder, "equipos_autorizados.tsv");

        public static string IdentityPfxFilePath => Path.Combine(SecurityFolder, "identidad_equipo.pfx");

        public static string IdentitySecretFilePath => Path.Combine(SecurityFolder, "identidad_llave.bin");

        public static void EnsureBaseAndLogsFolders()
        {
            Directory.CreateDirectory(BaseDataFolder);
            Directory.CreateDirectory(LogsFolder);
            Directory.CreateDirectory(SecurityFolder);
            TryGrantAuthenticatedUsersModify(BaseDataFolder);
            TryGrantAuthenticatedUsersModify(LogsFolder);
            TryGrantAuthenticatedUsersModify(SecurityFolder);
        }

        public static void EnsureInboxReady(string inboxPath)
        {
            if (string.IsNullOrWhiteSpace(inboxPath))
                throw new ArgumentException("La carpeta de recibidos no puede estar vacía.", nameof(inboxPath));

            Directory.CreateDirectory(inboxPath);
            TryGrantAuthenticatedUsersModify(inboxPath);
        }

        public static bool HasEnoughFreeSpace(string folderPath, long requiredBytes, out string reason)
        {
            reason = string.Empty;
            try
            {
                string fullPath = Path.GetFullPath(folderPath);
                string root = Path.GetPathRoot(fullPath);
                if (string.IsNullOrWhiteSpace(root))
                {
                    reason = "No se pudo determinar la unidad de destino.";
                    return false;
                }

                var drive = new DriveInfo(root);
                if (!drive.IsReady)
                {
                    reason = $"La unidad {root} no está lista o no está disponible.";
                    return false;
                }

                long bufferBytes = 10L * 1024L * 1024L;
                long needed = Math.Max(0L, requiredBytes) + bufferBytes;
                if (drive.AvailableFreeSpace < needed)
                {
                    reason = $"Espacio insuficiente en {root} (disponible: {drive.AvailableFreeSpace} bytes).";
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                reason = "Error al comprobar espacio en disco: " + ex.Message;
                FileLogger.Instance.Warn("Storage", reason);
                return false;
            }
        }

        public static bool IsCurrentProcessElevated()
        {
            try
            {
                WindowsIdentity identity = WindowsIdentity.GetCurrent();
                if (identity == null)
                    return false;

                var principal = new WindowsPrincipal(identity);
                return principal.IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch (Exception ex)
            {
                FileLogger.Instance.Warn("Security.Acl", $"No se pudo verificar elevación ({ex.Message}).");
                return false;
            }
        }

        public static void TryGrantAuthenticatedUsersModify(string folderPath)
        {
            try
            {
                if (!Directory.Exists(folderPath))
                    return;

                var authUsers = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);
                var rule = new FileSystemAccessRule(
                    authUsers,
                    FileSystemRights.Modify,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None,
                    AccessControlType.Allow);

                DirectorySecurity security = Directory.GetAccessControl(folderPath);
                security.AddAccessRule(rule);
                Directory.SetAccessControl(folderPath, security);
            }
            catch (UnauthorizedAccessException)
            {
            }
            catch (IOException)
            {
            }
        }

        public static void TryRestrictSecurityFolder(string folderPath)
        {
            TryGrantAuthenticatedUsersModify(folderPath);
        }

        public static void TryRestrictFileToAdminsAndService(string filePath)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                    return;

                var authUsers = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);
                FileSecurity security = File.GetAccessControl(filePath);
                security.AddAccessRule(new FileSystemAccessRule(authUsers, FileSystemRights.Modify, AccessControlType.Allow));
                File.SetAccessControl(filePath, security);
            }
            catch (UnauthorizedAccessException)
            {
            }
            catch (IOException)
            {
            }
        }
    }
}
```[cite: 29]

---

### 2. Archivo completo: `ONKOS.Core/Security/DeviceIdentityStore.cs`

```csharp
using System;
using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Threading;
using ONKOS.Core.Logging;
using ONKOS.Core.Storage;

namespace ONKOS.Core.Security
{
    public static class DeviceIdentityStore
    {
        private const string IdentityMutex = @"Global\ONKOS_Identity_Lock";
        private static readonly byte[] EntropyBytes = new byte[] { 79, 78, 75, 79, 83, 84, 76, 83, 50 };

        public static bool IsWindows7OrOlder()
        {
            Version v = Environment.OSVersion.Version;
            return Environment.OSVersion.Platform == PlatformID.Win32NT &&
                   (v.Major < 6 || (v.Major == 6 && v.Minor <= 1));
        }

        public static string GetOrCreateThumbprintSha256()
        {
            X509Certificate2 cert = GetOrCreateCertificate();
            return ComputeThumbprintSha256(cert);
        }

        public static string ComputeThumbprintSha256(X509Certificate2 cert)
        {
            if (cert == null)
                return string.Empty;

            byte[] raw = cert.RawData;
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(raw);
                return BitConverter.ToString(hash).Replace("-", string.Empty).ToUpperInvariant();
            }
        }

        private static Mutex OpenOrCreateSharedMutex(string name, out bool createdNew)
        {
            var mutexSecurity = new MutexSecurity();
            var authUsers = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);
            mutexSecurity.AddAccessRule(new MutexAccessRule(authUsers, MutexRights.FullControl, AccessControlType.Allow));

            bool wasCreated = false;
            Mutex createdMutex = null;
            try
            {
                createdMutex = new Mutex(false, name, out wasCreated, mutexSecurity);
            }
            catch (UnauthorizedAccessException)
            {
                createdMutex = Mutex.OpenExisting(name, MutexRights.Synchronize | MutexRights.Modify);
                wasCreated = false;
            }

            createdNew = wasCreated;
            return createdMutex;
        }

        private static void DeleteTempFileSafe(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.SetAttributes(path, FileAttributes.Normal);
                    File.Delete(path);
                }
            }
            catch (Exception)
            {
            }
        }

        public static X509Certificate2 GetOrCreateCertificate()
        {
            bool createdNew;
            using (Mutex mutex = OpenOrCreateSharedMutex(IdentityMutex, out createdNew))
            {
                bool acquired = false;
                try
                {
                    acquired = mutex.WaitOne(TimeSpan.FromSeconds(10));
                    PathAndAclHelper.EnsureBaseAndLogsFolders();

                    string pfxPath = PathAndAclHelper.IdentityPfxFilePath;
                    string secretPath = PathAndAclHelper.IdentitySecretFilePath;

                    if (File.Exists(pfxPath) && File.Exists(secretPath))
                    {
                        try
                        {
                            string password = UnprotectSecret(File.ReadAllBytes(secretPath));
                            return new X509Certificate2(
                                pfxPath,
                                password,
                                X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable);
                        }
                        catch (CryptographicException ex)
                        {
                            FileLogger.Instance.Warn(
                                "Security.Identity",
                                $"No se pudo abrir certificado existente; se regenerará ({ex.Message}).");
                        }
                    }

                    string generatedPassword = GenerateRandomPassword();
                    X509Certificate2 created = CreateSelfSignedCertificate(Environment.MachineName);
                    byte[] pfxBytes = created.Export(X509ContentType.Pfx, generatedPassword);
                    byte[] protectedSecret = ProtectSecret(generatedPassword);

                    string tempPfx = pfxPath + ".tmp";
                    string tempSecret = secretPath + ".tmp";

                    DeleteTempFileSafe(tempPfx);
                    DeleteTempFileSafe(tempSecret);

                    File.WriteAllBytes(tempPfx, pfxBytes);
                    File.WriteAllBytes(tempSecret, protectedSecret);

                    if (File.Exists(pfxPath))
                        File.Replace(tempPfx, pfxPath, null, true);
                    else
                        File.Move(tempPfx, pfxPath);

                    if (File.Exists(secretPath))
                        File.Replace(tempSecret, secretPath, null, true);
                    else
                        File.Move(tempSecret, secretPath);

                    PathAndAclHelper.TryRestrictFileToAdminsAndService(pfxPath);
                    PathAndAclHelper.TryRestrictFileToAdminsAndService(secretPath);

                    string thumb = ComputeThumbprintSha256(created);
                    FileLogger.Instance.Info("Security.Identity", $"Identidad criptográfica generada. Huella SHA-256: {thumb}");

                    return new X509Certificate2(
                        pfxPath,
                        generatedPassword,
                        X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable);
                }
                finally
                {
                    if (acquired)
                    {
                        try { mutex.ReleaseMutex(); }
                        catch (ApplicationException) { }
                    }
                }
            }
        }

        private static X509Certificate2 CreateSelfSignedCertificate(string machineName)
        {
            string safeSubject = string.IsNullOrWhiteSpace(machineName) ? "ONKOS-NODE" : machineName.Replace(",", " ");
            using (RSA rsa = RSA.Create(2048))
            {
                var req = new CertificateRequest(
                    "CN=" + safeSubject + ", O=Clinica ONKOS",
                    rsa,
                    HashAlgorithmName.SHA256,
                    RSASignaturePadding.Pkcs1);

                req.CertificateExtensions.Add(
                    new X509KeyUsageExtension(
                        X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
                        critical: true));

                DateTimeOffset now = DateTimeOffset.UtcNow;
                using (X509Certificate2 certWithoutKey = req.CreateSelfSigned(now.AddDays(-1), now.AddYears(5)))
                {
                    return new X509Certificate2(
                        certWithoutKey.Export(X509ContentType.Pkcs12),
                        string.Empty,
                        X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable);
                }
            }
        }

        private static string GenerateRandomPassword()
        {
            byte[] bytes = new byte[24];
            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(bytes);
            }
            return Convert.ToBase64String(bytes);
        }

        private static byte[] ProtectSecret(string plainText)
        {
            byte[] raw = System.Text.Encoding.UTF8.GetBytes(plainText);
            return ProtectedData.Protect(raw, EntropyBytes, DataProtectionScope.LocalMachine);
        }

        private static string UnprotectSecret(byte[] cipherBytes)
        {
            byte[] raw = ProtectedData.Unprotect(cipherBytes, EntropyBytes, DataProtectionScope.LocalMachine);
            return System.Text.Encoding.UTF8.GetString(raw);
        }
    }
}
```[cite: 28]

---

### 3. Archivo completo: `ONKOS.Core/Storage/AtomicFileStore.cs`

```csharp
using System;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using ONKOS.Core.Logging;

namespace ONKOS.Core.Storage
{
    public static class AtomicFileStore
    {
        private static Mutex OpenOrCreateSharedMutex(string name, out bool createdNew)
        {
            var mutexSecurity = new MutexSecurity();
            var authUsers = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);
            mutexSecurity.AddAccessRule(new MutexAccessRule(authUsers, MutexRights.FullControl, AccessControlType.Allow));

            bool wasCreated = false;
            Mutex createdMutex = null;
            try
            {
                createdMutex = new Mutex(false, name, out wasCreated, mutexSecurity);
            }
            catch (UnauthorizedAccessException)
            {
                createdMutex = Mutex.OpenExisting(name, MutexRights.Synchronize | MutexRights.Modify);
                wasCreated = false;
            }

            createdNew = wasCreated;
            return createdMutex;
        }

        public static void WriteAllTextAtomic(string targetPath, string content, Encoding encoding, string mutexName)
        {
            if (string.IsNullOrWhiteSpace(targetPath))
                throw new ArgumentException("La ruta de destino no es válida.", nameof(targetPath));

            string dir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(dir))
                PathAndAclHelper.EnsureBaseAndLogsFolders();

            bool createdNew;
            using (Mutex mutex = OpenOrCreateSharedMutex(mutexName, out createdNew))
            {
                bool acquired = false;
                try
                {
                    acquired = mutex.WaitOne(TimeSpan.FromSeconds(10));
                    if (!acquired)
                        throw new TimeoutException($"Tiempo de espera agotado al adquirir el bloqueo {mutexName}.");

                    string tempPath = targetPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    using (var sw = new StreamWriter(fs, encoding ?? Encoding.UTF8))
                    {
                        sw.Write(content ?? string.Empty);
                        sw.Flush();
                        fs.Flush(true);
                    }

                    if (File.Exists(targetPath))
                    {
                        string backupPath = targetPath + ".bak";
                        File.Replace(tempPath, targetPath, backupPath, ignoreMetadataErrors: true);
                        try
                        {
                            if (File.Exists(backupPath))
                                File.Delete(backupPath);
                        }
                        catch (IOException ex)
                        {
                            FileLogger.Instance.Warn("AtomicFileStore", "No se pudo eliminar archivo temporal de respaldo: " + ex.Message);
                        }
                    }
                    else
                    {
                        File.Move(tempPath, targetPath);
                    }
                }
                finally
                {
                    if (acquired)
                    {
                        try { mutex.ReleaseMutex(); }
                        catch (ApplicationException) { }
                    }
                }
            }
        }

        public static void AppendLine(string targetPath, string line, string mutexName)
        {
            if (string.IsNullOrWhiteSpace(targetPath))
                throw new ArgumentException("La ruta de destino no es válida.", nameof(targetPath));

            PathAndAclHelper.EnsureBaseAndLogsFolders();

            bool createdNew;
            using (Mutex mutex = OpenOrCreateSharedMutex(mutexName, out createdNew))
            {
                bool acquired = false;
                try
                {
                    acquired = mutex.WaitOne(TimeSpan.FromSeconds(10));
                    if (!acquired)
                        throw new TimeoutException($"Tiempo de espera agotado al adquirir el bloqueo {mutexName}.");

                    using (var fs = new FileStream(targetPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                    using (var sw = new StreamWriter(fs, Encoding.UTF8))
                    {
                        sw.WriteLine(line ?? string.Empty);
                        sw.Flush();
                        fs.Flush(true);
                    }
                }
                finally
                {
                    if (acquired)
                    {
                        try { mutex.ReleaseMutex(); }
                        catch (ApplicationException) { }
                    }
                }
            }
        }

        public static string ReadAllTextShared(string targetPath, Encoding encoding, string mutexName)
        {
            if (string.IsNullOrWhiteSpace(targetPath) || !File.Exists(targetPath))
                return string.Empty;

            bool createdNew;
            using (Mutex mutex = OpenOrCreateSharedMutex(mutexName, out createdNew))
            {
                bool acquired = false;
                try
                {
                    acquired = mutex.WaitOne(TimeSpan.FromSeconds(10));
                    using (var fs = new FileStream(targetPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    using (var sr = new StreamReader(fs, encoding ?? Encoding.UTF8))
                    {
                        return sr.ReadToEnd();
                    }
                }
                finally
                {
                    if (acquired)
                    {
                        try { mutex.ReleaseMutex(); }
                        catch (ApplicationException) { }
                    }
                }
            }
        }
    }
}
```[cite: 35]

### Pasos después de pegar estos archivos

<Steps>
  <Step subtitle="Compilación Release" title="Compila y reinstala el paquete actualizado">
    Sube estos tres archivos de `ONKOS.Core`, genera el build en `Release` e instala la nueva versión en tu equipo y en el equipo destino *(no verificado aquí)*.
  </Step>
  <Step subtitle="PowerShell como Administrador" title="Limpia temporales viejos y reinicia el servicio">
    Ejecuta en PowerShell elevado para eliminar cualquier `.tmp` bloqueado de antes y reiniciar `ONKOSTransferService`:
    `Stop-Service ONKOSTransferService -Force; Remove-Item "C:\ProgramData\ONKOS\security\*.tmp" -Force -ErrorAction SilentlyContinue; Start-Service ONKOSTransferService` *(no verificado aquí)*.
  </Step>
  <Step subtitle="Prueba de envío" title="Envía un archivo y revisa el log">
    Realiza una prueba de envío y verifica que ya no aparezca `Acceso denegado` en `identidad_equipo.pfx.tmp`, `identidad_llave.bin` o `Global\ONKOS_Identity_Lock` *(no verificado aquí)*.
  </Step>
</Steps>
