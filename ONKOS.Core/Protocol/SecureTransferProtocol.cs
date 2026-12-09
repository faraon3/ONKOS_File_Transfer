using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ONKOS.Core.Security;

namespace ONKOS.Core.Protocol
{
    public sealed class TransferLimits
    {
        public long MaxSingleFileBytes { get; set; } = 10L * 1024L * 1024L * 1024L;
        public long MaxTotalBatchBytes { get; set; } = 20L * 1024L * 1024L * 1024L;
        public int MaxFileCount { get; set; } = 2000;
        public long MaxUncompressedBytes { get; set; } = 20L * 1024L * 1024L * 1024L;
        public double MaxCompressionRatio { get; set; } = 50.0;
        public int IoTimeoutMs { get; set; } = 60000;
        public HashSet<string> BlockedExtensions { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    public sealed class ManifestItem
    {
        public string RelativePath { get; set; }
        public long SizeBytes { get; set; }
        public string Sha256Hex { get; set; }
        public bool IsDirectory { get; set; }
    }

    public static class SecureTransferProtocol
    {
        public const string ProtocolMagic = "ONKOS_TLS_V2";
        private static readonly string[] ReservedWindowsNames = new[]
        {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
        };

        public static SslProtocols GetSupportedTlsProtocols()
        {
            // Use the same secure TLS policy on every supported Windows release.
            // Windows 7 SP1 needs current Schannel/.NET updates for TLS 1.2. If they
            // are missing, the handshake fails securely instead of downgrading.
#pragma warning disable CS0618
            return SslProtocols.Tls12;
#pragma warning restore CS0618
        }

        public static string ComputeFileSha256Hex(string filePath)
        {
            using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 262144, FileOptions.SequentialScan))
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(fs);
                return BitConverter.ToString(hash).Replace("-", string.Empty).ToLowerInvariant();
            }
        }

        public static string NormalizeAndValidateRelativePath(string rawRelativePath, TransferLimits limits)
        {
            if (string.IsNullOrWhiteSpace(rawRelativePath))
                throw new InvalidDataException("La ruta relativa del elemento está vacía.");

            string normalized = rawRelativePath.Replace('\\', '/').Trim();
            if (normalized.StartsWith("/", StringComparison.Ordinal) ||
                normalized.StartsWith("//", StringComparison.Ordinal) ||
                normalized.Contains(":"))
            {
                throw new InvalidDataException("Ruta relativa no permitida.");
            }

            if (normalized.Length > 260)
                throw new InvalidDataException("La ruta relativa excede la longitud máxima permitida.");

            char[] invalidChars = Path.GetInvalidFileNameChars();
            string[] segments = normalized.Split(new[] { '/' }, StringSplitOptions.None);
            var cleanSegments = new List<string>(segments.Length);

            foreach (string rawSeg in segments)
            {
                string seg = rawSeg.TrimEnd(' ', '.');
                if (string.IsNullOrEmpty(seg) || seg == "." || seg == "..")
                    throw new InvalidDataException("Secuencia o nombre de ruta no válido.");

                if (seg.IndexOfAny(invalidChars) >= 0)
                    throw new InvalidDataException("Nombre de archivo o carpeta con caracteres no válidos.");

                string upperNoExt = Path.GetFileNameWithoutExtension(seg).TrimEnd(' ', '.').ToUpperInvariant();
                if (ReservedWindowsNames.Contains(upperNoExt))
                    throw new InvalidDataException("Nombre reservado de Windows no permitido.");

                cleanSegments.Add(seg);
            }

            string finalRel = string.Join(Path.DirectorySeparatorChar.ToString(), cleanSegments);
            string ext = Path.GetExtension(finalRel).TrimEnd(' ', '.');
            if (!string.IsNullOrEmpty(ext) && limits != null && limits.BlockedExtensions.Contains(ext))
                throw new InvalidDataException($"Extensión bloqueada por política: {ext}");

            return finalRel;
        }

        public static string ResolveSafeDestinationPath(string rootFolder, string safeRelativePath)
        {
            string rootFull = Path.GetFullPath(rootFolder);
            if (!rootFull.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal))
                rootFull += Path.DirectorySeparatorChar;

            string combined = Path.GetFullPath(Path.Combine(rootFull, safeRelativePath));
            if (!combined.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Intento de escritura fuera de la carpeta de recepción.");

            return combined;
        }

        public static string GetNonOverwritingPath(string candidatePath)
        {
            if (!File.Exists(candidatePath) && !Directory.Exists(candidatePath))
                return candidatePath;

            string dir = Path.GetDirectoryName(candidatePath) ?? string.Empty;
            string nameNoExt = Path.GetFileNameWithoutExtension(candidatePath);
            string ext = Path.GetExtension(candidatePath);

            for (int i = 1; i <= 10000; i++)
            {
                string next = Path.Combine(dir, $"{nameNoExt} ({i}){ext}");
                if (!File.Exists(next) && !Directory.Exists(next))
                    return next;
            }

            return Path.Combine(dir, $"{nameNoExt}_{Guid.NewGuid().ToString("N").Substring(0, 8)}{ext}");
        }

