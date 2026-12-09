using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.ServiceProcess;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ONKOS.Core.Logging;
using ONKOS.Core.Notifications;
using ONKOS.Core.Protocol;
using ONKOS.Core.Security;
using ONKOS.Core.Storage;

namespace ONKOS.Service
{
    public sealed class TransferWindowsService : ServiceBase
    {
        private const int DefaultListenPort = 5050;
        private const int MaxConcurrentConnections = 32;
        private const int MaxConnectionsPerIp = 12;

        private static readonly object SenderFolderLock = new object();
        private static readonly ConcurrentDictionary<string, int> ActiveByIp =
            new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        private readonly TransferLimits _limits = new TransferLimits();
        private TcpListener _listener;
        private SemaphoreSlim _concurrencyGate;
        private CancellationTokenSource _cts;
        private bool _isStopping;

        public TransferWindowsService()
        {
            ServiceName = "ONKOSTransferService";
            CanStop = true;
            CanPauseAndContinue = false;
            AutoLog = true;
        }

        protected override void OnStart(string[] args)
        {
            try
            {
                PathAndAclHelper.EnsureSecureDirectories();
                DeviceIdentityStore.GetOrCreateCertificate();
                TransferHistoryStore.ApplyRetention();

                string inboxFolder;
                string inboxError;
                if (!AppSettingsStore.TryEnsureInboxReady(out inboxFolder, out inboxError))
                {
                    ServiceNotifier.WriteEvent(EventLogEntryType.Error, "Service.Start", inboxError);
                    throw new IOException(inboxError);
                }

                _isStopping = false;
                _concurrencyGate = new SemaphoreSlim(MaxConcurrentConnections, MaxConcurrentConnections);
                _cts = new CancellationTokenSource();
                _listener = new TcpListener(IPAddress.Any, DefaultListenPort);
                _listener.Start();

                _ = Task.Run(() => AcceptLoopAsync(_cts.Token));

                NotificationCenterStore.PublishGrouped(
                    NotificationCategory.ServiceStatus,
                    "service-start",
                    "Servicio ONKOS activo",
                    Environment.MachineName,
                    $"Escuchando en puerto {DefaultListenPort} (TLS 1.2).");

                ServiceNotifier.WriteEvent(
                    EventLogEntryType.Information,
                    "Service.Start",
                    $"ONKOSTransferService iniciado con TLS 1.2 en puerto {DefaultListenPort}. Carpeta: {inboxFolder}");
            }
            catch (Exception ex)
            {
                ServiceNotifier.WriteEvent(EventLogEntryType.Error, "Service.Start", "Error al iniciar ONKOSTransferService.", ex);
                throw;
            }
        }

        protected override void OnStop()
        {
            _isStopping = true;
            try
            {
                try { _cts?.Cancel(); }
                catch (ObjectDisposedException) { }

                try { _listener?.Stop(); }
                catch (SocketException ex) { FileLogger.Instance.Warn("Service.Stop", $"Error al detener TcpListener ({ex.Message})."); }

                NotificationCenterStore.PublishGrouped(
                    NotificationCategory.ServiceStatus,
                    "service-stop",
                    "Servicio ONKOS detenido",
                    Environment.MachineName,
                    "La recepción de archivos se ha detenido.");

                ServiceNotifier.WriteEvent(
                    EventLogEntryType.Information,
                    "Service.Stop",
                    "ONKOSTransferService detenido correctamente.");
            }
            catch (Exception ex)
            {
                FileLogger.Instance.Error("Service.Stop", "Error durante la detención del servicio.", ex);
            }
            finally
            {
                try { _cts?.Dispose(); }
                catch (ObjectDisposedException) { }
                try { _concurrencyGate?.Dispose(); }
                catch (ObjectDisposedException) { }
                _cts = null;
                _listener = null;
                _concurrencyGate = null;
            }
        }

