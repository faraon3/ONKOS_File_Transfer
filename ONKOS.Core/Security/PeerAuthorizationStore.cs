using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using ONKOS.Core.Logging;

namespace ONKOS.Core.Security
{
    public enum PeerTrustStatus
    {
        Pending = 0,
        Approved = 1,
        Rejected = 2
    }

    public enum PeerTrustState
    {
        Pending = 0,
        Approved = 1,
        Authorized = 1,
        Rejected = 2
    }

    public sealed class AuthorizedPeerRecord
    {
        public string FingerprintSha256 { get; set; }
        public string DisplayName { get; set; }
        public string Area { get; set; }
        public string LastIp { get; set; }
        public string MachineName { get; set; }
        public PeerTrustStatus Status { get; set; }
        public DateTime FirstSeenUtc { get; set; }
        public DateTime LastSeenUtc { get; set; }
        public DateTime UpdatedUtc { get; set; }
        public string UpdatedBy { get; set; }
    }

    public sealed class KnownTargetRecord
    {
        public string TargetKey { get; set; }
        public string FingerprintSha256 { get; set; }
        public string DisplayName { get; set; }
        public string LastIp { get; set; }
        public DateTime FirstSeenUtc { get; set; }
        public DateTime LastVerifiedUtc { get; set; }
    }

    public static class PeerAuthorizationStore
    {
        private const string PeerAuthMutexName = @"Global\ONKOS_PeerAuthorization_Lock";
        private static readonly object SyncRoot = new object();

        public static string AuthorizedPeersPath =>
            Path.Combine(DeviceIdentityStore.SecurityDirectory, "equipos_autorizados.dat");

        // Outgoing trust pins belong to the interactive user, not the machine-wide
        // security directory used by the Windows service and its private certificate.
        public static string KnownTargetsDirectory =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ONKOS", "security");

        public static string KnownTargetsPath =>
            Path.Combine(KnownTargetsDirectory, "destinos_conocidos.dat");

        private static string LegacyKnownTargetsPath =>
            Path.Combine(DeviceIdentityStore.SecurityDirectory, "destinos_conocidos.dat");


        private static IDisposable AcquireSharedMutex()
        {
            var security = new MutexSecurity();
            var users = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);
            security.AddAccessRule(new MutexAccessRule(users, MutexRights.FullControl, AccessControlType.Allow));

            bool createdNew;
            Mutex mutex;
            try
            {
                mutex = new Mutex(false, PeerAuthMutexName, out createdNew, security);
            }
            catch (UnauthorizedAccessException)
            {
                mutex = Mutex.OpenExisting(PeerAuthMutexName, MutexRights.Synchronize | MutexRights.Modify);
            }

            bool acquired = false;
            try
            {
                try { acquired = mutex.WaitOne(TimeSpan.FromSeconds(10)); }
                catch (AbandonedMutexException) { acquired = true; }

                if (!acquired)
                    throw new TimeoutException("Tiempo de espera agotado al actualizar la autorización de equipos.");

                return new MutexLease(mutex);
            }
            catch
            {
                mutex.Dispose();
                throw;
            }
        }

        private sealed class MutexLease : IDisposable
        {
            private Mutex _mutex;
            public MutexLease(Mutex mutex) { _mutex = mutex; }
            public void Dispose()
            {
                Mutex mutex = Interlocked.Exchange(ref _mutex, null);
                if (mutex == null) return;
                try { mutex.ReleaseMutex(); }
                catch (ApplicationException) { }
                finally { mutex.Dispose(); }
            }
        }

        public static string NormalizeFingerprint(string fingerprint)
        {
            if (string.IsNullOrWhiteSpace(fingerprint))
                return string.Empty;

            return new string(fingerprint
                .Trim()
                .ToUpperInvariant()
                .Where(c => Uri.IsHexDigit(c))
                .ToArray());
        }

        public static string BuildTargetKey(string ipOrHost, string displayName)
        {
            string ip = (ipOrHost ?? string.Empty).Trim().ToLowerInvariant();
            if (!string.IsNullOrEmpty(ip))
                return ip;

            return (displayName ?? string.Empty).Trim().ToLowerInvariant();
        }

        public static List<AuthorizedPeerRecord> LoadAll()
        {
            lock (SyncRoot)
            using (AcquireSharedMutex())
            {
                return LoadAllUnlocked();
            }
        }

        public static List<AuthorizedPeerRecord> GetPendingRequests()
        {
            return LoadAll().Where(r => r != null && r.Status == PeerTrustStatus.Pending).ToList();
        }