        public static async Task<SslStream> AuthenticateServerAsync(Stream rawStream, CancellationToken token)
        {
            SslProtocols protocols = GetSupportedTlsProtocols();
            X509Certificate2 serverCert = DeviceIdentityStore.GetOrCreateCertificate();

            var ssl = new SslStream(
                rawStream,
                leaveInnerStreamOpen: false,
                userCertificateValidationCallback: (sender, cert, chain, errors) => true);

            ssl.ReadTimeout = 60000;
            ssl.WriteTimeout = 60000;

            try
            {
                using (token.Register(() => { try { ssl.Close(); } catch (ObjectDisposedException) { } }))
                {
                    await ssl.AuthenticateAsServerAsync(
                        serverCertificate: serverCert,
                        clientCertificateRequired: true,
                        enabledSslProtocols: protocols,
                        checkCertificateRevocation: false).ConfigureAwait(false);
                }

                return ssl;
            }
            catch
            {
                ssl.Dispose();
                throw;
            }
        }

        public static async Task<SslStream> AuthenticateClientAsync(Stream rawStream, string targetHost, CancellationToken token)
        {
            SslProtocols protocols = GetSupportedTlsProtocols();
            X509Certificate2 clientCert = DeviceIdentityStore.GetOrCreateCertificate();
            var certCollection = new X509Certificate2Collection { clientCert };

            // Select the device identity explicitly. Schannel may otherwise decline
            // a self-signed certificate when the server's acceptable-issuer list is empty.
            // Trust is still enforced by the SHA-256 pin check immediately after handshake.
            var ssl = new SslStream(
                rawStream,
                leaveInnerStreamOpen: false,
                userCertificateValidationCallback: (sender, cert, chain, errors) => true,
                userCertificateSelectionCallback: (sender, host, localCertificates, remoteCertificate, acceptableIssuers) =>
                    SelectClientCertificate(localCertificates));

            ssl.ReadTimeout = 60000;
            ssl.WriteTimeout = 60000;

            try
            {
                using (token.Register(() => { try { ssl.Close(); } catch (ObjectDisposedException) { } }))
                {
                    await ssl.AuthenticateAsClientAsync(
                        targetHost: string.IsNullOrWhiteSpace(targetHost) ? "ONKOS-PEER" : targetHost,
                        clientCertificates: certCollection,
                        enabledSslProtocols: protocols,
                        checkCertificateRevocation: false).ConfigureAwait(false);
                }

                return ssl;
            }
            catch
            {
                ssl.Dispose();
                throw;
            }
        }

        private static X509Certificate SelectClientCertificate(X509CertificateCollection localCertificates)
        {
            if (localCertificates == null || localCertificates.Count == 0)
                return null;

            for (int i = 0; i < localCertificates.Count; i++)
            {
                X509Certificate2 candidate = localCertificates[i] as X509Certificate2;
                if (candidate != null && candidate.HasPrivateKey)
                    return candidate;
            }

            return null;
        }

        public static string GetRemoteFingerprintSha256(SslStream sslStream)
        {
            if (sslStream == null || sslStream.RemoteCertificate == null)
                return string.Empty;

            using (var remoteCert = new X509Certificate2(sslStream.RemoteCertificate))
            {
                return DeviceIdentityStore.ComputeThumbprintSha256(remoteCert);
            }
        }

        public static string BuildWireFileName(string displayName, bool isFolderPackage)
        {
            string cleanName = Path.GetFileName((displayName ?? string.Empty).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrWhiteSpace(cleanName))
                cleanName = "Elemento";
            return isFolderPackage ? cleanName + ".onkosfolder" : cleanName;
        }

        public static string ReadBoundedString(BinaryReader reader, int maxUtf8Bytes)
        {
            if (reader == null)
                throw new ArgumentNullException(nameof(reader));
            if (maxUtf8Bytes < 0)
                throw new ArgumentOutOfRangeException(nameof(maxUtf8Bytes));

            int byteLength = 0;
            int shift = 0;
            for (int i = 0; i < 5; i++)
            {
                byte value = reader.ReadByte();
                if (i == 4 && (value & 0xF0) != 0)
                    throw new InvalidDataException("Longitud de cadena inválida en el protocolo.");

                byteLength |= (value & 0x7F) << shift;
                if ((value & 0x80) == 0)
                {
                    if (byteLength < 0 || byteLength > maxUtf8Bytes)
                        throw new InvalidDataException("La cadena recibida excede el tamaño máximo permitido.");

                    byte[] bytes = reader.ReadBytes(byteLength);
                    if (bytes.Length != byteLength)
                        throw new EndOfStreamException("La cadena del protocolo llegó incompleta.");

                    try
                    {
                        return new UTF8Encoding(false, true).GetString(bytes);
                    }
                    catch (DecoderFallbackException ex)
                    {
                        throw new InvalidDataException("La cadena recibida no contiene UTF-8 válido.", ex);
                    }
                }

                shift += 7;
            }

            throw new InvalidDataException("Prefijo de longitud de cadena inválido.");
        }