        private async Task AcceptLoopAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested && !_isStopping)
            {
                try
                {
                    TcpClient client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
                    client.NoDelay = true;
                    // Always run the handler so a just-accepted socket is closed even if
                    // the service token is cancelled before the worker gets scheduled.
                    _ = Task.Run(() => HandleClientWithLimitsAsync(client, token));
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException ex)
                {
                    if (!_isStopping && !token.IsCancellationRequested)
                        FileLogger.Instance.Warn("Service.Accept", $"Error de socket aceptando conexión ({ex.Message}).");
                    break;
                }
                catch (Exception ex)
                {
                    if (!_isStopping && !token.IsCancellationRequested)
                        FileLogger.Instance.Error("Service.Accept", "Error inesperado en el bucle de recepción.", ex);
                }
            }
        }

        private async Task HandleClientWithLimitsAsync(TcpClient client, CancellationToken token)
        {
            string remoteIp = "IP_desconocida";
            try
            {
                var remoteEp = client.Client.RemoteEndPoint as IPEndPoint;
                if (remoteEp != null && remoteEp.Address != null)
                    remoteIp = remoteEp.Address.ToString();
            }
            catch (SocketException)
            {
            }

            int currentIpCount = ActiveByIp.AddOrUpdate(remoteIp, 1, (k, v) => v + 1);
            if (currentIpCount > MaxConnectionsPerIp)
            {
                DecrementIpCount(remoteIp);
                FileLogger.Instance.Warn("Service.Security", $"Límite de conexiones simultáneas excedido para IP {remoteIp}.");
                client.Close();
                return;
            }

            bool enteredGate = false;
            try
            {
                await _concurrencyGate.WaitAsync(token).ConfigureAwait(false);
                enteredGate = true;
                await ProcessAuthenticatedClientAsync(client, remoteIp, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                client.Close();
            }
            catch (ObjectDisposedException)
            {
                client.Close();
            }
            catch (Exception ex)
            {
                FileLogger.Instance.Warn("Service.Connection", $"Error controlado atendiendo conexión desde {remoteIp} ({ex.GetType().Name}: {ex.Message}).");
                client.Close();
            }
            finally
            {
                DecrementIpCount(remoteIp);
                if (enteredGate)
                {
                    try { _concurrencyGate?.Release(); }
                    catch (ObjectDisposedException) { }
                }
            }
        }

        private static void DecrementIpCount(string ip)
        {
            ActiveByIp.AddOrUpdate(ip, 0, (k, v) => Math.Max(0, v - 1));
        }

        private async Task ProcessAuthenticatedClientAsync(TcpClient client, string remoteIp, CancellationToken token)
        {
            string partPath = null;
            string senderFolder = null;
            string diagnosticStage = "Inicio de conexión";
            string senderFingerprint = "SIN_HUELLA_" + remoteIp;
            string senderLabel = remoteIp;
            var receivedItemNames = new System.Collections.Generic.List<string>();
            string itemName = "Elemento recibido";
            long recordedSize = 0L;
            bool transferStarted = false;
            int ioTimeout = _limits.IoTimeoutMs > 0 ? _limits.IoTimeoutMs : 60000;

            try
            {
                diagnosticStage = "Obtener flujo TCP";
                using (client)
                using (NetworkStream rawStream = client.GetStream())
                using (SslStream sslStream = await SecureTransferProtocol.AuthenticateServerAsync(rawStream, token).ConfigureAwait(false))
                using (var reader = new BinaryReader(sslStream, Encoding.UTF8, true))
                using (var writer = new BinaryWriter(sslStream, Encoding.UTF8, true))
                {
                    sslStream.ReadTimeout = ioTimeout;
                    sslStream.WriteTimeout = ioTimeout;

                    diagnosticStage = "Validar huella del certificado remoto";
                    senderFingerprint = SecureTransferProtocol.GetRemoteFingerprintSha256(sslStream);
                    if (string.IsNullOrWhiteSpace(senderFingerprint))
                        senderFingerprint = "SIN_HUELLA_" + remoteIp;

                    string senderName;
                    string senderArea;
                    string machineName;
                    int itemCount;
                    diagnosticStage = "Leer cabecera del protocolo";
                    SecureTransferProtocol.ReadAndValidateHeader(
                        reader,
                        out senderName,
                        out senderArea,
                        out machineName,
                        out itemCount,
                        _limits);

                    senderLabel = string.IsNullOrWhiteSpace(senderArea)
                        ? $"{senderName} ({remoteIp})"
                        : $"{senderName} — {senderArea} ({remoteIp})";

                    diagnosticStage = "Consultar autorización del equipo";
                    string blockedReason;
                    bool blocked = ReceiverPolicyStore.IsBlocked(senderFingerprint, remoteIp, out blockedReason);
                    PeerTrustStatus trustStatus = blocked
                        ? PeerTrustStatus.Rejected
                        : PeerAuthorizationStore.RecordOrGetIncomingStatus(
                            senderFingerprint,
                            senderName,
                            senderArea,
                            remoteIp,
                            machineName);

                    ReceiverPolicy receiverPolicy = ReceiverPolicyStore.Load();
                    bool incomingAllowed = !blocked &&
                        trustStatus == PeerTrustStatus.Approved &&
                        receiverPolicy.AutoAcceptAuthorized;

                    string incomingBlockReason = blocked
                        ? blockedReason
                        : (trustStatus == PeerTrustStatus.Rejected
                            ? "Este equipo está bloqueado en el receptor."
                            : (trustStatus == PeerTrustStatus.Pending
                                ? "El equipo está pendiente de aprobación. Solicita al administrador que lo autorice en Actividad > Equipos."
                                : "La aceptación automática de equipos autorizados está desactivada en el receptor."));

                    if (!incomingAllowed)
                    {
                        NotificationCenterStore.PublishGrouped(
                            trustStatus == PeerTrustStatus.Pending
                                ? NotificationCategory.AuthorizationRequest
                                : NotificationCategory.SecurityChange,
                            "peer-pending-" + senderFingerprint,
                            trustStatus == PeerTrustStatus.Pending ? "Solicitud de autorización" : "Conexión de equipo bloqueada",
                            senderLabel,
                            incomingBlockReason);
                    }

                    string inboxFolder;
                    string inboxError;
                    if (!AppSettingsStore.TryEnsureInboxReady(out inboxFolder, out inboxError))
                        throw new IOException(inboxError);

                    long accumulatedBatchBytes = 0L;
                    byte[] buffer = new byte[262144];

                    for (int i = 0; i < itemCount; i++)
                    {
                        token.ThrowIfCancellationRequested();

                        diagnosticStage = "Leer manifiesto del elemento " + (i + 1) + " de " + itemCount;
                        ManifestItem manifest = SecureTransferProtocol.ReadAndValidateManifestItem(reader, _limits, accumulatedBatchBytes);
                        accumulatedBatchBytes += manifest.SizeBytes;

                        if (!incomingAllowed)
                        {
                            writer.Write("ERR_AUTH");
                            writer.Write(incomingBlockReason);
                            writer.Flush();
                            throw new UnauthorizedAccessException(incomingBlockReason);
                        }

                        if (senderFolder == null)
                            senderFolder = GetSenderFolder(senderName, remoteIp, inboxFolder);

                        itemName = manifest.RelativePath;
                        transferStarted = true;
                        recordedSize = manifest.SizeBytes;

                        string spaceReason;
                        if (!PathAndAclHelper.HasEnoughFreeSpace(inboxFolder, manifest.SizeBytes, out spaceReason))
                        {
                            writer.Write("ERR_SPACE");
                            writer.Write(spaceReason);
                            writer.Flush();
                            throw new IOException(spaceReason);
                        }

                        writer.Write("OK");
                        writer.Flush();

                        string desiredDest = SecureTransferProtocol.ResolveSafeDestinationPath(senderFolder, manifest.RelativePath);
                        string finalDest = SecureTransferProtocol.GetNonOverwritingPath(desiredDest);
                        string destParent = Path.GetDirectoryName(finalDest);
                        if (!string.IsNullOrEmpty(destParent))
                            Directory.CreateDirectory(destParent);

                        if (manifest.IsDirectory)
                        {
                            Directory.CreateDirectory(finalDest);
                            writer.Write("DONE");
                            writer.Flush();

                            string receivedDirectoryName = Path.GetFileName(finalDest);
                            TransferHistoryStore.AppendEntry(
                                "RECIBIDO",
                                receivedDirectoryName,
                                0L,
                                senderLabel,
                                "Completado",
                                finalDest,
                                string.Empty,
                                $"Huella: {senderFingerprint}");
                            receivedItemNames.Add(receivedDirectoryName);
                            continue;
                        }

                        partPath = finalDest + "." + Guid.NewGuid().ToString("N").Substring(0, 6) + ".part";
                        string computedSha256;

                        diagnosticStage = "Crear archivo temporal de recepción";
                        using (var output = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 262144, useAsync: true))
                        using (var sha = SHA256.Create())
                        {
                            long received = 0L;

                            while (received < manifest.SizeBytes)
                            {
                                token.ThrowIfCancellationRequested();
                                int chunkSize = (int)Math.Min(buffer.Length, manifest.SizeBytes - received);
                                int read = await sslStream.ReadAsync(buffer, 0, chunkSize, token).ConfigureAwait(false);
                                if (read <= 0)
                                    throw new EndOfStreamException("Conexión cerrada antes de completar el archivo.");

                                await output.WriteAsync(buffer, 0, read, token).ConfigureAwait(false);
                                sha.TransformBlock(buffer, 0, read, null, 0);
                                received += read;
                            }

                            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                            await output.FlushAsync(token).ConfigureAwait(false);
                            byte[] hashBytes = sha.Hash ?? Array.Empty<byte>();
                            computedSha256 = BitConverter.ToString(hashBytes).Replace("-", string.Empty).ToLowerInvariant();
                        }

                        if (!string.IsNullOrWhiteSpace(manifest.Sha256Hex) &&
                            !string.Equals(computedSha256, manifest.Sha256Hex, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException($"Fallo de integridad SHA-256 en '{itemName}'.");

                        bool isFolderPackage = string.Equals(Path.GetExtension(desiredDest), ".onkosfolder", StringComparison.OrdinalIgnoreCase);
                        if (isFolderPackage)
                        {
                            long expandedBytes = SecureTransferProtocol.ValidateArchiveSafety(partPath, manifest.SizeBytes, _limits);
                            string extractionSpaceReason;
                            if (!PathAndAclHelper.HasEnoughFreeSpace(senderFolder, expandedBytes, out extractionSpaceReason))
                                throw new IOException("No hay espacio suficiente para extraer la carpeta: " + extractionSpaceReason);
                        }

                        diagnosticStage = "Finalizar archivo recibido y moverlo a destino";
                        finalDest = SecureTransferProtocol.GetNonOverwritingPath(desiredDest);
                        File.Move(partPath, finalDest);
                        partPath = null;

                        string recordedName = Path.GetFileName(finalDest);
                        long recordedItemSize = manifest.SizeBytes;
                        string recordedPath = finalDest;

                        if (isFolderPackage)
                            recordedPath = ExtractSafeFolder(finalDest, senderFolder, out recordedName, out recordedItemSize);

                        writer.Write("DONE");
                        writer.Flush();

                        TransferHistoryStore.AppendEntry(
                            "RECIBIDO",
                            recordedName,
                            recordedItemSize,
                            senderLabel,
                            "Completado",
                            recordedPath,
                            computedSha256,
                            $"Huella: {senderFingerprint}");

                        receivedItemNames.Add(recordedName);

                        ServiceNotifier.WriteEvent(
                            EventLogEntryType.Information,
                            "Service.Receive",
                            $"Recibido '{recordedName}' ({recordedItemSize} bytes) desde {senderLabel}. Ruta: {recordedPath}. SHA-256: {computedSha256}");
                    }

                }
            }
            catch (AuthenticationException authEx)
            {
                CleanupPartialFile(partPath);
                if (receivedItemNames.Count == 0)
                    CleanupEmptySenderFolder(senderFolder);
                FileLogger.Instance.Error(
                    "Service.TLS",
                    $"Fallo de autenticación TLS desde {remoteIp}. SO={Environment.OSVersion.Version}; .NET={Environment.Version}; TLS solicitado=1.2.",
                    authEx);
            }
            catch (Exception ex)
            {
                FileLogger.Instance.Error("Service.Receive", $"Fallo en etapa '{diagnosticStage}' desde {remoteIp}; huella={senderFingerprint}; elemento='{itemName}'. Detalle completo: {ex}", ex);
                CleanupPartialFile(partPath);
                if (receivedItemNames.Count == 0)
                    CleanupEmptySenderFolder(senderFolder);
                if (transferStarted)
                {
                    TransferHistoryStore.AppendEntry(
                        "RECIBIDO",
                        itemName,
                        recordedSize,
                        remoteIp,
                        "Error",
                        string.Empty,
                        string.Empty,
                        ex.Message);

                    NotificationCenterStore.PublishGrouped(
                        NotificationCategory.Error,
                        "err-" + remoteIp,
                        "Error al recibir archivo",
                        remoteIp,
                        $"{itemName}: {ex.Message}");

                    ServiceNotifier.WriteEvent(
                        EventLogEntryType.Error,
                        "Service.Receive",
                        $"Error en recepción desde {remoteIp} ('{itemName}'): {ex.Message}",
                        ex);
                }
                else
                {
                    FileLogger.Instance.Warn("Service.Receive", $"Conexión rechazada o fallida desde {remoteIp} en etapa '{diagnosticStage}'; huella={senderFingerprint}; {ex.GetType().FullName}: {ex.Message}");
                }
            }
            finally
            {
                // Publish a single receipt notification for the whole batch, even if
                // a later item fails after earlier files have already been saved.
                if (receivedItemNames.Count > 0 && !string.IsNullOrWhiteSpace(senderFolder))
                {
                    try
                    {
                        string namesSummary = string.Join(", ", receivedItemNames.Take(5));
                        if (receivedItemNames.Count > 5)
                            namesSummary += $" y {receivedItemNames.Count - 5} más";

                        string notificationTitle = receivedItemNames.Count == 1
                            ? "Archivo recibido"
                            : $"{receivedItemNames.Count} archivos recibidos";

                        NotificationCenterStore.PublishGrouped(
                            NotificationCategory.Received,
                            "recv-" + senderFingerprint + "-" + Guid.NewGuid().ToString("N"),
                            notificationTitle,
                            senderLabel,
                            namesSummary,
                            senderFolder);
                    }
                    catch (Exception notificationEx)
                    {
                        FileLogger.Instance.Warn("Service.Notification", "No se pudo publicar la notificación de recepción: " + notificationEx.Message);
                    }
                }
            }
        }

        private string ExtractSafeFolder(string archivePath, string senderFolder, out string cleanFolderName, out long totalBytes)
        {
            string baseName = Path.GetFileNameWithoutExtension(archivePath);
            int sep = baseName.LastIndexOf('_');
            Guid id;
            if (sep > 0 && Guid.TryParse(baseName.Substring(sep + 1), out id))
                baseName = baseName.Substring(0, sep);

            cleanFolderName = string.IsNullOrWhiteSpace(baseName)
                ? "Carpeta_" + DateTime.Now.ToString("yyyyMMdd_HHmmss")
                : baseName;

            string extractRoot = SecureTransferProtocol.GetNonOverwritingPath(Path.Combine(senderFolder, cleanFolderName));
            long sum = 0L;
            Directory.CreateDirectory(extractRoot);

            try
            {
                using (ZipArchive archive = ZipFile.OpenRead(archivePath))
                {
                    foreach (ZipArchiveEntry entry in archive.Entries)
                    {
                        string safeRel = SecureTransferProtocol.NormalizeAndValidateRelativePath(entry.FullName.TrimEnd('/'), _limits);
                        string targetPath = SecureTransferProtocol.ResolveSafeDestinationPath(extractRoot, safeRel);

                        if (entry.FullName.EndsWith("/", StringComparison.Ordinal))
                        {
                            Directory.CreateDirectory(targetPath);
                        }
                        else
                        {
                            string parent = Path.GetDirectoryName(targetPath);
                            if (!string.IsNullOrEmpty(parent))
                                Directory.CreateDirectory(parent);

                            entry.ExtractToFile(targetPath, overwrite: false);
                            try { sum += new FileInfo(targetPath).Length; }
                            catch (IOException) { }
                        }
                    }
                }

                try { File.Delete(archivePath); }
                catch (IOException ex) { FileLogger.Instance.Warn("Service.Receive", $"No se pudo eliminar paquete .onkosfolder ({ex.Message})."); }

                totalBytes = sum;
                return extractRoot;
            }
            catch
            {
                // Never leave a half-extracted folder after a failed archive operation.
                try { if (Directory.Exists(extractRoot)) Directory.Delete(extractRoot, recursive: true); }
                catch (Exception cleanupEx)
                {
                    FileLogger.Instance.Warn("Service.Receive", $"No se pudo limpiar extracción incompleta ({cleanupEx.Message}).");
                }
                throw;
            }
        }

        private static void CleanupEmptySenderFolder(string senderFolder)
        {
            if (string.IsNullOrWhiteSpace(senderFolder))
                return;

            try
            {
                if (Directory.Exists(senderFolder) && !Directory.EnumerateFileSystemEntries(senderFolder).Any())
                    Directory.Delete(senderFolder, recursive: false);

                string dayFolder = Path.GetDirectoryName(senderFolder);
                if (!string.IsNullOrWhiteSpace(dayFolder) &&
                    Directory.Exists(dayFolder) &&
                    !Directory.EnumerateFileSystemEntries(dayFolder).Any())
                    Directory.Delete(dayFolder, recursive: false);
            }
            catch (Exception ex)
            {
                FileLogger.Instance.Warn("Service.Receive", "No se pudo limpiar una carpeta vacía de recepción: " + ex.Message);
            }
        }

        private static string GetSenderFolder(string senderName, string remoteIp, string rootFolder)
        {
            string folderName = SanitizeSenderFolderName(senderName);
            if (string.IsNullOrWhiteSpace(folderName))
                folderName = string.IsNullOrWhiteSpace(remoteIp)
                    ? "Remitente_desconocido"
                    : "Remitente_" + remoteIp.Replace(':', '_').Replace('.', '_');

            // The date directory is created only when an authorized sender has
            // presented a valid item manifest, never merely because the service starts.
            string dayFolder = Path.Combine(rootFolder, DateTime.Now.ToString("yyyy-MM-dd"));
            string target = Path.Combine(dayFolder, folderName);

            lock (SenderFolderLock)
            {
                Directory.CreateDirectory(target);
                return target;
            }
        }

        private static string SanitizeSenderFolderName(string senderName)
        {
            if (string.IsNullOrWhiteSpace(senderName))
                return string.Empty;

            string clean = senderName.Trim();
            foreach (char invalid in Path.GetInvalidFileNameChars())
                clean = clean.Replace(invalid, '_');

            foreach (char control in clean)
            {
                if (char.IsControl(control))
                    clean = clean.Replace(control, '_');
            }

            clean = clean.Trim().TrimEnd('.', ' ');
            if (clean.Length > 80)
                clean = clean.Substring(0, 80).TrimEnd('.', ' ');

            string stem = clean.Split('.')[0];
            string[] reserved = { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" };
            if (Array.Exists(reserved, value => string.Equals(value, stem, StringComparison.OrdinalIgnoreCase)))
                clean = "_" + clean;

            return clean;
        }

        private static void CleanupPartialFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return;

            try { File.Delete(path); }
            catch (IOException ex) { FileLogger.Instance.Warn("Service.Receive", $"No se pudo borrar parcial '{path}' ({ex.Message})."); }
        }
    }
}