        public static bool IsValidSha256Fingerprint(string fingerprint)
        {
            string normalized = NormalizeFingerprint(fingerprint);
            if (normalized.Length != 64)
                return false;

            for (int i = 0; i < normalized.Length; i++)
            {
                char c = normalized[i];
                if (!((c >= '0' && c <= '9') || (c >= 'A' && c <= 'F')))
                    return false;
            }
            return true;
        }

        public static PeerTrustState ToTrustState(PeerTrustStatus? status)
        {
            if (!status.HasValue || status.Value == PeerTrustStatus.Pending)
                return PeerTrustState.Pending;
            return status.Value == PeerTrustStatus.Approved
                ? PeerTrustState.Approved
                : PeerTrustState.Rejected;
        }

        public static PeerTrustStatus ResolveAutomaticTrustStatus(bool blocked, PeerTrustStatus? existingStatus)
        {
            if (blocked || existingStatus == PeerTrustStatus.Rejected)
                return PeerTrustStatus.Rejected;

            return PeerTrustStatus.Approved;
        }

        public static bool IsApproved(string fingerprint)
        {
            return GetTrustState(fingerprint) == PeerTrustState.Approved;
        }

        public static PeerTrustState GetTrustState(string fingerprint)
        {
            string norm = NormalizeFingerprint(fingerprint);
            if (!IsValidSha256Fingerprint(norm))
                return PeerTrustState.Rejected;

            lock (SyncRoot)
            using (AcquireSharedMutex())
            {
                AuthorizedPeerRecord found = LoadAllUnlocked()
                    .FirstOrDefault(r => string.Equals(r.FingerprintSha256, norm, StringComparison.OrdinalIgnoreCase));
                return ToTrustState(found == null ? (PeerTrustStatus?)null : found.Status);
            }
        }

        public static PeerTrustState RegisterOrTouchPending(
            string fingerprint,
            string displayName,
            string area,
            string ipAddress,
            string machineName)
        {
            PeerTrustStatus st = RecordOrGetIncomingStatus(fingerprint, displayName, area, ipAddress, machineName);
            return ToTrustState(st);
        }

        public static PeerTrustStatus RecordOrGetIncomingStatus(
            string fingerprint,
            string displayName,
            string area,
            string ipAddress,
            string machineName)
        {
            string norm = NormalizeFingerprint(fingerprint);
            if (!IsValidSha256Fingerprint(norm))
                return PeerTrustStatus.Rejected;

            lock (SyncRoot)
            using (AcquireSharedMutex())
            {
                List<AuthorizedPeerRecord> list = LoadAllUnlocked();
                DateTime now = DateTime.UtcNow;

                AuthorizedPeerRecord existing = list.FirstOrDefault(r =>
                    string.Equals(r.FingerprintSha256, norm, StringComparison.OrdinalIgnoreCase));

                if (existing != null)
                {
                    if (!string.IsNullOrWhiteSpace(displayName)) existing.DisplayName = displayName.Trim();
                    if (!string.IsNullOrWhiteSpace(area)) existing.Area = area.Trim();
                    if (!string.IsNullOrWhiteSpace(ipAddress)) existing.LastIp = ipAddress.Trim();
                    if (!string.IsNullOrWhiteSpace(machineName)) existing.MachineName = machineName.Trim();
                    existing.LastSeenUtc = now;

                    // Clinic deployment policy: valid ONKOS TLS identities are trusted on first
                    // contact. An explicit rejection remains in force until an administrator
                    // removes the rejection through the protected service-side policy.
                    PeerTrustStatus automaticStatus = ResolveAutomaticTrustStatus(false, existing.Status);
                    if (automaticStatus == PeerTrustStatus.Approved)
                    {
                        existing.Status = automaticStatus;
                        existing.UpdatedUtc = now;
                        existing.UpdatedBy = "AutoConfianza ONKOS";
                    }

                    SaveAllUnlocked(list);
                    return existing.Status;
                }

                var created = new AuthorizedPeerRecord
                {
                    FingerprintSha256 = norm,
                    DisplayName = string.IsNullOrWhiteSpace(displayName) ? (ipAddress ?? "Equipo") : displayName.Trim(),
                    Area = (area ?? string.Empty).Trim(),
                    LastIp = (ipAddress ?? string.Empty).Trim(),
                    MachineName = (machineName ?? string.Empty).Trim(),
                    Status = ResolveAutomaticTrustStatus(false, null),
                    FirstSeenUtc = now,
                    LastSeenUtc = now,
                    UpdatedUtc = now,
                    UpdatedBy = "AutoConfianza ONKOS"
                };

                list.Add(created);
                SaveAllUnlocked(list);
                return PeerTrustStatus.Pending;
            }
        }

