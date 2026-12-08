using System.Security.Cryptography;
using System.Text.Json;
using LanChat.Application;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LanChat.Infrastructure;

internal sealed partial class SharedFolderService(NodeOptions options, ChatStore store, WireProtocol wire, ClusterTls tls,
    FaultInjection faults, ILogger<SharedFolderService> logger) : ISharedFolderService
{
    private readonly SemaphoreSlim _cacheGate = new(1);
    private readonly SemaphoreSlim _serveSlots = new(2);
    private readonly object _servingGate = new();
    private readonly Dictionary<Guid, HashSet<CancellationTokenSource>> _serving = new();

    public Task<SharedFolder[]> ListAsync(Guid conversationId, CancellationToken ct = default) =>
        Task.FromResult(store.ListSharedFolders(conversationId, ct));

    public async Task ShareAsync(Guid conversationId, string source, CancellationToken ct = default)
    {
        var path = SharedFolderPaths.LocalPath(source);
        var data = SharedFolderPaths.LocalPath(options.DataDirectory);
        if (SharedFolderPaths.Within(path, data) || SharedFolderPaths.Within(data, path) || path == Path.GetPathRoot(path))
            throw new ArgumentException("Chọn một thư mục bên ngoài vùng dữ liệu LanChat.");
        var name = Path.GetFileName(path);
        PeerFileTransferService.ValidateFolderSegment(name);
        using var root = SharedFolderPaths.OpenDirectory(path);
        await store.CreateSharedFolderAsync(conversationId, new(path, root.Identity), name, ct).ConfigureAwait(false);
    }

    public async Task RevokeAsync(Guid conversationId, SharedFolderId id, CancellationToken ct = default)
    {
        await store.RevokeSharedFolderAsync(conversationId, id, ct).ConfigureAwait(false);
        lock (_servingGate)
            if (_serving.TryGetValue(id.ShareId, out var active))
                foreach (var session in active) session.Cancel();
    }

    public Task SetPinnedAsync(Guid conversationId, SharedFolderId id, bool pinned, CancellationToken ct = default) =>
        store.PinSharedFolderAsync(conversationId, id, pinned, ct);

    public async Task ClearCachedCopyAsync(Guid conversationId, SharedFolderId id, CancellationToken ct = default)
    {
        await _cacheGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await store.ClearSharedFolderAsync(conversationId, id, false, ct).ConfigureAwait(false);
            await CleanupLockedAsync(ct).ConfigureAwait(false);
        }
        finally { _cacheGate.Release(); }
    }

    public async Task<SharedFolderOpenResult> OpenAsync(Guid conversationId, SharedFolderId id, IProgress<FileProgress>? progress = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var grant = store.GetSharedFolder(conversationId, id, ct);
        if (grant is null || grant.Revoked) return new(SharedFolderOpenStatus.Revoked);
        if (grant.Folder.IsOwner)
        {
            var source = store.GetSharedFolderSource(id.ShareId, ct) ?? throw new IOException("Thư mục nguồn không còn khả dụng.");
            using var root = SharedFolderPaths.OpenDirectory(source.Path, identity: source.RootIdentity);
            return new(SharedFolderOpenStatus.Source, source.Path);
        }
        await _cacheGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await CleanupLockedAsync(ct).ConfigureAwait(false);
            return await RefreshAsync(grant, progress, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsFolderFailure(ex) && !ct.IsCancellationRequested)
        {
            logger.LogDebug("Shared folder update ended with {ErrorType}", ex.GetType().Name);
            grant = store.GetSharedFolder(conversationId, id, ct);
            if (grant is null || grant.Revoked) return new(SharedFolderOpenStatus.Revoked);
            return await VerifyCachedCopyAsync(grant, progress, ct).ConfigureAwait(false);
        }
        catch (Exception) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
        finally { _cacheGate.Release(); }
    }

    public bool CanLaunch(Guid conversationId, SharedFolderId id, string path, CancellationToken ct = default)
    {
        var grant = store.GetSharedFolder(conversationId, id, ct);
        if (grant is null || grant.Revoked) return false;
        var currentPath = grant.Folder.IsOwner
            ? store.GetSharedFolderSource(id.ShareId, ct)?.Path
            : GetCachedPath(grant);
        return string.Equals(path, currentPath, StringComparison.OrdinalIgnoreCase);
    }

    private string GenerationPath(SharedFolderId id, Guid generation) =>
        Path.Combine(options.DataDirectory, "SharedFolders", id.OwnerNodeId.ToString("N"), id.ShareId.ToString("N"), generation.ToString("N"));

    private string? GetCachedPath(ChatStore.FolderGrant grant)
    {
        if (grant.Generation is not Guid generation) return null;
        var path = GenerationPath(grant.Folder.Id, generation);
        try { using var verified = SharedFolderPaths.OpenDirectory(path); return path; }
        catch (Exception ex) when (IsFolderFailure(ex)) { return null; }
    }

    private async Task<SharedFolderOpenResult> VerifyCachedCopyAsync(ChatStore.FolderGrant grant, IProgress<FileProgress>? progress, CancellationToken ct)
    {
        if (grant.Generation is not Guid generation) return new(SharedFolderOpenStatus.NotDownloaded);
        var updated = grant.Folder.UpdatedAt;
        if (GetCachedPath(grant) is not string path) return new(SharedFolderOpenStatus.CachedUnverified, UpdatedAt: updated);
        try
        {
            var expected = store.GetFolderGenerationFingerprint(grant.Folder.Id, generation, ct);
            progress?.Report(new(0, 0, AttachmentPhase.Verifying));
            using var root = SharedFolderPaths.OpenDirectory(path);
            var tree = await CaptureAsync(new(path, root.Identity), grant.Folder.Name, hash: expected is not null, ct).ConfigureAwait(false);
            if (store.GetSharedFolder(grant.Folder.ConversationId, grant.Folder.Id, ct) is not { Revoked: false })
                return new(SharedFolderOpenStatus.Revoked);
            MarkCachedTreeReadOnly(path, tree.Manifest, ct);
            var status = expected is null ? SharedFolderOpenStatus.CachedUnverified :
                FolderFingerprint(tree.Manifest) == expected ? SharedFolderOpenStatus.Cached : SharedFolderOpenStatus.CachedChanged;
            return new(status, path, updated);
        }
        catch (Exception ex) when (IsFolderFailure(ex) && !ct.IsCancellationRequested)
        { return new(SharedFolderOpenStatus.CachedUnverified, UpdatedAt: updated); }
    }

    internal async Task<bool> CleanupAsync(CancellationToken ct)
    {
        await _cacheGate.WaitAsync(ct).ConfigureAwait(false);
        try { return await CleanupLockedAsync(ct).ConfigureAwait(false); }
        finally { _cacheGate.Release(); }
    }

    private async Task<bool> CleanupLockedAsync(CancellationToken ct)
    {
        var needsRetry = false;
        foreach (var row in store.GetUnusedFolderGenerations(ct))
        {
            ct.ThrowIfCancellationRequested();
            if (SharedFolderPaths.TryDeleteTree(GenerationPath(row.Share, row.Id)))
                await store.RemoveFolderGenerationAsync(row.Id, ct).ConfigureAwait(false);
            else needsRetry = true;
        }
        return needsRetry;
    }

    private static string FolderFingerprint(FolderManifest manifest)
    {
        var canonical = new FolderManifest(manifest.Name, manifest.Directories.OrderBy(path => path, StringComparer.Ordinal).ToArray(),
            manifest.Files.OrderBy(file => file.RelativePath, StringComparer.Ordinal)
                .Select(file => file with { Sha256 = file.Sha256.ToLowerInvariant(), FileKey = null }).ToArray());
        return "v1:" + FrameworkIO.Hex(FrameworkIO.Hash(JsonSerializer.SerializeToUtf8Bytes(canonical)));
    }

    private static void MarkCachedTreeReadOnly(string path, FolderManifest manifest, CancellationToken ct)
    {
        foreach (var file in manifest.Files)
        {
            ct.ThrowIfCancellationRequested();
            SharedFolderPaths.MarkReadOnly(SharedFolderPaths.Child(path, file.RelativePath), directory: false);
        }
        foreach (var directory in manifest.Directories)
        {
            ct.ThrowIfCancellationRequested();
            SharedFolderPaths.MarkReadOnly(SharedFolderPaths.Child(path, directory), directory: true);
        }
        ct.ThrowIfCancellationRequested();
        SharedFolderPaths.MarkReadOnly(path, directory: true);
    }

    private static bool IsFolderFailure(Exception ex) => ex is IOException or UnauthorizedAccessException or InvalidDataException
        or ArgumentException or System.Net.Sockets.SocketException or System.Security.Authentication.AuthenticationException
        or OperationCanceledException or ObjectDisposedException or FormatException or System.Text.Json.JsonException or CryptographicException;

    private sealed record SourceTree(FolderManifest Manifest, string[] Stamps);

    private static async Task<SourceTree> CaptureAsync(ChatStore.FolderSource source, string name, bool hash, CancellationToken ct)
    {
        using var held = SharedFolderPaths.OpenDirectory(source.Path, identity: source.RootIdentity);
        var dirs = new List<string>();
        var files = new List<(FolderFile File, string Stamp)>();
        var pending = new Stack<string>();
        pending.Push("");
        long total = 0;
        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var prefix = pending.Pop();
            var path = prefix.Length == 0 ? source.Path : SharedFolderPaths.Child(source.Path, prefix);
            using var directory = SharedFolderPaths.OpenDirectory(path);
            foreach (var entry in new DirectoryInfo(path).EnumerateFileSystemInfos())
            {
                ct.ThrowIfCancellationRequested();
                if (dirs.Count + files.Count >= PeerFileTransferService.MaxFolderEntries)
                    throw new InvalidDataException("Thư mục chia sẻ vượt giới hạn số mục.");
                var relative = prefix.Length == 0 ? entry.Name : prefix + "/" + entry.Name;
                var child = SharedFolderPaths.Child(source.Path, relative);
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Nguồn chứa liên kết hệ thống.");
                if (entry is DirectoryInfo)
                {
                    dirs.Add(relative);
                    pending.Push(relative);
                    continue;
                }
                using var input = SharedFolderPaths.Read(child);
                var length = input.Stream.Length;
                if (length > PeerFileTransferService.MaxFolderBytes - total) throw new InvalidDataException("Thư mục chia sẻ vượt 20 GiB.");
                total += length;
                var digest = hash ? FrameworkIO.Hex(await FrameworkIO.HashAsync(input.Stream, ct).ConfigureAwait(false)).ToLowerInvariant() : "";
                files.Add((new(relative, length, digest), input.Stamp));
            }
        }
        var sorted = files.OrderBy(file => file.File.RelativePath, StringComparer.Ordinal).ToArray();
        var manifest = new FolderManifest(name, dirs.OrderBy(x => x, StringComparer.Ordinal).ToArray(), sorted.Select(x => x.File).ToArray());
        if (hash) PeerFileTransferService.ValidateManifest(manifest, name);
        return new(manifest, sorted.Select(x => x.Stamp).ToArray());
    }
}

internal sealed class SharedFolderMaintenance(SharedFolderService folders, ChatStore store, ILogger<SharedFolderMaintenance> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var repaired = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!repaired)
                {
                    await store.RepairSharedFolderNoticesAsync(stoppingToken).ConfigureAwait(false);
                    repaired = true;
                }
                // Only retry tracked, retired copies. A quiet store never triggers another sweep.
                for (var delay = 1; await folders.CleanupAsync(stoppingToken).ConfigureAwait(false) && delay <= 16; delay *= 2)
                    await Task.Delay(TimeSpan.FromSeconds(delay), stoppingToken).ConfigureAwait(false);
                await store.WaitForSharedFolderCleanupAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                logger.LogWarning("Shared folder maintenance deferred: {ErrorType}", ex.GetType().Name);
                await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken).ConfigureAwait(false);
            }
        }
    }
}