        public static void WriteHeader(BinaryWriter writer, string senderName, string senderArea, string machineName, int itemCount)
        {
            writer.Write(ProtocolMagic);
            writer.Write(senderName ?? string.Empty);
            writer.Write(senderArea ?? string.Empty);
            writer.Write(machineName ?? string.Empty);
            writer.Write(itemCount);
            writer.Flush();
        }

        public static void ReadAndValidateHeader(
            BinaryReader reader,
            out string senderName,
            out string senderArea,
            out string machineName,
            out int itemCount,
            TransferLimits limits)
        {
            string magic = ReadBoundedString(reader, 32);
            if (!string.Equals(magic, ProtocolMagic, StringComparison.Ordinal))
                throw new InvalidDataException("Versión o cabecera de protocolo no compatible.");

            senderName = ReadBoundedString(reader, 512).Trim();
            senderArea = ReadBoundedString(reader, 512).Trim();
            machineName = ReadBoundedString(reader, 256).Trim();
            itemCount = reader.ReadInt32();

            if (itemCount <= 0 || itemCount > limits.MaxFileCount)
                throw new InvalidDataException("Cantidad de elementos fuera del límite permitido.");
        }

        public static void WriteManifestItem(BinaryWriter writer, ManifestItem item)
        {
            writer.Write(item.RelativePath ?? string.Empty);
            writer.Write(item.SizeBytes);
            writer.Write(item.Sha256Hex ?? string.Empty);
            writer.Write(item.IsDirectory);
            writer.Flush();
        }

        public static ManifestItem ReadAndValidateManifestItem(BinaryReader reader, TransferLimits limits, long accumulatedBatchBytes)
        {
            string rawRel = ReadBoundedString(reader, 1024);
            long sizeBytes = reader.ReadInt64();
            string sha256 = ReadBoundedString(reader, 64).Trim().ToLowerInvariant();
            bool isDir = reader.ReadBoolean();

            string safeRel = NormalizeAndValidateRelativePath(rawRel, limits);

            if (sizeBytes < 0L || sizeBytes > limits.MaxSingleFileBytes)
                throw new InvalidDataException("Tamaño de archivo fuera del límite individual permitido.");

            if (accumulatedBatchBytes + sizeBytes > limits.MaxTotalBatchBytes)
                throw new InvalidDataException("El tamaño total del envío excede el límite configurado.");

            if (!isDir && (string.IsNullOrWhiteSpace(sha256) || sha256.Length != 64))
                throw new InvalidDataException("Hash SHA-256 faltante o con formato inválido.");

            return new ManifestItem
            {
                RelativePath = safeRel,
                SizeBytes = sizeBytes,
                Sha256Hex = sha256,
                IsDirectory = isDir
            };
        }

        public static long ValidateArchiveSafety(string zipPath, long declaredCompressedBytes, TransferLimits limits)
        {
            long totalUncompressed = 0L;
            using (var archive = System.IO.Compression.ZipFile.OpenRead(zipPath))
            {
                int entriesCount = 0;

                foreach (var entry in archive.Entries)
                {
                    entriesCount++;
                    if (entriesCount > limits.MaxFileCount)
                        throw new InvalidDataException("La carpeta comprimida excede el límite de archivos.");

                    NormalizeAndValidateRelativePath(entry.FullName.TrimEnd('/'), limits);
                    checked { totalUncompressed += entry.Length; }

                    if (totalUncompressed > limits.MaxUncompressedBytes)
                        throw new InvalidDataException("El tamaño descomprimido excede el límite permitido (posible zip-bomb).");
                }

                if (declaredCompressedBytes > 0L)
                {
                    double ratio = (double)totalUncompressed / declaredCompressedBytes;
                    if (ratio > limits.MaxCompressionRatio)
                        throw new InvalidDataException($"Relación de compresión sospechosa ({ratio.ToString("0.0", CultureInfo.InvariantCulture)}x).");
                }
                else if (totalUncompressed > 0L)
                {
                    throw new InvalidDataException("Paquete comprimido con tamaño cero inválido.");
                }
            }

            return totalUncompressed;
        }
    }
}
