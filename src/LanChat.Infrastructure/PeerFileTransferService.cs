using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using LanChat.Application;
using Microsoft.Extensions.Logging;

namespace LanChat.Infrastructure;

public sealed partial class PeerFileTransferService(NodeOptions options, IDistributedStore store, ChatStore chatStore,
    WireProtocol wire, ClusterTls tls, FaultInjection faults, ILogger<PeerFileTransferService> logger) : IFileTransferService
{
    internal const long MaxFileSize = 20L * 1024 * 1024 * 1024;

    private string BlobPath(string hash)
    {
        if (hash is null || hash.Length != 64 || !hash.All(Uri.IsHexDigit)) throw new ArgumentException("SHA256 không hợp lệ.");
        hash = hash.ToLowerInvariant();
        return Path.Combine(options.DataDirectory, "Attachments", hash.Substring(0, 2), hash + ".bin");
    }
    public async Task<string?> GetLocalPathAsync(string sha256, CancellationToken ct = default)
    {
        using var stream = await OpenVerifiedLocalAsync(sha256, ct);
        return stream is null ? null : BlobPath(sha256);
    }
    public async Task<AttachmentDto> ImportLocalAsync(string path, CancellationToken ct = default)
        => await ImportSnapshotAsync(path, null, null, ct);

    private async Task<AttachmentDto> ImportSnapshotAsync(string path, string? fileName, string? contentType, CancellationToken ct, long maxBytes = MaxFileSize)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length > maxBytes) throw new ArgumentException("File không tồn tại hoặc vượt quá 20 GB.");
        var tempRoot = Path.Combine(options.DataDirectory, "Attachments", ".temp"); Directory.CreateDirectory(tempRoot);
        var temp = Path.Combine(tempRoot, LanChat.Domain.AppIdentity.NewId() + ".part");
        try
        {
            // Hash the exact bytes copied from the same locked handle; do not reread the full temp
            // before announcing the attachment. Publication/repair and receiver verification stay unchanged.
            string hash;
            using (var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                // The earlier FileInfo describes a path, not the actual locked file.
                if (source.Length > maxBytes) throw new ArgumentException("File vượt quá dung lượng cho phép.");
                using var destination = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous);
                hash = FrameworkIO.Hex(await FrameworkIO.CopyAndHashAsync(source, destination, ct).ConfigureAwait(false)).ToLowerInvariant();
            }
            var target = BlobPath(hash); Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            // Publish once or reuse the existing verified blob, repairing only an invalid copy.
            await PublishSnapshotAsync(temp, target, hash, ct);
            // Remember only a recovery candidate. It must still match the original hash before reuse.
            if (contentType != FolderAttachment.MimeType)
            {
                var reference = target + ".source.json";
                try { await WriteLocalJsonAsync(reference, Path.GetFullPath(path), ct).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    ct.ThrowIfCancellationRequested();
                    // Recovery hints are optional; failure must not waste a verified import.
                    logger.LogDebug("Attachment source reference unavailable: {Type}", ex.GetType().Name);
                }
            }
            var mime = Path.GetExtension(path).ToLowerInvariant() switch { ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".gif" => "image/gif", ".bmp" => "image/bmp", ".tif" or ".tiff" => "image/tiff", ".pdf" => "application/pdf", ".txt" => "text/plain", _ => "application/octet-stream" };
            var fileKey = Convert.ToBase64String(FrameworkIO.RandomBytes(DeviceIdentity.KeyBytes));
            await chatStore.RegisterFileKeyAsync(hash, fileKey, ct);
            logger.LogInformation("Imported local attachment {Bytes} bytes", info.Length);
            return new(LanChat.Domain.AppIdentity.NewId(), Guid.Empty, fileName ?? info.Name, contentType ?? mime, new FileInfo(target).Length, hash, fileKey);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
    public async Task<FileAvailability> HasFileAsync(string hash, CancellationToken ct)
    {
        using var stream = await OpenVerifiedLocalAsync(hash, ct);
        return new(stream is not null, stream?.Length ?? 0);
    }

    // Keep this same read handle open through the transfer, so another app cannot change
    // the bytes between verification and sending them to a peer.
    public async Task<FileStream?> OpenVerifiedLocalAsync(string hash, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var target = BlobPath(hash);
        var stream = await OpenMatchingAsync(target, hash, ct);
        if (stream is not null) return stream;

        // Multiple requests may need the same missing/corrupt blob. Serialize only
        // recovery work, not normal verified readers, and recheck after joining.
        using var recovery = await BlobRecoveries.EnterAsync(Path.GetFullPath(target), ct).ConfigureAwait(false);
        stream = await OpenMatchingAsync(target, hash, ct).ConfigureAwait(false);
        if (stream is not null) return stream;
        if (BlobRecoveryCheckpoint is { } checkpoint) await checkpoint(ct).ConfigureAwait(false);
        var candidates = new List<string>();
        try
        {
            var reference = target + ".source.json";
            if (File.Exists(reference) && ReadLocalJson<string>(reference) is { } source)
                candidates.Add(source);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        // Also recover older attachments without a source reference from an unchanged named copy.
        foreach (var file in chatStore.GetFileRecoveryCandidates(hash.ToLowerInvariant(), ct))
            candidates.AddRange(RecoveryPaths(file));
        foreach (var candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            var temp = target + "." + LanChat.Domain.AppIdentity.NewId() + ".part";
            try
            {
                if (string.Equals(Path.GetFullPath(candidate), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase)) continue;
                using var source = await OpenMatchingAsync(candidate, hash, ct);
                if (source is null) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous))
                {
                    if (!string.Equals(FrameworkIO.Hex(await FrameworkIO.CopyAndHashAsync(source, output, ct).ConfigureAwait(false)), hash,
                        StringComparison.OrdinalIgnoreCase)) continue;
                }
                ct.ThrowIfCancellationRequested();
                await PublishSnapshotAsync(temp, target, hash, ct);
                stream = await OpenMatchingAsync(target, hash, ct);
                if (stream is not null) return stream;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            { logger.LogWarning("Attachment recovery candidate unavailable: {Type}", ex.GetType().Name); }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        // Another request may have repaired the blob while this one was examining candidates.
        return await OpenMatchingAsync(target, hash, ct);
    }


    private static async Task<FileStream?> OpenMatchingAsync(string path, string hash, CancellationToken ct, long? expectedLength = null)
    {
        FileStream? stream = null;
        try
        {
            stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length <= MaxFileSize && (expectedLength is null || stream.Length == expectedLength) &&
                string.Equals(FrameworkIO.Hex(await FrameworkIO.HashAsync(stream, ct).ConfigureAwait(false)), hash, StringComparison.OrdinalIgnoreCase))
            {
                stream.Position = 0;
                var verified = stream; stream = null; return verified;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        finally { if (stream is not null) stream.Dispose(); }
        ct.ThrowIfCancellationRequested();
        return null;
    }
    private async Task<string> PrepareManagedAsync(AttachmentDto file, IProgress<FileProgress>? progress, CancellationToken ct, bool force = false)
    {
        ct.ThrowIfCancellationRequested();
        if (file.Id == Guid.Empty) throw new ArgumentException("Định danh tệp không hợp lệ.");
        if (file.MimeType == FolderAttachment.MimeType) return await PrepareFolderAsync(file, progress, ct, force);
        _ = BlobPath(file.Sha256);
        var target = OpenPath(file);
        var directory = Path.GetDirectoryName(target)!;
        // A named working copy gives Windows the original extension. Never open/edit the shared immutable blob.
        // Keep an existing working copy, including edits made by the user's associated application.
        if (!force && File.Exists(target)) return target;
        var blob = await DownloadAsync(file, progress, ct);
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, LanChat.Domain.AppIdentity.NewId() + ".part");
        try
        {
            progress?.Report(new(0, file.FileSize, AttachmentPhase.Preparing));
            using (var source = new FileStream(blob, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
            using (var destination = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous))
            {
                if (source.Length != file.FileSize) throw new IOException("Bản lưu tệp đã thay đổi trong lúc mở.");
                var hash = await FrameworkIO.CopyAndHashAsync(source, destination, ct);
                if (destination.Length != file.FileSize || !string.Equals(FrameworkIO.Hex(hash), file.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Bản lưu tệp đã thay đổi trong lúc mở. Hãy bấm lại để tải bản đúng.");
            }
            ct.ThrowIfCancellationRequested();
            try { if (force && File.Exists(target)) File.Replace(temp, target, null); else File.Move(temp, target); }
            catch (IOException) when (!force && File.Exists(target)) { /* Another click already prepared this attachment. */ }
            return target;
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
    private string OpenPath(AttachmentDto file)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var name = new string(file.FileName.Select(c => invalid.Contains(c) || c is '/' or '\\' ? '_' : c).ToArray()).Trim().TrimEnd('.');
        if (string.IsNullOrWhiteSpace(name)) name = "attachment.bin";
        var stem = name.Split('.')[0].ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" ||
            (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) && char.IsDigit(stem[3]))) name = "_" + name;
        var directory = Path.Combine(options.DataDirectory, "Attachments", "Open", file.Id.ToString("N"));
        return Path.Combine(directory, name);
    }

    internal bool IsPrepared(AttachmentDto file)
    {
        try
        {
            var record = ReadLocation(file);
            return record?.UserSelected == true || record?.PendingDestination is not null || Exists(file, record?.Path ?? OpenPath(file));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An unreadable location must not recreate a working copy or block other downloads.
            logger.LogDebug("Local attachment location is unavailable for {Attachment}: {Type}", file.Id, ex.GetType().Name);
            return true;
        }
    }

    public async Task<string> DownloadAsync(AttachmentDto file, IProgress<FileProgress>? progress = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (file.FileSize is < 0 or > MaxFileSize) throw new InvalidDataException("Kích thước tệp không hợp lệ.");
        var key = DeviceIdentity.Decode(file.FileKey, DeviceIdentity.KeyBytes);
        try { return await DownloadWithKeyAsync(file, key, progress, ct); }
        finally { Array.Clear(key, 0, key.Length); }
    }

    private async Task<string> DownloadWithKeyAsync(AttachmentDto file, byte[] fileKey, IProgress<FileProgress>? progress, CancellationToken ct)
    {
        var target = BlobPath(file.Sha256);
        using var download = await _blobDownloads.EnterAsync(target, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var transferId = FileTransferCrypto.TransferId(fileKey);
        progress?.Report(new(0, file.FileSize, AttachmentPhase.Verifying));
        using (var local = await OpenVerifiedLocalAsync(file.Sha256, ct))
            if (local is not null && local.Length == file.FileSize)
            {
                await chatStore.RepairCachedFileRegistrationAsync(file, file.Sha256.ToLowerInvariant(), transferId, fileKey, ct).ConfigureAwait(false);
                progress?.Report(new(file.FileSize, file.FileSize)); return target;
            }
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        for (int wholeAttempt = 0; ; wholeAttempt++)
        {
            using var resume = file.FileSize >= FileResumeBody.PieceBytes
                ? await ResumePrefixStore.TryOpenAsync(options.DataDirectory, file.Sha256, transferId, file.FileSize, ct).ConfigureAwait(false) : null;
            try
            {
                if (resume is not null && resume.Offset == file.FileSize)
                {
                    await PublishResumeAsync(resume, target, file, progress, ct).ConfigureAwait(false);
                    await chatStore.RegisterFileKeyAsync(file.Sha256.ToLowerInvariant(), file.FileKey, ct).ConfigureAwait(false);
                }
                else
                {
                    var peers = await store.GetPeerEndpointsAsync(ct);
                    var reachable = new Dictionary<Guid, PeerEndpoint>();
                    if (!await TryDownloadFromPeersAsync(peers, file, transferId, fileKey, target, false, progress, ct, reachable, resume).ConfigureAwait(false) &&
                        !await TryDownloadFromPeersAsync(peers.Where(peer => reachable.ContainsKey(peer.NodeId)), file, transferId, fileKey, target, true, progress, ct, reachable).ConfigureAwait(false))
                    {
                        ct.ThrowIfCancellationRequested();
                        throw new IOException("Chưa tải được tệp từ các máy đang kết nối. Hãy mở LanChat trên máy đã gửi, đã chuyển tiếp hoặc đã tải tệp thành công rồi thử lại. Nếu mọi bản nguyên vẹn đã mất, hãy gửi lại tệp trong tin nhắn mới.");
                    }
                }
                try { resume?.Discard(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { logger.LogDebug("Published attachment, deferred private cache cleanup: {Type}", ex.GetType().Name); }
                return target;
            }
            catch (ResumeDigestMismatchException) when (wholeAttempt == 0)
            {
                // Discard first; start one fresh *authenticated* download, with all checks intact.
                resume!.Discard();
                ct.ThrowIfCancellationRequested();
            }
        }
    }

    private sealed class ResumeDigestMismatchException() : IOException("Tệp tải tiếp không khớp SHA-256 gốc.");

    private async Task PublishResumeAsync(ResumePrefixStore prefix, string target, AttachmentDto file, IProgress<FileProgress>? progress, CancellationToken ct)
    {
        prefix.CloseForPublication();
        progress?.Report(new(file.FileSize, file.FileSize, AttachmentPhase.Verifying));
        if (!await VerifyAsync(prefix.PartPath, file, ct).ConfigureAwait(false))
        {
            prefix.Discard();
            throw new ResumeDigestMismatchException();
        }
        await PublishSnapshotAsync(prefix.PartPath, target, file.Sha256, ct).ConfigureAwait(false);
    }

    private async Task<bool> TryDownloadFromPeersAsync(IEnumerable<PeerEndpoint> peers, AttachmentDto file, string transferId,
        byte[] fileKey, string target, bool throughRelay, IProgress<FileProgress>? progress, CancellationToken ct, Dictionary<Guid, PeerEndpoint>? reachable = null,
        ResumePrefixStore? prefix = null)
    {
        var online = new HashSet<Guid>(chatStore.PeerPresence.Active());
        var remaining = peers.OrderByDescending(p => online.Contains(p.NodeId)).ToList();
        var spent = new Dictionary<Guid, HashSet<PeerEndpoint>>();
        int resumptions = 0;
        while (remaining.Count > 0)
        {
            using var selected = await SelectDownloadSourceAsync(remaining, file.FileSize, transferId, throughRelay, progress, ct, reachable, spent,
                throughRelay ? null : prefix?.Offset).ConfigureAwait(false);
            if (selected is null) return false;
            remaining.RemoveAll(p => p.NodeId == selected.Peer.NodeId);
            var temp = target + "." + Guid.NewGuid().ToString("N") + ".part";
            var readingBody = false;
            var publishing = false;
            try
            {
                using var abort = ct.Register(() => selected.Client.Close());
                if (selected.ResumeOffset is long start && prefix is not null)
                {
                    readingBody = true;
                    await FileResumeBody.ReadAsync(selected.Stream, file.FileSize, start, file.Sha256, fileKey,
                        selected.RequestId, prefix.AppendVerifiedAsync, progress, selected.Client.Close, ct).ConfigureAwait(false);
                    readingBody = false;
                    publishing = true;
                    await PublishResumeAsync(prefix, target, file, progress, ct).ConfigureAwait(false);
                }
                else
                {
                    // Legacy streams always start at zero; they never append to a prefix.
                    using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous))
                    {
                        readingBody = true;
                        await FileTransferCrypto.ReadAsync(selected.Stream, output, file.FileSize, file.Sha256, fileKey, progress, selected.Client.Close, ct).ConfigureAwait(false);
                        readingBody = false;
                        await output.FlushAsync(ct).ConfigureAwait(false);
                    }
                    // Decryption checks SHA-256 in the same pass, before publishing the complete file.
                    await PublishSnapshotAsync(temp, target, file.Sha256, ct).ConfigureAwait(false);
                }
                await chatStore.RegisterFileKeyAsync(file.Sha256.ToLowerInvariant(), file.FileKey, ct).ConfigureAwait(false);
                try { await chatStore.NotePeerConnectionAsync(selected.Peer.NodeId, ct, selected.Preferred, selected.Peer).ConfigureAwait(false); }
                catch (Exception ex) when (!ct.IsCancellationRequested &&
                    ex is Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException)
                { logger.LogDebug("File route hint could not be persisted for {Node}: {Type}", selected.Peer.NodeId, ex.GetType().Name); }
                logger.LogInformation("Attachment {Attachment} downloaded and verified: {Bytes} bytes", file.Id, file.FileSize);
                return true;
            }
            catch (Exception) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
            catch (Exception ex) when (!publishing && ex is not ResumeWriteException && SourceFailure(ex))
            {
                logger.LogWarning("File transfer unavailable/invalid on {Node}: {Type}", selected.Peer.NodeId, ex.GetType().Name);
                // Header success is not a completed body. Give the same peer's other known
                // interfaces a turn after the other candidates, without redialing failed routes.
                if (readingBody)
                {
                    if (!spent.TryGetValue(selected.Peer.NodeId, out var used)) spent[selected.Peer.NodeId] = used = [];
                    used.UnionWith(selected.Tried);
                    if (selected.ResumeOffset is long previous && prefix!.Offset > previous && resumptions < 2 &&
                        ex is IOException or SocketException or OperationCanceledException && ex is not InvalidDataException)
                    {
                        // On a single-interface LAN a useful socket should get another turn.
                        // Only allow redial when authenticated progress was made, never on
                        // integrity failure or cancellation. Other queued sources still go first.
                        used.Remove(selected.Peer);
                        await Task.Delay(TimeSpan.FromMilliseconds(200 * (1 << resumptions++)), ct).ConfigureAwait(false);
                    }
                    if (used.Count < 5) remaining.Add(selected.Preferred);
                }
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        return false;
    }
    // A legacy sender must verify the full local file before it can return a signed header.
    // Allow up to a conservative 8 MiB/s verification rate (20 GiB takes 42m40s) plus setup,
    // still bounded independently of TCP/TLS connect and receiving-body inactivity deadlines.
    internal static readonly TimeSpan FilePreparationLimit = TimeSpan.FromMinutes(45);
    internal static TimeSpan SourceResponseTimeout(long bytes) =>
        TimeSpan.FromSeconds(Math.Min(FilePreparationLimit.TotalSeconds, 30 + Math.Min(MaxFileSize, Math.Max(0L, bytes)) / (8d * 1024 * 1024)));
    private static bool SourceFailure(Exception ex) => ex is IOException or UnauthorizedAccessException or InvalidDataException or SocketException or
        OperationCanceledException or ObjectDisposedException or FormatException or JsonException or NetworkRejection or System.Security.Authentication.AuthenticationException;
    private sealed class DownloadSource(PeerEndpoint peer, TcpClient client, Stream stream) : IDisposable
    {
        internal long? ResumeOffset { get; init; }
        internal Guid RequestId { get; init; }
        internal PeerEndpoint Peer { get; } = peer;
        internal PeerEndpoint Preferred { get; set; } = peer;
        internal List<PeerEndpoint> Tried { get; set; } = [];
        internal TcpClient Client => client;
        internal Stream Stream => stream;
        public void Dispose() { try { stream.Dispose(); } finally { client.Close(); } }
    }
    // A canceled or failed losing probe is a cleanup concern, not the selected connection.
    // Always observe its task and close any returned stream, even if another loser faults.
    // Keep normal caller cancellation and fatal process errors visible.
    private static bool NonFatalProbeCleanup(Exception ex) =>
        ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException or ThreadAbortException);

    internal static async Task CompleteProbeRaceAsync<T>(CancellationTokenSource race, IEnumerable<Task<T>> pending,
        Func<T, IDisposable?> connection, IDisposable? selected, CancellationToken caller, Action<Exception> report)
    {
        void DisposeOwner(IDisposable? owner)
        {
            try { owner?.Dispose(); }
            catch (Exception ex) when (NonFatalProbeCleanup(ex)) { report(ex); }
        }
        bool finished = false;
        try
        {
            try { race.Cancel(); }
            catch (AggregateException ex) when (ex.Flatten().InnerExceptions.All(NonFatalProbeCleanup)) { report(ex); }
            foreach (var probe in pending)
                try { DisposeOwner(connection(await probe.ConfigureAwait(false))); }
                catch (OperationCanceledException) when (race.IsCancellationRequested) { }
                catch (Exception ex) when (NonFatalProbeCleanup(ex)) { report(ex); }
            caller.ThrowIfCancellationRequested();
            finished = true;
        }
        finally
        {
            if (!finished) DisposeOwner(selected);
        }
    }

    private async Task<DownloadSource?> SelectDownloadSourceAsync(List<PeerEndpoint> remaining, long length, string transferId,
        bool throughRelay, IProgress<FileProgress>? progress, CancellationToken ct, Dictionary<Guid, PeerEndpoint>? reachable = null,
        Dictionary<Guid, HashSet<PeerEndpoint>>? spent = null, long? resumeOffset = null)
    {
        using var race = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var queue = new Queue<PeerEndpoint>(remaining);
        var active = new List<(PeerEndpoint Peer, Task<(DownloadSource? Source, PeerEndpoint? Reached)> Probe)>();
        void StartNext()
        {
            if (queue.Count == 0) return;
            var peer = queue.Dequeue();
            HashSet<PeerEndpoint>? excluded = null;
            spent?.TryGetValue(peer.NodeId, out excluded);
            PeerEndpoint? hint = null;
            if (throughRelay) reachable?.TryGetValue(peer.NodeId, out hint);
            active.Add((peer, OpenDownloadSourceAsync(peer, length, transferId, throughRelay, progress, race.Token, excluded, hint, resumeOffset)));
        }
        DownloadSource? selected = null;
        try
        {
            StartNext(); StartNext();
            while (active.Count > 0)
            {
                var completed = await Task.WhenAny(active.Select(probe => probe.Probe)).ConfigureAwait(false);
                var index = active.FindIndex(probe => probe.Probe == completed);
                var peer = active[index].Peer;
                active.RemoveAt(index);
                (DownloadSource? Source, PeerEndpoint? Reached) result;
                try { result = await completed.ConfigureAwait(false); }
                catch (Exception ex) when (!ct.IsCancellationRequested && (SourceFailure(ex) || ex is Microsoft.Data.Sqlite.SqliteException))
                {
                    logger.LogDebug("File peer probe failed on {Node}: {Type}", peer.NodeId, ex.GetType().Name);
                    result = (null, null);
                }
                if (result.Reached is not null && reachable is not null) reachable[peer.NodeId] = result.Reached;
                selected = result.Source;
                if (selected is not null) return selected;
                remaining.RemoveAll(p => p.NodeId == peer.NodeId);
                StartNext();
            }
            return null;
        }
        finally
        {
            await CompleteProbeRaceAsync(race, active.Select(x => x.Probe), result => result.Source, selected, ct,
                ex => logger.LogDebug("Losing file peer cleanup failed: {Type}", ex.GetType().Name)).ConfigureAwait(false);
        }
    }
    // Do not replace SourceResponseTimeout with a short timeout: an old sender may be
    // hashing a large file before it sends its header. Let one alternate race a slow
    // route instead. Normal fast connections still issue only one file request.
    private static readonly TimeSpan AlternateHeadStart = TimeSpan.FromMilliseconds(750);
    private async Task<(DownloadSource? Source, PeerEndpoint? Reached)> OpenDownloadSourceAsync(PeerEndpoint peer, long length, string transferId,
        bool throughRelay, IProgress<FileProgress>? progress, CancellationToken ct, HashSet<PeerEndpoint>? spent, PeerEndpoint? hint, long? resumeOffset)
    {
        try { faults.ThrowIfBlocked(peer.NodeId); }
        catch (IOException) { return (null, null); }

        IEnumerable<PeerEndpoint> Routes()
        {
            if (hint is not null) yield return hint;
            yield return peer;
            // Look up other interfaces only after the preferred one fails or needs
            // a hedge. A normal, successful route does not touch SQLite for these.
            PeerEndpoint[] alternatives;
            try { alternatives = chatStore.GetAlternatePeerEndpoints(peer, ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested && (SourceFailure(ex) || ex is Microsoft.Data.Sqlite.SqliteException))
            {
                logger.LogDebug("Alternate file routes unavailable on {Node}: {Type}", peer.NodeId, ex.GetType().Name);
                alternatives = [];
            }
            foreach (var other in alternatives) yield return other;
        }
        using var routes = Routes().Distinct().Where(route => spent?.Contains(route) != true)
            .Take(5 - (spent?.Count ?? 0)).GetEnumerator();
        var tried = new List<PeerEndpoint>(5);
        using var race = CancellationTokenSource.CreateLinkedTokenSource(ct);
        async Task<(DownloadSource? Source, bool Reached)> Probe(PeerEndpoint route)
        {
            try
            {
                var source = await OpenDownloadAtAddressAsync(route, length, transferId, throughRelay, progress, race.Token, resumeOffset).ConfigureAwait(false);
                return (source, true); // Includes an authenticated negative reply, useful for relay.
            }
            catch (Exception ex) when (SourceFailure(ex) && !race.IsCancellationRequested)
            {
                logger.LogDebug("File route unavailable on {Node}: {Type}", peer.NodeId, ex.GetType().Name);
                return (null, false);
            }
        }

        var active = new List<(PeerEndpoint Route, Task<(DownloadSource? Source, bool Reached)> Task)>(2);
        var exhausted = false;
        void StartNext()
        {
            if (exhausted) return;
            if (!routes.MoveNext()) { exhausted = true; return; }
            var route = routes.Current;
            active.Add((route, Probe(route)));
        }
        DownloadSource? winner = null;
        PeerEndpoint? negative = null;
        try
        {
            StartNext();
            while (active.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                if (!throughRelay && negative is null && active.Count == 1 && !exhausted)
                {
                    // Do not fan out a relay request: it already searches other nodes.
                    // The previous direct response supplies its proven destination.
                    var first = active[0].Task;
                    using var stagger = CancellationTokenSource.CreateLinkedTokenSource(race.Token);
                    var delay = Task.Delay(AlternateHeadStart, stagger.Token);
                    await Task.WhenAny(first, delay).ConfigureAwait(false);
                    stagger.Cancel();
                    ct.ThrowIfCancellationRequested();
                    if (!first.IsCompleted) StartNext();
                }
                var ready = await Task.WhenAny(active.Select(probe => probe.Task)).ConfigureAwait(false);
                var index = active.FindIndex(probe => probe.Task == ready);
                var route = active[index].Route;
                active.RemoveAt(index);
                var result = await ready.ConfigureAwait(false);
                tried.Add(route);
                if (result.Source is not null)
                {
                    winner = result.Source;
                    // Only exhausted routes and the winner count as spent on a body retry.
                    // Canceled losing probes remain eligible if the winner later truncates.
                    winner.Preferred = peer; winner.Tried = tried;
                    return (winner, route);
                }
                if (result.Reached)
                {
                    negative = route;
                    // The node answered "not available". Prefer a positive sibling already
                    // in flight, but do not hold relay behind a silent socket for minutes.
                    if (active.Count == 0) break;
                    using var grace = CancellationTokenSource.CreateLinkedTokenSource(race.Token);
                    var sibling = active[0].Task;
                    await Task.WhenAny(sibling, Task.Delay(AlternateHeadStart, grace.Token)).ConfigureAwait(false);
                    grace.Cancel();
                    if (!sibling.IsCompleted) break;
                }
                if (negative is null) StartNext();
            }
            return (null, negative);
        }
        finally
        {
            await CompleteProbeRaceAsync(race, active.Select(x => x.Task), result => result.Source, winner, ct,
                ex => logger.LogDebug("Losing file route cleanup failed: {Type}", ex.GetType().Name)).ConfigureAwait(false);
        }
    }

    private async Task<DownloadSource?> OpenDownloadAtAddressAsync(PeerEndpoint peer, long length, string transferId,
        bool throughRelay, IProgress<FileProgress>? progress, CancellationToken ct, long? resumeOffset)
    {
        TcpClient? client = null; Stream? stream = null;
        try
        {
            progress?.Report(new(resumeOffset ?? 0, length, AttachmentPhase.Connecting));
            client = new TcpClient(AddressFamily.InterNetwork);
            var connection = client;
            using var abort = ct.Register(() => connection.Close());
            using var handshake = CancellationTokenSource.CreateLinkedTokenSource(ct); handshake.CancelAfter(TimeSpan.FromSeconds(5));
            using var abortHandshake = handshake.Token.Register(() => connection.Close());
            await client.ConnectAsync(IPAddress.Parse(peer.Address), peer.Port, handshake.Token).ConfigureAwait(false);
            stream = await tls.ConnectAsync(client.GetStream(), handshake.Token).ConfigureAwait(false);
            var identity = await chatStore.GetIdentityAsync(ct).ConfigureAwait(false); var requestId = Guid.NewGuid();
            var messageType = throughRelay ? "FileRelay" : "FileDownload";
            var request = throughRelay ? (object)new FileRelayRequest(transferId, length) : resumeOffset.HasValue
                ? new ResumeFileRequest(transferId, FileResumeBody.Version, resumeOffset.Value) : new FileRequest(transferId);
            await WireProtocol.WriteAsync(stream, wire.Encode(identity.NodeId, messageType, request, requestId), handshake.Token).ConfigureAwait(false);
            handshake.CancelAfter(SourceResponseTimeout(length) + (throughRelay ? RelaySearchAllowance : TimeSpan.Zero));
            var response = await wire.ReadTcpResponseAsync(stream, identity.NodeId, requestId, messageType + "Response", handshake.Token, peer.NodeId).ConfigureAwait(false);
            var header = WireProtocol.Payload<ResumeFileAvailability>(response);
            if (!header.Available || header.Length != length) return null;
            ct.ThrowIfCancellationRequested();
            // Signed literal PayloadJson binds optional fields to this peer/request.
            // An authenticated legacy response may use only the original whole-file body.
            if (header.ResumeVersion is not (0 or FileResumeBody.Version) ||
                (header.ResumeVersion == 0 && header.ResumeOffset != 0) ||
                (header.ResumeVersion == FileResumeBody.Version && (throughRelay || header.ResumeOffset != resumeOffset ||
                    !FileResumeBody.IsValidOffset(header.ResumeOffset, length))))
                throw new InvalidDataException("Phản hồi tải tiếp không khớp yêu cầu.");
            var result = new DownloadSource(peer, client, stream)
            {
                ResumeOffset = header.ResumeVersion == FileResumeBody.Version ? header.ResumeOffset : null,
                RequestId = requestId
            };
            client = null; stream = null;
            return result;
        }
        catch (Exception) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
        finally { try { stream?.Dispose(); } finally { client?.Close(); } }
    }
    private static async Task<bool> VerifyAsync(string path, AttachmentDto file, CancellationToken ct)
    {
        if (!File.Exists(path) || new FileInfo(path).Length != file.FileSize) return false;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return string.Equals(FrameworkIO.Hex(await FrameworkIO.HashAsync(stream, ct)), file.Sha256, StringComparison.OrdinalIgnoreCase);
    }
}
