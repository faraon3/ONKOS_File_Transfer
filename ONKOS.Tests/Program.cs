using System;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Threading;
using ONKOS.Core.Discovery;
using ONKOS.Core.Logging;
using ONKOS.Core.Models;
using ONKOS.Core.Notifications;
using ONKOS.Core.Protocol;
using ONKOS.Core.Security;
using ONKOS.Core.Storage;
using ONKOS.Core.Transfers;

namespace ONKOS.Tests
{
    internal static class Program
    {
        private static int Main()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "ONKOS_Phase8A_Tests_" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(tempDir);

                // 1. Validación de ruta segura y bloqueo de traversal
                var limits = new TransferLimits();
                string safeRel = SecureTransferProtocol.NormalizeAndValidateRelativePath("carpeta/informe.pdf", limits);
                if (safeRel != Path.Combine("carpeta", "informe.pdf"))
                    throw new InvalidOperationException("Falló la normalización de ruta relativa válida.");

                bool blockedTraversal = false;
                try
                {
                    SecureTransferProtocol.NormalizeAndValidateRelativePath("../secreto.txt", limits);
                }
                catch (InvalidDataException)
                {
                    blockedTraversal = true;
                }
                if (!blockedTraversal)
                    throw new InvalidOperationException("No se bloqueó una ruta relativa con '..'.");

                // 2. Hash SHA-256 de archivo
                string sampleFile = Path.Combine(tempDir, "muestra.txt");
                File.WriteAllText(sampleFile, "ONKOS-V2-INTEGRITY", Encoding.UTF8);
                string sha = SecureTransferProtocol.ComputeFileSha256Hex(sampleFile);
                if (string.IsNullOrWhiteSpace(sha) || sha.Length != 64)
                    throw new InvalidOperationException("Falló el cálculo de SHA-256.");

                // 3. Cálculo de broadcast de subred (/23) y normalización de huella
                IPAddress bcast = LanDiscoveryService.ComputeBroadcast(
                    IPAddress.Parse("192.168.10.25"),
                    IPAddress.Parse("255.255.254.0"));
                if (bcast.ToString() != "192.168.11.255")
                    throw new InvalidOperationException("Falló el cálculo de broadcast /23.");

