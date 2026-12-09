using System;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace ONKOS.Core.Security
{
    public static class DeviceIdentityStore
    {
        public static string SecurityDirectory => Path.Combine(@"C:\ProgramData\ONKOS", "security");
        public static string CertificatePath => Path.Combine(SecurityDirectory, "identidad_equipo.pfx");
        public static string KeyMetaPath => Path.Combine(SecurityDirectory, "identidad_llave.bin");

        public static bool IsWindows7OrOlder()
        {
            Version v = Environment.OSVersion.Version;
            return v.Major < 6 || (v.Major == 6 && v.Minor <= 1);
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

        public static X509Certificate2 GetOrCreateCertificate()
        {
            Directory.CreateDirectory(SecurityDirectory);

            // The Windows service (LocalService) and desktop UI run under different
            // identities. Importing the shared PFX into the persistent machine key
            // store can create account-specific private-key ACLs and break mutual TLS.
            // Keep the protected PFX as the durable identity and load its key in-memory.
            X509KeyStorageFlags flags =
                X509KeyStorageFlags.EphemeralKeySet |
                X509KeyStorageFlags.Exportable;

            if (File.Exists(CertificatePath))
            {
                try
                {
                    var existing = new X509Certificate2(CertificatePath, string.Empty, flags);
                    if (existing.HasPrivateKey)
                        return existing;
                    existing.Dispose();
                }
                catch
                {
                    // Si falla la carga, se intentará generar una identidad limpia
                }
            }

            string subjectName = "CN=ONKOS-" + Environment.MachineName;
            using (var rsa = RSA.Create(2048))
            {
                var req = new CertificateRequest(subjectName, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

                // New identities advertise both TLS roles explicitly. Existing deployed
                // PFX files are deliberately preserved and are never rotated by an update.
                req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
                req.CertificateExtensions.Add(new X509KeyUsageExtension(
                    X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
                    critical: true));

                var eku = new OidCollection();
                eku.Add(new Oid("1.3.6.1.5.5.7.3.1")); // TLS Web Server Authentication
                eku.Add(new Oid("1.3.6.1.5.5.7.3.2")); // TLS Web Client Authentication
                req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(eku, critical: false));
                req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, critical: false));

                DateTimeOffset now = DateTimeOffset.UtcNow;
                using (X509Certificate2 selfSigned = req.CreateSelfSigned(now.AddDays(-1), now.AddYears(10)))
                {
                    byte[] pfxBytes = selfSigned.Export(X509ContentType.Pfx, string.Empty);
                    string tmpPath = CertificatePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    File.WriteAllBytes(tmpPath, pfxBytes);

                    if (File.Exists(CertificatePath))
                    {
                        try { File.Delete(CertificatePath); }
                        catch { }
                    }

                    File.Move(tmpPath, CertificatePath);

                    string thumb = ComputeThumbprintSha256(selfSigned);
                    string metaTmp = KeyMetaPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    File.WriteAllText(metaTmp, thumb, Encoding.UTF8);
                    if (File.Exists(KeyMetaPath))
                    {
                        try { File.Delete(KeyMetaPath); }
                        catch { }
                    }
                    File.Move(metaTmp, KeyMetaPath);

                    return new X509Certificate2(CertificatePath, string.Empty, flags);
                }
            }
        }

        public static string GetOrCreateThumbprintSha256()
        {
            try
            {
                using (X509Certificate2 cert = GetOrCreateCertificate())
                {
                    return ComputeThumbprintSha256(cert);
                }
            }
            catch
            {
                return TryGetLocalFingerprintSha256();
            }
        }

        public static string TryGetLocalFingerprintSha256()
        {
            try
            {
                if (File.Exists(KeyMetaPath))
                {
                    string txt = File.ReadAllText(KeyMetaPath, Encoding.UTF8).Trim();
                    if (!string.IsNullOrWhiteSpace(txt))
                        return txt;
                }

                using (X509Certificate2 cert = GetOrCreateCertificate())
                {
                    return ComputeThumbprintSha256(cert);
                }
            }
            catch
            {
                return string.Empty;
            }
        }
    }
}
