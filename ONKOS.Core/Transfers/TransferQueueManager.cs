using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ONKOS.Core.Logging;
using ONKOS.Core.Models;
using ONKOS.Core.Protocol;
using ONKOS.Core.Security;

namespace ONKOS.Core.Transfers
{
    public enum QueueJobState
    {
        Queued = 0,
        Preparing = 1,
        Sending = 2,
        Running = 2,
        WaitingApproval = 3,
        Completed = 4,
        Paused = 5,
        Failed = 6,
        Cancelled = 7
    }

    public enum QueueItemState
    {
        Queued = 0,
        Preparing = 1,
        Sending = 2,
        Running = 2,
        WaitingApproval = 3,
        Completed = 4,
        Paused = 5,
        Failed = 6,
        Cancelled = 7
    }

    public sealed class TransferQueueJob
    {
        public string JobId { get; set; }
        public string SourcePath { get; set; }
        public string DisplayName { get; set; }
        public long SizeBytes { get; set; }
        public long TotalBytes { get; set; }
        public long SentBytes { get; set; }
        public double BytesPerSecond { get; set; }
        public TimeSpan? EstimatedRemaining { get; set; }
        public string SuggestedAction { get; set; }
        public string TargetIp { get; set; }
        public string TargetName { get; set; }
        public string SenderName { get; set; }
        public string SenderArea { get; set; }
        public QueueJobState State { get; set; }
        public int ProgressPercent { get; set; }
        public int Attempt { get; set; }
        public string StatusMessage { get; set; }
        public string ErrorMessage { get; set; }
        public string PreparedPackagePath { get; set; }
        public string PreparedSha256 { get; set; }
        public bool IsPreparedZip { get; set; }
        public DateTime CreatedUtc { get; set; }
        public DateTime UpdatedUtc { get; set; }

        public string FileName
        {
            get => DisplayName;
            set => DisplayName = value;
        }

        public string ItemName
        {
            get => DisplayName;
            set => DisplayName = value;
        }