        public static void SetPeerStatus(string fingerprint, PeerTrustStatus status, string actorName)
        {
            string norm = NormalizeFingerprint(fingerprint);
            if (string.IsNullOrEmpty(norm))
                return;

            lock (SyncRoot)
            using (AcquireSharedMutex())
            {
                List<AuthorizedPeerRecord> list = LoadAllUnlocked();
                DateTime now = DateTime.UtcNow;
                AuthorizedPeerRecord existing = list.FirstOrDefault(r =>
                    string.Equals(r.FingerprintSha256, norm, StringComparison.OrdinalIgnoreCase));

                if (existing == null)
                {
                    existing = new AuthorizedPeerRecord
                    {
                        FingerprintSha256 = norm,
                        DisplayName = norm.Substring(0, Math.Min(12, norm.Length)),
                        FirstSeenUtc = now,
                        LastSeenUtc = now
                    };
                    list.Add(existing);
                }

                existing.Status = status;
                existing.UpdatedUtc = now;
                existing.UpdatedBy = string.IsNullOrWhiteSpace(actorName) ? Environment.UserName : actorName.Trim();

                SaveAllUnlocked(list);
            }
        }

        public static bool VerifyOrTrustOutgoingTarget(
            string targetIpOrHost,
            string displayName,
            string remoteFingerprint,
            out string warningMessage)
        {
            warningMessage = string.Empty;
            string normFp = NormalizeFingerprint(remoteFingerprint);
            if (!IsValidSha256Fingerprint(normFp))
            {
                warningMessage = "El equipo destino no presentó una huella SHA-256 válida.";
                return false;
            }

            string key = BuildTargetKey(targetIpOrHost, displayName);
            if (string.IsNullOrEmpty(key))
                key = normFp;

            lock (SyncRoot)
            using (AcquireSharedMutex())
            {
                try
                {
                    List<KnownTargetRecord> targets = LoadKnownTargetsUnlocked();
                    DateTime now = DateTime.UtcNow;

                    KnownTargetRecord known = targets.FirstOrDefault(t =>
                        string.Equals(t.TargetKey, key, StringComparison.OrdinalIgnoreCase));

                    if (known == null)
                    {
                        // Trust on first use: pin the first certificate observed for this target.
                        targets.Add(new KnownTargetRecord
                        {
                            TargetKey = key,
                            FingerprintSha256 = normFp,
                            DisplayName = (displayName ?? targetIpOrHost ?? string.Empty).Trim(),
                            LastIp = (targetIpOrHost ?? string.Empty).Trim(),
                            FirstSeenUtc = now,
                            LastVerifiedUtc = now
                        });
                    }
                    else
                    {
                        if (!string.Equals(known.FingerprintSha256, normFp, StringComparison.OrdinalIgnoreCase))
                        {
                            warningMessage = "La huella de seguridad del equipo cambió. Se bloqueó la conexión para evitar suplantación. Verifica el equipo antes de restablecer su confianza.";
                            FileLogger.Instance.Error("Security.Auth", $"Cambio de huella detectado para {key}. Se rechazó la conexión.");
                            return false;
                        }

                        known.LastVerifiedUtc = now;
                        if (!string.IsNullOrWhiteSpace(displayName))
                            known.DisplayName = displayName.Trim();
                        if (!string.IsNullOrWhiteSpace(targetIpOrHost))
                            known.LastIp = targetIpOrHost.Trim();
                    }

                    SaveKnownTargetsUnlocked(targets);
                    return true;
                }
                catch (Exception ex)
                {
                    warningMessage = "No se pudo guardar/verificar la huella del equipo destino: " + ex.Message;
                    FileLogger.Instance.Error("Security.Auth", warningMessage, ex);
                    return false;
                }
            }
        }