                string fpUpper = PeerAuthorizationStore.NormalizeFingerprint("AA:BB:CC:DD");
                string fpLower = PeerAuthorizationStore.NormalizeFingerprint("aa:bb:cc:dd");
                if (string.IsNullOrWhiteSpace(fpUpper) ||
                    !string.Equals(fpUpper, fpLower, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("Falló la normalización de huella SHA-256.");
                }

                // 3a. Los paquetes de carpeta reportan el tamaño expandido y bloquean ZIP traversal.
                string sourceFolder = Path.Combine(tempDir, "CarpetaPrueba");
                Directory.CreateDirectory(sourceFolder);
                string nestedFolder = Path.Combine(sourceFolder, "Subcarpeta");
                Directory.CreateDirectory(nestedFolder);
                string nestedFile = Path.Combine(nestedFolder, "contenido.txt");
                File.WriteAllText(nestedFile, "contenido de prueba", Encoding.UTF8);
                string safeZip = Path.Combine(tempDir, "CarpetaPrueba.zip");
                ZipFile.CreateFromDirectory(sourceFolder, safeZip, CompressionLevel.Fastest, includeBaseDirectory: false);
                long expandedSize = SecureTransferProtocol.ValidateArchiveSafety(safeZip, new FileInfo(safeZip).Length, limits);
                if (expandedSize != new FileInfo(nestedFile).Length)
                    throw new InvalidOperationException("Falló el cálculo del tamaño expandido del paquete de carpeta.");

                string unsafeZip = Path.Combine(tempDir, "unsafe.zip");
                using (ZipArchive archive = ZipFile.Open(unsafeZip, ZipArchiveMode.Create))
                using (Stream entry = archive.CreateEntry("../escape.txt").Open())
                {
                    byte[] payload = Encoding.UTF8.GetBytes("no debe extraerse");
                    entry.Write(payload, 0, payload.Length);
                }
                bool zipTraversalRejected = false;
                try
                {
                    SecureTransferProtocol.ValidateArchiveSafety(unsafeZip, new FileInfo(unsafeZip).Length, limits);
                }
                catch (InvalidDataException) { zipTraversalRejected = true; }
                if (!zipTraversalRejected)
                    throw new InvalidOperationException("No se bloqueó una ruta traversal dentro del ZIP.");

                // 3b. Las huellas de destinos salientes se guardan en el perfil del usuario,
                // no en la carpeta de seguridad de ProgramData protegida contra escritura.
                string expectedKnownTargetsRoot = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ONKOS");
                if (!PeerAuthorizationStore.KnownTargetsPath.StartsWith(
                    expectedKnownTargetsRoot + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Las huellas de destinatarios no están en el perfil local del usuario.");

                if (string.Equals(PeerAuthorizationStore.KnownTargetsPath,
                    Path.Combine(DeviceIdentityStore.SecurityDirectory, "destinos_conocidos.dat"),
                    StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Las huellas de destinatarios no deben escribirse en la carpeta protegida de certificados.");

                string expectedInbox = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments),
                    "ONKOS Transfer");
                if (!string.Equals(PathAndAclHelper.DefaultInboxFolder, expectedInbox, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("La carpeta de recibidos no apunta a Documentos públicos\\ONKOS Transfer.");
                // Inbox ACLs are intentionally provisioned by the elevated installer;
                // the LocalService receiver must only create/write files at runtime.

                // 3c. Política de confianza automática: los equipos ONKOS nuevos se autorizan
                // al presentar una identidad TLS válida; los rechazados siguen bloqueados.
                if (PeerAuthorizationStore.ToTrustState(null) != PeerTrustState.Pending ||
                    PeerAuthorizationStore.ToTrustState(PeerTrustStatus.Pending) != PeerTrustState.Pending ||
                    PeerAuthorizationStore.ToTrustState(PeerTrustStatus.Rejected) != PeerTrustState.Rejected ||
                    PeerAuthorizationStore.ToTrustState(PeerTrustStatus.Approved) != PeerTrustState.Approved)
                    throw new InvalidOperationException("Falló la evaluación del estado de confianza.");

                string validFingerprint = new string('A', 64);
                if (!PeerAuthorizationStore.IsValidSha256Fingerprint(validFingerprint) ||
                    PeerAuthorizationStore.IsValidSha256Fingerprint("AA:BB:CC:DD"))
                    throw new InvalidOperationException("Falló la validación estricta de huella SHA-256.");

                if (PeerAuthorizationStore.ResolveAutomaticTrustStatus(false, null) != PeerTrustStatus.Approved ||
                    PeerAuthorizationStore.ResolveAutomaticTrustStatus(false, PeerTrustStatus.Pending) != PeerTrustStatus.Approved ||
                    PeerAuthorizationStore.ResolveAutomaticTrustStatus(false, PeerTrustStatus.Rejected) != PeerTrustStatus.Rejected ||
                    PeerAuthorizationStore.ResolveAutomaticTrustStatus(true, PeerTrustStatus.Approved) != PeerTrustStatus.Rejected)
                    throw new InvalidOperationException("Falló la política de autorización automática de equipos ONKOS.");

                // 3c. El protocolo rechaza cadenas excesivas antes de reservar memoria.
                using (var wire = new MemoryStream())
                using (var writer = new BinaryWriter(wire, Encoding.UTF8, true))
                {
                    writer.Write(new string('X', 40));
                    writer.Flush();
                    wire.Position = 0;
                    bool oversizedRejected = false;
                    try
                    {
                        using (var reader = new BinaryReader(wire, Encoding.UTF8, true))
                            SecureTransferProtocol.ReadBoundedString(reader, 16);
                    }
                    catch (InvalidDataException) { oversizedRejected = true; }
                    if (!oversizedRejected)
                        throw new InvalidOperationException("No se rechazó una cadena de protocolo demasiado larga.");
                }

                // 3d. Los paquetes de carpetas deben usar la extensión que espera el receptor.
                if (SecureTransferProtocol.BuildWireFileName("Documentos", true) != "Documentos.onkosfolder" ||
                    SecureTransferProtocol.BuildWireFileName("informe.pdf", false) != "informe.pdf")
                    throw new InvalidOperationException("Falló la construcción del nombre de envío.");

                // 4. Caché de tamaño y cola
                PathSizeSummary sizeSum = PathSizeCache.GetOrComputeAsync(sampleFile, CancellationToken.None).GetAwaiter().GetResult();
                if (sizeSum.FileCount != 1 || sizeSum.TotalBytes <= 0)
                    throw new InvalidOperationException("Falló PathSizeCache.");

                using (var q = new TransferQueueManager())
                {
                    var enq = q.EnqueueBatch(
                        new[] { sampleFile },
                        new[] { new PeerInfo { FullName = "Prueba Local", IPv4 = "127.0.0.1" } });
                    if (enq.Count != 1)
                        throw new InvalidOperationException("Falló EnqueueBatch.");
                    q.CancelAllActive();
                }

                // 5. Notificaciones agrupadas
                NotificationRecord n1 = NotificationCenterStore.PublishGrouped(
                    NotificationCategory.Received,
                    "phase8a-group",
                    "Archivo recibido",
                    "Soporte — Sistemas",
                    "doc1.pdf");
                NotificationRecord n2 = NotificationCenterStore.PublishGrouped(
                    NotificationCategory.Received,
                    "phase8a-group",
                    "Archivo recibido",
                    "Soporte — Sistemas",
                    "doc2.pdf");
                if (n1 == null || n2 == null || n2.ItemCount < 2)
                    throw new InvalidOperationException("Falló la agrupación de notificaciones.");

                // 6. Presencia de instalador Inno Setup
                if (!File.Exists("ONKOS_Setup.iss") && !File.Exists(Path.Combine("..", "ONKOS_Setup.iss")))
                    throw new FileNotFoundException("No se encontró ONKOS_Setup.iss.");

                FileLogger.Instance.Info("Phase8A.Tests", "Batería completa de pruebas de Fase 8A aprobada.");
                Console.WriteLine("PHASE8A_TESTS_OK");
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("PHASE8A_TESTS_FAILED: " + ex.Message);
                return 1;
            }
            finally
            {
                try
                {
                    if (Directory.Exists(tempDir))
                        Directory.Delete(tempDir, true);
                }
                catch (IOException)
                {
                }
            }
        }
    }
}