        public string TargetLabel
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(TargetName) && !string.IsNullOrWhiteSpace(TargetIp) &&
                    !string.Equals(TargetName.Trim(), TargetIp.Trim(), StringComparison.OrdinalIgnoreCase))
                    return $"{TargetName.Trim()} ({TargetIp.Trim()})";
                return !string.IsNullOrWhiteSpace(TargetName) ? TargetName.Trim() : (TargetIp ?? string.Empty);
            }
        }

        public QueueJobState Status
        {
            get => State;
            set => State = value;
        }
    }

    public sealed class TransferJob
    {
        public string JobId { get; set; }
        public string SourcePath { get; set; }
        public string DisplayName { get; set; }
        public string FileName { get; set; }
        public string ItemName { get; set; }
        public long SizeBytes { get; set; }
        public long TotalBytes { get; set; }
        public long SentBytes { get; set; }
        public double BytesPerSecond { get; set; }
        public TimeSpan? EstimatedRemaining { get; set; }
        public string SuggestedAction { get; set; }
        public string TargetIp { get; set; }
        public string TargetName { get; set; }
        public string TargetLabel { get; set; }
        public QueueJobState State { get; set; }
        public QueueJobState Status { get; set; }
        public int ProgressPercent { get; set; }
        public int Attempt { get; set; }
        public string StatusMessage { get; set; }
        public string ErrorMessage { get; set; }
        public DateTime CreatedUtc { get; set; }
        public DateTime UpdatedUtc { get; set; }

        public static TransferJob FromQueueJob(TransferQueueJob q)
        {
            if (q == null)
                return new TransferJob();

            long total = q.TotalBytes > 0L ? q.TotalBytes : q.SizeBytes;
            long sent = q.SentBytes > 0L
                ? q.SentBytes
                : (q.State == QueueJobState.Completed ? total : (total * Math.Max(0, Math.Min(100, q.ProgressPercent))) / 100L);

            return new TransferJob
            {
                JobId = q.JobId,
                SourcePath = q.SourcePath,
                DisplayName = q.DisplayName,
                FileName = q.DisplayName,
                ItemName = q.DisplayName,
                SizeBytes = total,
                TotalBytes = total,
                SentBytes = sent,
                BytesPerSecond = q.BytesPerSecond,
                EstimatedRemaining = q.EstimatedRemaining,
                SuggestedAction = q.SuggestedAction ?? string.Empty,
                TargetIp = q.TargetIp,
                TargetName = q.TargetName,
                TargetLabel = q.TargetLabel,
                State = q.State,
                Status = q.State,
                ProgressPercent = q.ProgressPercent,
                Attempt = q.Attempt,
                StatusMessage = q.StatusMessage,
                ErrorMessage = q.ErrorMessage,
                CreatedUtc = q.CreatedUtc,
                UpdatedUtc = q.UpdatedUtc
            };
        }
    }

    public sealed class PreparedBatchArtifact
    {
        public string SourcePath { get; set; }
        public string PackagePath { get; set; }
        public string Sha256Hex { get; set; }
        public long PayloadBytes { get; set; }
        public bool IsZip { get; set; }
        public bool OwnsTempFile { get; set; }
    }

    public sealed class TransferQueueManager : IDisposable
    {
        private readonly ConcurrentDictionary<string, TransferQueueJob> _jobs =
            new ConcurrentDictionary<string, TransferQueueJob>(StringComparer.OrdinalIgnoreCase);

        private readonly ConcurrentDictionary<string, CancellationTokenSource> _jobTokens =
            new ConcurrentDictionary<string, CancellationTokenSource>(StringComparer.OrdinalIgnoreCase);

        private readonly SemaphoreSlim _workerSignal = new SemaphoreSlim(0);
        private readonly object _lifecycleSync = new object();
        private readonly object _batchEventSync = new object();
        private readonly List<Delegate> _batchCompletedHandlers = new List<Delegate>();
        private CancellationTokenSource _lifecycleCts;
        private Task _workerTask;
        private readonly TransferLimits _limits;
        private readonly int _port;
        private readonly int _maxRetries;
        private volatile bool _globalPaused;
        private string _senderName = string.Empty;
        private string _senderArea = string.Empty;
        private bool _disposed;

        public event Action<TransferQueueJob> JobUpdated;
        public event Action<TransferJob> TransferUpdated;
        public event Action QueueChanged;

        public event Action<IReadOnlyList<TransferJob>> BatchCompleted
        {
            add
            {
                lock (_batchEventSync)
                {
                    if (value != null && !_batchCompletedHandlers.Contains(value))
                        _batchCompletedHandlers.Add(value);
                }
            }
            remove
            {
                lock (_batchEventSync)
                {
                    if (value != null)
                        _batchCompletedHandlers.Remove(value);
                }
            }
        }

        public TransferQueueManager(int port = 5050, int maxRetries = 3, TransferLimits limits = null)
        {
            _port = port > 0 ? port : 5050;
            _maxRetries = maxRetries > 0 ? maxRetries : 3;
            _limits = limits ?? new TransferLimits();

            CleanupOrphanTempFiles();
            EnsureStarted();
        }

        public void EnsureStarted()
        {
            if (_disposed)
                return;

            lock (_lifecycleSync)
            {
                if (_lifecycleCts == null || _lifecycleCts.IsCancellationRequested)
                {
                    _lifecycleCts?.Dispose();
                    _lifecycleCts = new CancellationTokenSource();
                    _workerTask = Task.Run(() => WorkerLoopAsync(_lifecycleCts.Token));
                }
                else if (_workerTask == null || _workerTask.IsCompleted)
                {
                    _workerTask = Task.Run(() => WorkerLoopAsync(_lifecycleCts.Token));
                }
            }
        }

        public void SetLocalProfile(PeerInfo localPeer)
        {
            if (localPeer == null)
                return;

            _senderName = ResolvePeerName(localPeer, Environment.UserName);
            _senderArea = ResolvePeerArea(localPeer);
        }

        public void SetLocalProfile(string senderName, string senderArea = "")
        {
            _senderName = senderName ?? string.Empty;
            _senderArea = senderArea ?? string.Empty;
        }

        public IReadOnlyList<TransferQueueJob> GetJobs()
        {
            return _jobs.Values
                .OrderBy(j => j.CreatedUtc)
                .ToList();
        }

        public List<TransferJob> GetAllJobs()
        {
            return _jobs.Values
                .OrderBy(j => j.CreatedUtc)
                .Select(TransferJob.FromQueueJob)
                .ToList();
        }

        public List<TransferJob> GetSnapshot()
        {
            return GetAllJobs();
        }

        public void PauseAll()
        {
            SetGlobalPaused(true);
        }

        public void ResumeAll()
        {
            SetGlobalPaused(false);
        }

        public void CancelAllActive()
        {
            foreach (TransferQueueJob job in _jobs.Values)
            {
                if (job.State == QueueJobState.Queued ||
                    job.State == QueueJobState.Preparing ||
                    job.State == QueueJobState.Sending ||
                    job.State == QueueJobState.Paused ||
                    job.State == QueueJobState.WaitingApproval)
                {
                    CancelJob(job.JobId);
                }
            }
        }

        public void RetryFailedJobs()
        {
            foreach (TransferQueueJob job in _jobs.Values)
            {
                if (job.State == QueueJobState.Failed ||
                    job.State == QueueJobState.Cancelled ||
                    job.State == QueueJobState.WaitingApproval)
                {
                    RetryJob(job.JobId);
                }
            }
        }

        public void SetGlobalPaused(bool paused)
        {
            _globalPaused = paused;
            foreach (TransferQueueJob job in _jobs.Values)
            {
                if (paused && (job.State == QueueJobState.Queued || job.State == QueueJobState.Sending || job.State == QueueJobState.Preparing))
                {
                    CancelJobToken(job.JobId);
                    job.State = QueueJobState.Paused;
                    job.StatusMessage = "En pausa";
                    job.UpdatedUtc = DateTime.UtcNow;
                    NotifyUpdated(job);
                }
                else if (!paused && job.State == QueueJobState.Paused)
                {
                    job.State = QueueJobState.Queued;
                    job.StatusMessage = "En cola";
                    job.UpdatedUtc = DateTime.UtcNow;
                    NotifyUpdated(job);
                }
            }

            NotifyQueueChangedSafe();
            if (!paused)
            {
                EnsureStarted();
                ReleaseSignalSafe();
            }
        }

        public void SetJobPaused(string jobId, bool paused)
        {
            if (string.IsNullOrWhiteSpace(jobId))
                return;

            if (!_jobs.TryGetValue(jobId, out TransferQueueJob job))
                return;

            if (paused)
            {
                if (job.State == QueueJobState.Queued || job.State == QueueJobState.Sending || job.State == QueueJobState.Preparing)
                {
                    CancelJobToken(jobId);
                    job.State = QueueJobState.Paused;
                    job.StatusMessage = "En pausa";
                    job.UpdatedUtc = DateTime.UtcNow;
                    NotifyUpdated(job);
                    NotifyQueueChangedSafe();
                }
            }
            else
            {
                if (job.State == QueueJobState.Paused)
                {
                    job.State = QueueJobState.Queued;
                    job.StatusMessage = "En cola";
                    job.UpdatedUtc = DateTime.UtcNow;
                    NotifyUpdated(job);
                    NotifyQueueChangedSafe();
                    EnsureStarted();
                    ReleaseSignalSafe();
                }
            }
        }

        public void CancelJob(string jobId)
        {
            if (string.IsNullOrWhiteSpace(jobId))
                return;

            if (!_jobs.TryGetValue(jobId, out TransferQueueJob job))
                return;

            CancelJobToken(jobId);
            job.State = QueueJobState.Cancelled;
            job.StatusMessage = "Cancelado";
            job.UpdatedUtc = DateTime.UtcNow;
            NotifyUpdated(job);
            NotifyQueueChangedSafe();
        }

        public void RetryJob(string jobId)
        {
            if (string.IsNullOrWhiteSpace(jobId))
                return;

            if (!_jobs.TryGetValue(jobId, out TransferQueueJob job))
                return;

            if (job.State == QueueJobState.Failed || job.State == QueueJobState.Cancelled || job.State == QueueJobState.Paused || job.State == QueueJobState.WaitingApproval)
            {
                job.Attempt = 0;
                job.ProgressPercent = 0;
                job.SentBytes = 0L;
                job.EstimatedRemaining = null;
                job.SuggestedAction = string.Empty;
                job.ErrorMessage = string.Empty;
                job.State = QueueJobState.Queued;
                job.StatusMessage = "Reintentando envío";
                job.UpdatedUtc = DateTime.UtcNow;
                NotifyUpdated(job);
                NotifyQueueChangedSafe();
                EnsureStarted();
                ReleaseSignalSafe();
            }
        }

        public List<TransferJob> Enqueue(
            IEnumerable<string> sourcePaths,
            IEnumerable<PeerInfo> targets,
            string senderName = null,
            string senderArea = null)
        {
            return EnqueueBatch(sourcePaths, targets, senderName, senderArea)
                .Select(TransferJob.FromQueueJob)
                .ToList();
        }

        public IReadOnlyList<TransferQueueJob> EnqueueBatch(
            IEnumerable<string> sourcePaths,
            IEnumerable<PeerInfo> targets,
            string senderName = null,
            string senderArea = null)
        {
            EnsureStarted();

            string effectiveSenderName = !string.IsNullOrWhiteSpace(senderName) ? senderName : _senderName;
            string effectiveSenderArea = !string.IsNullOrWhiteSpace(senderArea) ? senderArea : _senderArea;

            var createdJobs = new List<TransferQueueJob>();
            List<string> paths = (sourcePaths ?? Enumerable.Empty<string>())
                .Where(p => !string.IsNullOrWhiteSpace(p) && (File.Exists(p) || Directory.Exists(p)))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            List<PeerInfo> peerList = (targets ?? Enumerable.Empty<PeerInfo>())
                .Where(t => t != null)
                .ToList();

            if (paths.Count == 0 || peerList.Count == 0)
                return createdJobs;

            long batchTotalBytes = 0L;
            var preparedByPath = new Dictionary<string, PreparedBatchArtifact>(StringComparer.OrdinalIgnoreCase);

            foreach (string rawPath in paths)
            {
                PreparedBatchArtifact prep = PrepareArtifactOnce(rawPath);
                batchTotalBytes += prep.PayloadBytes;
                if (batchTotalBytes > _limits.MaxTotalBatchBytes)
                {
                    CleanupPreparedArtifact(prep);
                    throw new InvalidOperationException(
                        $"El lote supera el límite total permitido ({FormatBytes(_limits.MaxTotalBatchBytes)}).");
                }

                preparedByPath[rawPath] = prep;
            }

            DateTime now = DateTime.UtcNow;
            foreach (string rawPath in paths)
            {
                PreparedBatchArtifact prep = preparedByPath[rawPath];
                string displayName = Path.GetFileName(rawPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (string.IsNullOrWhiteSpace(displayName))
                    displayName = rawPath;

                foreach (PeerInfo peer in peerList)
                {
                    string ip = ResolvePeerIp(peer);
                    string peerName = ResolvePeerName(peer, ip);

                    var job = new TransferQueueJob
                    {
                        JobId = Guid.NewGuid().ToString("N"),
                        SourcePath = rawPath,
                        DisplayName = displayName,
                        SizeBytes = prep.PayloadBytes,
                        TotalBytes = prep.PayloadBytes,
                        SentBytes = 0L,
                        BytesPerSecond = 0.0,
                        EstimatedRemaining = null,
                        SuggestedAction = string.Empty,
                        TargetIp = ip,
                        TargetName = peerName,
                        SenderName = effectiveSenderName,
                        SenderArea = effectiveSenderArea,
                        State = _globalPaused ? QueueJobState.Paused : QueueJobState.Queued,
                        ProgressPercent = 0,
                        Attempt = 0,
                        StatusMessage = _globalPaused ? "En pausa" : "En cola",
                        ErrorMessage = string.Empty,
                        PreparedPackagePath = prep.PackagePath,
                        PreparedSha256 = prep.Sha256Hex,
                        IsPreparedZip = prep.IsZip,
                        CreatedUtc = now,
                        UpdatedUtc = now
                    };

                    _jobs[job.JobId] = job;
                    createdJobs.Add(job);
                    NotifyUpdated(job);
                }
            }

            NotifyQueueChangedSafe();
            ReleaseSignalSafe();
            return createdJobs;
        }

        private PreparedBatchArtifact PrepareArtifactOnce(string sourcePath)
        {
            string fullPath = Path.GetFullPath(sourcePath);
            if (Directory.Exists(fullPath))
            {
                string stagingDir = Path.Combine(DeviceIdentityStore.SecurityDirectory, "staging");
                Directory.CreateDirectory(stagingDir);
                string zipPath = Path.Combine(stagingDir, $"batch_{Guid.NewGuid().ToString("N")}.zip");

                ZipFile.CreateFromDirectory(fullPath, zipPath, CompressionLevel.Fastest, includeBaseDirectory: true);

                var info = new FileInfo(zipPath);
                SecureTransferProtocol.ValidateArchiveSafety(zipPath, info.Length, _limits);

                if (info.Length > _limits.MaxSingleFileBytes)
                {
                    try { File.Delete(zipPath); } catch { }
                    throw new InvalidOperationException(
                        $"La carpeta comprimida supera el límite por elemento ({FormatBytes(_limits.MaxSingleFileBytes)}).");
                }

                string sha = SecureTransferProtocol.ComputeFileSha256Hex(zipPath);
                return new PreparedBatchArtifact
                {
                    SourcePath = fullPath,
                    PackagePath = zipPath,
                    Sha256Hex = sha,
                    PayloadBytes = info.Length,
                    IsZip = true,
                    OwnsTempFile = true
                };
            }

            var fileInfo = new FileInfo(fullPath);
            if (!fileInfo.Exists)
                throw new FileNotFoundException("No se encontró el archivo de origen.", fullPath);

            if (fileInfo.Length > _limits.MaxSingleFileBytes)
            {
                throw new InvalidOperationException(
                    $"El archivo '{fileInfo.Name}' supera el límite máximo por archivo ({FormatBytes(_limits.MaxSingleFileBytes)}).");
            }

            string fileSha = SecureTransferProtocol.ComputeFileSha256Hex(fullPath);
            return new PreparedBatchArtifact
            {
                SourcePath = fullPath,
                PackagePath = fullPath,
                Sha256Hex = fileSha,
                PayloadBytes = fileInfo.Length,
                IsZip = false,
                OwnsTempFile = false
            };
        }

        private async Task WorkerLoopAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await _workerSignal.WaitAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                while (!token.IsCancellationRequested)
                {
                    if (_globalPaused)
                    {
                        await Task.Delay(500, token).ConfigureAwait(false);
                        continue;
                    }

                    TransferQueueJob nextJob = _jobs.Values
                        .Where(j => j.State == QueueJobState.Queued)
                        .OrderBy(j => j.CreatedUtc)
                        .FirstOrDefault();

                    if (nextJob == null)
                        break;

                    await ProcessSingleJobAsync(nextJob, token).ConfigureAwait(false);
                }

                if (!_jobs.Values.Any(j => j.State == QueueJobState.Queued || j.State == QueueJobState.Sending || j.State == QueueJobState.Preparing))
                {
                    NotifyBatchCompletedSafe(GetAllJobs());
                }
            }
        }

        private async Task ProcessSingleJobAsync(TransferQueueJob job, CancellationToken parentToken)
        {
            var jobCts = CancellationTokenSource.CreateLinkedTokenSource(parentToken);
            _jobTokens[job.JobId] = jobCts;

            try
            {
                for (int attempt = 1; attempt <= _maxRetries; attempt++)
                {
                    jobCts.Token.ThrowIfCancellationRequested();

                    if (job.State == QueueJobState.Paused || job.State == QueueJobState.Cancelled)
                        return;

                    job.Attempt = attempt;
                    job.State = QueueJobState.Sending;
                    job.SuggestedAction = string.Empty;
                    job.StatusMessage = attempt == 1 ? "Enviando..." : $"Reintentando ({attempt}/{_maxRetries})...";
                    job.UpdatedUtc = DateTime.UtcNow;
                    NotifyUpdated(job);

                    try
                    {
                        await SendPackageAsync(job, jobCts.Token).ConfigureAwait(false);

                        long total = job.TotalBytes > 0L ? job.TotalBytes : job.SizeBytes;
                        job.State = QueueJobState.Completed;
                        job.SentBytes = total;
                        job.ProgressPercent = 100;
                        job.EstimatedRemaining = TimeSpan.Zero;
                        job.SuggestedAction = string.Empty;
                        job.StatusMessage = "Enviado";
                        job.ErrorMessage = string.Empty;
                        job.UpdatedUtc = DateTime.UtcNow;
                        NotifyUpdated(job);
                        NotifyQueueChangedSafe();
                        CleanupUnusedTempIfNoOtherActiveJobs(job.PreparedPackagePath, job.JobId);
                        return;
                    }
                    catch (OperationCanceledException) when (job.State == QueueJobState.Paused || job.State == QueueJobState.Cancelled)
                    {
                        return;
                    }
                    catch (UnauthorizedAccessException ex)
                    {
                        job.State = QueueJobState.WaitingApproval;
                        job.EstimatedRemaining = null;
                        job.SuggestedAction = "Solicita o aprueba el equipo en Sistemas y reintenta.";
                        job.StatusMessage = string.IsNullOrWhiteSpace(ex.Message)
                            ? "Pendiente de aprobación por Sistemas"
                            : ex.Message;
                        job.ErrorMessage = job.StatusMessage;
                        job.UpdatedUtc = DateTime.UtcNow;
                        NotifyUpdated(job);
                        NotifyQueueChangedSafe();
                        FileLogger.Instance.Warn("TransferQueue", $"Envío detenido por autorización para '{job.DisplayName}' -> {job.TargetIp}: {job.StatusMessage}");
                        return;
                    }
                    catch (Exception ex)
                    {
                        FileLogger.Instance.Warn("TransferQueue", $"Intento {attempt} fallido para '{job.DisplayName}' -> {job.TargetIp} ({ex.Message}).");

                        if (attempt >= _maxRetries)
                        {
                            string friendly = FormatFriendlyError(ex);
                            job.State = QueueJobState.Failed;
                            job.EstimatedRemaining = null;
                            job.SuggestedAction = "Verifica que el equipo destino esté encendido y conectado, luego reintenta.";
                            job.StatusMessage = friendly;
                            job.ErrorMessage = friendly;
                            job.UpdatedUtc = DateTime.UtcNow;
                            NotifyUpdated(job);
                            NotifyQueueChangedSafe();
                            CleanupUnusedTempIfNoOtherActiveJobs(job.PreparedPackagePath, job.JobId);
                            return;
                        }

                        await Task.Delay(1000 * attempt, jobCts.Token).ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                CancellationTokenSource removed;
                _jobTokens.TryRemove(job.JobId, out removed);
                jobCts.Dispose();
            }
        }

        private async Task SendPackageAsync(TransferQueueJob job, CancellationToken token)
        {
            if (string.IsNullOrWhiteSpace(job.TargetIp))
                throw new InvalidOperationException("El equipo destino no tiene dirección IP válida.");

            if (string.IsNullOrWhiteSpace(job.PreparedPackagePath) || !File.Exists(job.PreparedPackagePath))
            {
                PreparedBatchArtifact recreated = PrepareArtifactOnce(job.SourcePath);
                job.PreparedPackagePath = recreated.PackagePath;
                job.PreparedSha256 = recreated.Sha256Hex;
                job.SizeBytes = recreated.PayloadBytes;
                job.TotalBytes = recreated.PayloadBytes;
                job.IsPreparedZip = recreated.IsZip;
            }

            long totalBytes = job.TotalBytes > 0L ? job.TotalBytes : job.SizeBytes;
            job.TotalBytes = totalBytes;
            int ioTimeout = _limits.IoTimeoutMs > 0 ? _limits.IoTimeoutMs : 30000;

            using (var tcp = new TcpClient())
            {
                using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    connectCts.CancelAfter(ioTimeout);
                    Task connectTask = tcp.ConnectAsync(job.TargetIp, _port);
                    Task completed = await Task.WhenAny(connectTask, Task.Delay(Timeout.Infinite, connectCts.Token)).ConfigureAwait(false);
                    if (completed != connectTask)
                        throw new TimeoutException("Tiempo de espera agotado al conectar con el equipo destino.");
                    await connectTask.ConfigureAwait(false);
                }

                tcp.ReceiveTimeout = ioTimeout;
                tcp.SendTimeout = ioTimeout;

                using (SslStream ssl = await SecureTransferProtocol.AuthenticateClientAsync(tcp.GetStream(), job.TargetIp, token).ConfigureAwait(false))
                {
                    ssl.ReadTimeout = ioTimeout;
                    ssl.WriteTimeout = ioTimeout;

                    string remoteFp = SecureTransferProtocol.GetRemoteFingerprintSha256(ssl);
                    string tofuWarning;
                    if (!PeerAuthorizationStore.VerifyOrTrustOutgoingTarget(job.TargetIp, job.TargetName, remoteFp, out tofuWarning))
                        throw new UnauthorizedAccessException(tofuWarning);

                    string wireName = job.IsPreparedZip ? (job.DisplayName + ".zip") : job.DisplayName;
                    var item = new ManifestItem
                    {
                        RelativePath = wireName,
                        SizeBytes = totalBytes,
                        Sha256Hex = job.PreparedSha256,
                        IsDirectory = false
                    };

                    string safeRel = SecureTransferProtocol.NormalizeAndValidateRelativePath(item.RelativePath, _limits);
                    item.RelativePath = safeRel;

                    using (var writer = new BinaryWriter(ssl, Encoding.UTF8, leaveOpen: true))
                    using (var reader = new BinaryReader(ssl, Encoding.UTF8, leaveOpen: true))
                    {
                        SecureTransferProtocol.WriteHeader(
                            writer,
                            job.SenderName,
                            job.SenderArea,
                            Environment.MachineName,
                            1);

                        SecureTransferProtocol.WriteManifestItem(writer, item);
                        writer.Flush();

                        string ackStatus = await ReadWithTimeoutAsync(() => reader.ReadString(), ioTimeout, token).ConfigureAwait(false);
                        if (!string.Equals(ackStatus, "OK", StringComparison.Ordinal))
                        {
                            string reason = string.Empty;
                            try { reason = await ReadWithTimeoutAsync(() => reader.ReadString(), 3000, token).ConfigureAwait(false); }
                            catch { }

                            if (string.Equals(ackStatus, "PENDING", StringComparison.OrdinalIgnoreCase))
                                throw new UnauthorizedAccessException("Pendiente de aprobación por Sistemas en el equipo destino.");

                            if (string.Equals(ackStatus, "REJECTED", StringComparison.OrdinalIgnoreCase))
                                throw new UnauthorizedAccessException(string.IsNullOrWhiteSpace(reason) ? "El equipo destino rechazó la conexión." : reason);

                            throw new InvalidDataException(string.IsNullOrWhiteSpace(reason) ? "El equipo destino no aceptó el envío." : reason);
                        }

                        byte[] buffer = new byte[81920];
                        long sent = 0L;
                        DateTime startUtc = DateTime.UtcNow;

                        using (var fs = new FileStream(job.PreparedPackagePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.SequentialScan))
                        {
                            while (sent < totalBytes)
                            {
                                token.ThrowIfCancellationRequested();
                                int toRead = (int)Math.Min(buffer.Length, totalBytes - sent);
                                int read = await ReadStreamChunkWithTimeoutAsync(fs, buffer, 0, toRead, ioTimeout, token).ConfigureAwait(false);
                                if (read <= 0)
                                    throw new EndOfStreamException("Lectura incompleta del archivo de origen.");

                                await WriteStreamChunkWithTimeoutAsync(ssl, buffer, 0, read, ioTimeout, token).ConfigureAwait(false);
                                sent += read;

                                double elapsedSec = Math.Max(0.05, (DateTime.UtcNow - startUtc).TotalSeconds);
                                job.SentBytes = sent;
                                job.BytesPerSecond = sent / elapsedSec;
                                if (job.BytesPerSecond > 1.0 && totalBytes > sent)
                                {
                                    double remSec = (totalBytes - sent) / job.BytesPerSecond;
                                    job.EstimatedRemaining = TimeSpan.FromSeconds(Math.Min(86400.0, remSec));
                                }

                                int pct = totalBytes > 0L ? (int)Math.Min(99L, (sent * 100L) / totalBytes) : 99;
                                if (pct != job.ProgressPercent)
                                {
                                    job.ProgressPercent = pct;
                                    job.UpdatedUtc = DateTime.UtcNow;
                                    NotifyUpdated(job);
                                }
                            }
                        }

                        writer.Flush();
                        string finalAck = await ReadWithTimeoutAsync(() => reader.ReadString(), ioTimeout, token).ConfigureAwait(false);
                        if (!string.Equals(finalAck, "DONE", StringComparison.Ordinal))
                            throw new IOException($"Respuesta final inesperada del receptor: {finalAck}");
                    }
                }
            }
        }

        private static async Task<T> ReadWithTimeoutAsync<T>(Func<T> syncRead, int timeoutMs, CancellationToken token)
        {
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                cts.CancelAfter(timeoutMs);
                Task<T> readTask = Task.Run(syncRead, cts.Token);
                Task completed = await Task.WhenAny(readTask, Task.Delay(Timeout.Infinite, cts.Token)).ConfigureAwait(false);
                if (completed != readTask)
                    throw new TimeoutException("Tiempo de espera agotado leyendo respuesta del equipo destino.");

                return await readTask.ConfigureAwait(false);
            }
        }

        private static async Task<int> ReadStreamChunkWithTimeoutAsync(Stream stream, byte[] buffer, int offset, int count, int timeoutMs, CancellationToken token)
        {
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                cts.CancelAfter(timeoutMs);
                Task<int> readTask = stream.ReadAsync(buffer, offset, count, cts.Token);
                Task completed = await Task.WhenAny(readTask, Task.Delay(Timeout.Infinite, cts.Token)).ConfigureAwait(false);
                if (completed != readTask)
                    throw new TimeoutException("Tiempo de espera agotado al leer los datos del archivo.");

                return await readTask.ConfigureAwait(false);
            }
        }

        private static async Task WriteStreamChunkWithTimeoutAsync(Stream stream, byte[] buffer, int offset, int count, int timeoutMs, CancellationToken token)
        {
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                cts.CancelAfter(timeoutMs);
                Task writeTask = stream.WriteAsync(buffer, offset, count, cts.Token);
                Task completed = await Task.WhenAny(writeTask, Task.Delay(Timeout.Infinite, cts.Token)).ConfigureAwait(false);
                if (completed != writeTask)
                    throw new TimeoutException("Tiempo de espera agotado al transmitir hacia el equipo destino.");

                await writeTask.ConfigureAwait(false);
            }
        }

        private void CleanupUnusedTempIfNoOtherActiveJobs(string packagePath, string completedJobId)
        {
            if (string.IsNullOrWhiteSpace(packagePath) || !packagePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                return;

            bool stillNeeded = _jobs.Values.Any(j =>
                !string.Equals(j.JobId, completedJobId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(j.PreparedPackagePath, packagePath, StringComparison.OrdinalIgnoreCase) &&
                (j.State == QueueJobState.Queued || j.State == QueueJobState.Sending || j.State == QueueJobState.Paused));

            if (!stillNeeded)
            {
                try { if (File.Exists(packagePath)) File.Delete(packagePath); }
                catch { }
            }
        }

        private static void CleanupPreparedArtifact(PreparedBatchArtifact prep)
        {
            if (prep != null && prep.OwnsTempFile && !string.IsNullOrWhiteSpace(prep.PackagePath))
            {
                try { if (File.Exists(prep.PackagePath)) File.Delete(prep.PackagePath); }
                catch { }
            }
        }

        private static void CleanupOrphanTempFiles()
        {
            try
            {
                string stagingDir = Path.Combine(DeviceIdentityStore.SecurityDirectory, "staging");
                if (Directory.Exists(stagingDir))
                {
                    foreach (string f in Directory.GetFiles(stagingDir, "batch_*.zip"))
                    {
                        try { File.Delete(f); } catch { }
                    }
                }

                string inboxDir = @"C:\ProgramData\ONKOS\Inbox";
                if (Directory.Exists(inboxDir))
                {
                    foreach (string f in Directory.GetFiles(inboxDir, "*.part", SearchOption.AllDirectories))
                    {
                        try { File.Delete(f); } catch { }
                    }
                }
            }
            catch
            {
            }
        }

        private static string ResolvePeerIp(PeerInfo peer)
        {
            if (peer == null)
                return string.Empty;

            string[] props = new[] { "IPv4", "IpAddress", "IPAddress", "Ip", "Address", "Host", "HostName" };
            foreach (string name in props)
            {
                var p = peer.GetType().GetProperty(name);
                if (p != null && p.PropertyType == typeof(string))
                {
                    string val = (string)p.GetValue(peer, null);
                    if (!string.IsNullOrWhiteSpace(val))
                        return val.Trim();
                }
            }

            return string.Empty;
        }

        private static string ResolvePeerName(PeerInfo peer, string fallback)
        {
            if (peer == null)
                return fallback ?? "Destino";

            string[] props = new[] { "FullName", "DisplayName", "Name", "UserName", "ComputerName", "MachineName" };
            foreach (string name in props)
            {
                var p = peer.GetType().GetProperty(name);
                if (p != null && p.PropertyType == typeof(string))
                {
                    string val = (string)p.GetValue(peer, null);
                    if (!string.IsNullOrWhiteSpace(val))
                        return val.Trim();
                }
            }

            return fallback ?? "Destino";
        }

        private static string ResolvePeerArea(PeerInfo peer)
        {
            if (peer == null)
                return string.Empty;

            string[] props = new[] { "Area", "Department", "Role" };
            foreach (string name in props)
            {
                var p = peer.GetType().GetProperty(name);
                if (p != null && p.PropertyType == typeof(string))
                {
                    string val = (string)p.GetValue(peer, null);
                    if (!string.IsNullOrWhiteSpace(val))
                        return val.Trim();
                }
            }

            return string.Empty;
        }

        private static string FormatFriendlyError(Exception ex)
        {
            if (ex == null)
                return "No se pudo completar el envío. Intenta nuevamente.";

            if (ex is TimeoutException)
                return "El equipo destino tardó demasiado en responder. Verifica que esté encendido y en red.";

            if (ex is SocketException)
                return "No se pudo conectar con el equipo destino. Revisa su conexión de red o el servicio ONKOS.";

            if (ex is UnauthorizedAccessException)
                return ex.Message;

            return "No se pudo enviar el archivo. Revisa el estado del equipo destino e inténtalo de nuevo.";
        }

        private static string FormatBytes(long bytes)
        {
            const double gb = 1024d * 1024d * 1024d;
            const double mb = 1024d * 1024d;
            if (bytes >= gb)
                return $"{(bytes / gb).ToString("0.##")} GB";
            return $"{(bytes / mb).ToString("0.##")} MB";
        }

        private void CancelJobToken(string jobId)
        {
            if (_jobTokens.TryGetValue(jobId, out CancellationTokenSource cts))
            {
                try { cts.Cancel(); }
                catch { }
            }
        }

        private void ReleaseSignalSafe()
        {
            try { _workerSignal.Release(); }
            catch (SemaphoreFullException) { }
            catch (ObjectDisposedException) { }
        }

        private void NotifyUpdated(TransferQueueJob job)
        {
            try { JobUpdated?.Invoke(job); }
            catch { }

            try { TransferUpdated?.Invoke(TransferJob.FromQueueJob(job)); }
            catch { }
        }

        private void NotifyQueueChangedSafe()
        {
            try { QueueChanged?.Invoke(); }
            catch { }
        }

        private void NotifyBatchCompletedSafe(List<TransferJob> snapshot)
        {
            List<Delegate> handlers;
            lock (_batchEventSync)
            {
                handlers = _batchCompletedHandlers.ToList();
            }

            foreach (Delegate h in handlers)
            {
                try
                {
                    var parameters = h.Method.GetParameters();
                    if (parameters.Length == 0)
                        h.DynamicInvoke();
                    else if (parameters.Length == 1)
                        h.DynamicInvoke(snapshot);
                    else if (parameters.Length == 2)
                        h.DynamicInvoke(this, EventArgs.Empty);
                }
                catch { }
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            _lifecycleCts?.Cancel();
            ReleaseSignalSafe();

            try { _workerTask?.Wait(2000); }
            catch { }

            foreach (var kv in _jobTokens)
            {
                try { kv.Value.Cancel(); kv.Value.Dispose(); }
                catch { }
            }
            _jobTokens.Clear();
            _lifecycleCts?.Dispose();
            _workerSignal.Dispose();
        }
    }
}