        private static void WriteAtomicFile(string targetPath, byte[] bytes)
        {
            string targetDirectory = Path.GetDirectoryName(targetPath);
            if (string.IsNullOrWhiteSpace(targetDirectory))
                throw new InvalidOperationException("La ruta de almacenamiento no tiene una carpeta válida.");

            Directory.CreateDirectory(targetDirectory);
            string tmpPath = targetPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllBytes(tmpPath, bytes ?? Array.Empty<byte>());

            try
            {
                if (File.Exists(targetPath))
                    File.Replace(tmpPath, targetPath, null, ignoreMetadataErrors: true);
                else
                    File.Move(tmpPath, targetPath);
            }
            finally
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); }
                catch { }
            }
        }

        private static List<AuthorizedPeerRecord> LoadAllUnlocked()
        {
            var result = new List<AuthorizedPeerRecord>();
            try
            {
                if (!File.Exists(AuthorizedPeersPath))
                    return result;

                byte[] raw = File.ReadAllBytes(AuthorizedPeersPath);
                byte[] plain = UnprotectPayload(raw);
                if (plain == null || plain.Length == 0)
                    return result;

                string text = Encoding.UTF8.GetString(plain);
                using (var sr = new StringReader(text))
                {
                    string line;
                    while ((line = sr.ReadLine()) != null)
                    {
                        if (string.IsNullOrWhiteSpace(line))
                            continue;

                        string[] parts = line.Split('\t');
                        if (parts.Length < 4)
                            continue;

                        string fp = NormalizeFingerprint(parts[0]);
                        if (string.IsNullOrEmpty(fp))
                            continue;

                        PeerTrustStatus st;
                        if (!Enum.TryParse(parts[1], out st) || !Enum.IsDefined(typeof(PeerTrustStatus), st))
                            st = PeerTrustStatus.Pending;

                        string updatedBy = parts.Length > 7 ? UnescapeField(parts[7]) : string.Empty;
                        // Migrate records auto-approved by the previous implementation to Pending.
                        // The old code marked every first-seen device as AutoAceptar without administrator action.
                        if (st == PeerTrustStatus.Approved &&
                            string.Equals(updatedBy, "AutoAceptar", StringComparison.OrdinalIgnoreCase))
                        {
                            st = PeerTrustStatus.Pending;
                            updatedBy = "Revisión requerida";
                        }

                        long firstTicks = 0L, lastTicks = 0L, updTicks = 0L;
                        long.TryParse(parts.Length > 4 ? parts[4] : "0", out firstTicks);
                        long.TryParse(parts.Length > 5 ? parts[5] : "0", out lastTicks);
                        long.TryParse(parts.Length > 6 ? parts[6] : "0", out updTicks);

                        result.Add(new AuthorizedPeerRecord
                        {
                            FingerprintSha256 = fp,
                            Status = st,
                            DisplayName = UnescapeField(parts[2]),
                            Area = UnescapeField(parts[3]),
                            FirstSeenUtc = firstTicks > 0L ? new DateTime(firstTicks, DateTimeKind.Utc) : DateTime.UtcNow,
                            LastSeenUtc = lastTicks > 0L ? new DateTime(lastTicks, DateTimeKind.Utc) : DateTime.UtcNow,
                            UpdatedUtc = updTicks > 0L ? new DateTime(updTicks, DateTimeKind.Utc) : DateTime.UtcNow,
                            UpdatedBy = updatedBy,
                            LastIp = parts.Length > 8 ? UnescapeField(parts[8]) : string.Empty,
                            MachineName = parts.Length > 9 ? UnescapeField(parts[9]) : string.Empty
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                FileLogger.Instance.Warn("Security.Auth", $"No se pudo leer lista de equipos autorizados ({ex.Message}).");
            }

            return result;
        }

        private static void SaveAllUnlocked(List<AuthorizedPeerRecord> records)
        {
            var sb = new StringBuilder();
            foreach (AuthorizedPeerRecord r in records)
            {
                if (r == null || string.IsNullOrWhiteSpace(r.FingerprintSha256))
                    continue;

                sb.Append(NormalizeFingerprint(r.FingerprintSha256)).Append('\t')
                  .Append((int)r.Status).Append('\t')
                  .Append(EscapeField(r.DisplayName)).Append('\t')
                  .Append(EscapeField(r.Area)).Append('\t')
                  .Append(r.FirstSeenUtc.Ticks).Append('\t')
                  .Append(r.LastSeenUtc.Ticks).Append('\t')
                  .Append(r.UpdatedUtc.Ticks).Append('\t')
                  .Append(EscapeField(r.UpdatedBy)).Append('\t')
                  .Append(EscapeField(r.LastIp)).Append('\t')
                  .Append(EscapeField(r.MachineName))
                  .AppendLine();
            }

            byte[] plain = Encoding.UTF8.GetBytes(sb.ToString());
            byte[] protectedBytes = ProtectPayload(plain);
            WriteAtomicFile(AuthorizedPeersPath, protectedBytes);
        }

        private static List<KnownTargetRecord> LoadKnownTargetsUnlocked()
        {
            var result = new List<KnownTargetRecord>();
            try
            {
                // Migrate the previous machine-wide file on first use so existing
                // destination pins remain enforced after upgrading this version.
                string sourcePath = File.Exists(KnownTargetsPath)
                    ? KnownTargetsPath
                    : LegacyKnownTargetsPath;

                if (!File.Exists(sourcePath))
                    return result;

                byte[] raw = File.ReadAllBytes(sourcePath);
                byte[] plain = UnprotectPayload(raw);
                if (plain == null || plain.Length == 0)
                    return result;

                string text = Encoding.UTF8.GetString(plain);
                using (var sr = new StringReader(text))
                {
                    string line;
                    while ((line = sr.ReadLine()) != null)
                    {
                        if (string.IsNullOrWhiteSpace(line))
                            continue;

                        string[] parts = line.Split('\t');
                        if (parts.Length < 2)
                            continue;

                        string key = (parts[0] ?? string.Empty).Trim();
                        string fp = NormalizeFingerprint(parts[1]);
                        if (string.IsNullOrEmpty(key) || !IsValidSha256Fingerprint(fp))
                            continue;

                        long firstTicks = 0L, verTicks = 0L;
                        long.TryParse(parts.Length > 4 ? parts[4] : "0", out firstTicks);
                        long.TryParse(parts.Length > 5 ? parts[5] : "0", out verTicks);

                        result.Add(new KnownTargetRecord
                        {
                            TargetKey = key,
                            FingerprintSha256 = fp,
                            DisplayName = parts.Length > 2 ? UnescapeField(parts[2]) : key,
                            LastIp = parts.Length > 3 ? UnescapeField(parts[3]) : string.Empty,
                            FirstSeenUtc = firstTicks > 0L ? new DateTime(firstTicks, DateTimeKind.Utc) : DateTime.UtcNow,
                            LastVerifiedUtc = verTicks > 0L ? new DateTime(verTicks, DateTimeKind.Utc) : DateTime.UtcNow
                        });
                    }
                }

                if (string.Equals(sourcePath, LegacyKnownTargetsPath, StringComparison.OrdinalIgnoreCase) &&
                    result.Count > 0)
                {
                    SaveKnownTargetsUnlocked(result);
                    FileLogger.Instance.Info("Security.Auth", "Se migraron las huellas de destinatarios al perfil del usuario.");
                }
            }
            catch (Exception ex)
            {
                FileLogger.Instance.Warn("Security.Auth", $"No se pudo leer destinos conocidos ({ex.Message}).");
            }

            return result;
        }

        private static void SaveKnownTargetsUnlocked(List<KnownTargetRecord> targets)
        {
            var sb = new StringBuilder();
            foreach (KnownTargetRecord t in targets)
            {
                if (t == null || string.IsNullOrWhiteSpace(t.TargetKey) || string.IsNullOrWhiteSpace(t.FingerprintSha256))
                    continue;

                sb.Append(t.TargetKey.Trim()).Append('\t')
                  .Append(NormalizeFingerprint(t.FingerprintSha256)).Append('\t')
                  .Append(EscapeField(t.DisplayName)).Append('\t')
                  .Append(EscapeField(t.LastIp)).Append('\t')
                  .Append(t.FirstSeenUtc.Ticks).Append('\t')
                  .Append(t.LastVerifiedUtc.Ticks)
                  .AppendLine();
            }

            byte[] plain = Encoding.UTF8.GetBytes(sb.ToString());
            byte[] protectedBytes = ProtectPayload(plain);
            WriteAtomicFile(KnownTargetsPath, protectedBytes);
        }

        private static byte[] ProtectPayload(byte[] plain)
        {
            if (plain == null || plain.Length == 0)
                return Array.Empty<byte>();

            // Never silently persist authorization data in plaintext if DPAPI fails.
            return ProtectedData.Protect(plain, null, DataProtectionScope.LocalMachine);
        }

        private static byte[] UnprotectPayload(byte[] raw)
        {
            if (raw == null || raw.Length == 0)
                return Array.Empty<byte>();

            try
            {
                return ProtectedData.Unprotect(raw, null, DataProtectionScope.LocalMachine);
            }
            catch
            {
                return raw;
            }
        }

        private static string EscapeField(string value)
        {
            return (value ?? string.Empty)
                .Replace(@"\", @"\\")
                .Replace("\t", " ")
                .Replace("\r", " ")
                .Replace("\n", " ");
        }

        private static string UnescapeField(string value)
        {
            return (value ?? string.Empty).Replace(@"\\", @"\");
        }
    }
}
