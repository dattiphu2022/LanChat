using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using LanChat.Application;
using LanChat.Domain;
using Microsoft.Extensions.Logging;

namespace LanChat.Infrastructure;

internal sealed partial class SharedFolderService
{
    internal const string ReadRequest = "SharedFolderRead";
    private const string ChallengeFrame = "SharedFolderChallenge", ProofFrame = "SharedFolderProof", ReadyFrame = "SharedFolderReady",
        WantFrame = "SharedFolderWant", CompleteFrame = "SharedFolderComplete";

    internal sealed record Hello(Guid Conversation, Guid Share, Guid Owner, Guid Recipient, Guid RecipientUser);
    internal sealed record Transcript(Hello Hello, Guid Request, Guid Nonce);
    internal sealed record Signed<T>(T Body, string Signature);
    private sealed record Header(Transcript Session, bool Revoked, int Size, string Hash, string? Key);
    private sealed record Wanted(Transcript Session, string Hash, int[] Indices);
    private sealed record Completed(Transcript Session, string Hash);

    private Signed<T> Sign<T>(string purpose, T value) => new(value, store.SignSharedFolder(purpose, value));
    private T Verify<T>(string purpose, NetworkEnvelope frame, DevicePublicKeys keys)
    {
        var signed = WireProtocol.Payload<Signed<T>>(frame);
        DeviceIdentity.Verify(options.ClusterId, "shared-folder/" + purpose, signed.Body, keys, signed.Signature);
        return signed.Body;
    }

    internal async Task ServeAsync(Stream stream, NetworkEnvelope request, Guid localNode, Action abort, CancellationToken ct, Action activity)
    {
        try { await ServeCoreAsync(stream, request, localNode, abort, ct, activity).ConfigureAwait(false); }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested) logger.LogDebug("Shared folder read ended with {ErrorType}", ex.GetType().Name);
        }
    }

    private async Task ServeCoreAsync(Stream stream, NetworkEnvelope request, Guid localNode, Action abort, CancellationToken ct, Action activity)
    {
        var hello = WireProtocol.Payload<Hello>(request);
        if (hello.Owner != localNode || hello.Recipient != request.SourceNodeId || hello.Share == Guid.Empty || hello.Conversation == Guid.Empty)
            throw new InvalidDataException("Yêu cầu thư mục không hợp lệ.");
        var keys = store.SharedFolderDeviceKeys(hello.Recipient, hello.RecipientUser, ct)
            ?? throw new InvalidDataException("Thiết bị chưa được xác minh.");
        var session = new Transcript(hello, request.RequestId, Guid.NewGuid());
        using var auth = CancellationTokenSource.CreateLinkedTokenSource(ct);
        auth.CancelAfter(TimeSpan.FromSeconds(10));
        NetworkEnvelope proof;
        using (auth.Token.Register(abort))
        {
            await SendAsync(stream, localNode, ChallengeFrame, request.RequestId, Sign("challenge", session), auth.Token).ConfigureAwait(false);
            proof = await ReadRequestAsync(stream, localNode, hello.Recipient, ProofFrame, auth.Token).ConfigureAwait(false);
            if (Verify<Transcript>("proof", proof, keys) != session) throw new InvalidDataException("Phiên đọc thư mục không hợp lệ.");
        }

        if (!_serveSlots.Wait(0, ct)) throw new IOException("Máy nguồn đang bận.");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var close = lifetime.Token.Register(abort);
        byte[]? key = null;
        try
        {
            lock (_servingGate)
            {
                if (!_serving.TryGetValue(hello.Share, out var active)) _serving[hello.Share] = active = [];
                active.Add(lifetime);
            }
            var token = lifetime.Token;
            var share = new SharedFolderId(localNode, hello.Share);
            var grant = store.GetSharedFolder(hello.Conversation, share, token);
            if (grant is null || !grant.Folder.IsOwner || grant.RecipientNodeId != hello.Recipient || grant.RecipientUserId != hello.RecipientUser)
                throw new InvalidDataException("Không có quyền đọc thư mục.");
            if (grant.Revoked)
            {
                await SendAsync(stream, localNode, ReadyFrame, proof.RequestId,
                    Sign("ready", new Header(session, true, 0, "", null)), token).ConfigureAwait(false);
                return;
            }

            var source = store.GetSharedFolderSource(hello.Share, token) ?? throw new IOException("Thư mục nguồn không còn khả dụng.");
            using var root = SharedFolderPaths.OpenDirectory(source.Path, identity: source.RootIdentity);
            var tree = await CaptureAsync(source, grant.Folder.Name, hash: true, token).ConfigureAwait(false);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(tree.Manifest);
            if (bytes.Length > PeerFileTransferService.MaxManifestBytes) throw new InvalidDataException("Danh sách thư mục quá lớn.");
            var hash = FrameworkIO.Hex(FrameworkIO.Hash(bytes));
            key = FrameworkIO.RandomBytes(DeviceIdentity.KeyBytes);
            var wrapped = DeviceIdentity.Seal(key, [(hello.RecipientUser, keys)], KeyContext(session));
            await SendAsync(stream, localNode, ReadyFrame, proof.RequestId,
                Sign("ready", new Header(session, false, bytes.Length, hash, wrapped)), token).ConfigureAwait(false);
            activity();
            using (var input = new MemoryStream(bytes, writable: false))
                await FileTransferCrypto.WriteAsync(input, stream, bytes.Length, hash, key, token, activity).ConfigureAwait(false);

            NetworkEnvelope want;
            using (var wait = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                // The receiver may hash a previous generation before requesting changed files.
                wait.CancelAfter(TimeSpan.FromMinutes(5));
                using var abortWait = wait.Token.Register(abort);
                want = await ReadRequestAsync(stream, localNode, hello.Recipient, WantFrame, wait.Token).ConfigureAwait(false);
            }
            var requested = Verify<Wanted>("want", want, keys);
            if (requested.Session != session || requested.Hash != hash || requested.Indices is null ||
                requested.Indices.Length > tree.Manifest.Files.Length || requested.Indices.Distinct().Count() != requested.Indices.Length ||
                requested.Indices.Any(index => index < 0 || index >= tree.Manifest.Files.Length))
                throw new InvalidDataException("Yêu cầu nội dung thư mục không hợp lệ.");

            activity();
            foreach (var index in requested.Indices)
            {
                token.ThrowIfCancellationRequested();
                var file = tree.Manifest.Files[index];
                using var input = SharedFolderPaths.Read(SharedFolderPaths.Child(source.Path, file.RelativePath));
                if (input.Stamp != tree.Stamps[index]) throw new IOException("Nguồn đã thay đổi trong lúc cập nhật.");
                var fileKey = EntryKey(key, index);
                try { await FileTransferCrypto.WriteAsync(input.Stream, stream, file.FileSize, file.Sha256, fileKey, token, activity).ConfigureAwait(false); }
                finally { Array.Clear(fileKey, 0, fileKey.Length); }
            }
            var current = await CaptureAsync(source, grant.Folder.Name, hash: false, token).ConfigureAwait(false);
            if (!current.Stamps.SequenceEqual(tree.Stamps) || !current.Manifest.Directories.SequenceEqual(tree.Manifest.Directories) ||
                !current.Manifest.Files.Select(f => f.RelativePath).SequenceEqual(tree.Manifest.Files.Select(f => f.RelativePath)) ||
                store.GetSharedFolder(hello.Conversation, share, token) is not { Revoked: false })
                throw new IOException("Nguồn đã thay đổi trong lúc cập nhật.");
            await SendAsync(stream, localNode, CompleteFrame, want.RequestId, Sign("complete", new Completed(session, hash)), token).ConfigureAwait(false);
            logger.LogDebug("Shared folder served {Entries} entries", requested.Indices.Length);
        }
        finally
        {
            if (key is not null) Array.Clear(key, 0, key.Length);
            lock (_servingGate)
                if (_serving.TryGetValue(hello.Share, out var active) && active.Remove(lifetime) && active.Count == 0)
                    _serving.Remove(hello.Share);
            _serveSlots.Release();
        }
    }

    private async Task<SharedFolderOpenResult> RefreshAsync(ChatStore.FolderGrant grant, IProgress<FileProgress>? progress, CancellationToken ct)
    {
        var local = await store.GetIdentityAsync(ct).ConfigureAwait(false);
        var id = grant.Folder.Id;
        var keys = store.SharedFolderDeviceKeys(id.OwnerNodeId, grant.OwnerUserId, ct) ?? throw new IOException("Chưa xác minh máy nguồn.");
        var preferred = (await store.GetPeerEndpointsAsync(ct).ConfigureAwait(false)).FirstOrDefault(peer => peer.NodeId == id.OwnerNodeId)
            ?? throw new IOException("Máy nguồn chưa kết nối.");
        faults.ThrowIfBlocked(id.OwnerNodeId);
        foreach (var endpoint in new[] { preferred }.Concat(store.GetAlternatePeerEndpoints(preferred, ct)))
        {
            var client = new TcpClient(AddressFamily.InterNetwork);
            Stream stream;
            using var connect = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connect.CancelAfter(TimeSpan.FromSeconds(5));
            using (connect.Token.Register(client.Close))
            {
                try
                {
                    progress?.Report(new(0, 0, AttachmentPhase.Connecting));
                    await client.ConnectAsync(IPAddress.Parse(endpoint.Address), endpoint.Port, connect.Token).ConfigureAwait(false);
                    stream = await tls.ConnectAsync(client.GetStream(), connect.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (IsFolderFailure(ex))
                {
                    client.Close();
                    ct.ThrowIfCancellationRequested();
                    continue;
                }
            }
            using (client)
            using (stream)
            using (var round = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                // Bound stalled/initial control work, not the total duration of a healthy folder.
                void Activity() => round.CancelAfter(TimeSpan.FromMinutes(30));
                round.CancelAfter(PeerFileTransferService.FilePreparationLimit);
                using var abort = round.Token.Register(client.Close);
                var authenticated = false;
                try
                {
                    return await PullAsync(grant, local, keys, stream, client.Close, () => authenticated = true, progress, round.Token, Activity)
                        .ConfigureAwait(false);
                }
                catch (Exception) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
                catch (Exception ex) when (!authenticated && IsFolderFailure(ex)) { }
            }
        }
        throw new IOException("Máy nguồn chưa kết nối.");
    }

    private async Task<SharedFolderOpenResult> PullAsync(ChatStore.FolderGrant grant, NodeIdentity local, DevicePublicKeys keys,
        Stream stream, Action abort, Action authenticated, IProgress<FileProgress>? progress, CancellationToken ct, Action activity)
    {
        var id = grant.Folder.Id;
        var hello = new Hello(grant.Folder.ConversationId, id.ShareId, id.OwnerNodeId, local.NodeId, local.UserId);
        var request = Guid.NewGuid();
        await SendAsync(stream, local.NodeId, ReadRequest, request, hello, ct).ConfigureAwait(false);
        Transcript session;
        using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            handshake.CancelAfter(TimeSpan.FromSeconds(10));
            using var close = handshake.Token.Register(abort);
            var challenge = await wire.ReadTcpResponseAsync(stream, local.NodeId, request, ChallengeFrame, handshake.Token, id.OwnerNodeId).ConfigureAwait(false);
            session = Verify<Transcript>("challenge", challenge, keys);
            if (session.Hello != hello || session.Request != request || session.Nonce == Guid.Empty)
                throw new InvalidDataException("Phiên đọc thư mục không khớp.");
        }
        authenticated();
        var proof = Guid.NewGuid();
        await SendAsync(stream, local.NodeId, ProofFrame, proof, Sign("proof", session), ct).ConfigureAwait(false);
        var ready = await wire.ReadTcpResponseAsync(stream, local.NodeId, proof, ReadyFrame, ct, id.OwnerNodeId).ConfigureAwait(false);
        var header = Verify<Header>("ready", ready, keys);
        activity();
        if (header.Session != session) throw new InvalidDataException("Phiên đọc thư mục không khớp.");
        if (header.Revoked)
        {
            await store.ClearSharedFolderAsync(hello.Conversation, id, true, ct).ConfigureAwait(false);
            await CleanupLockedAsync(ct).ConfigureAwait(false);
            return new(SharedFolderOpenStatus.Revoked);
        }
        if (header.Size is < 1 or > PeerFileTransferService.MaxManifestBytes || header.Hash is not { Length: 64 } ||
            !header.Hash.All(Uri.IsHexDigit) || header.Key is not { Length: > 0 and < 8192 })
            throw new InvalidDataException("Danh sách thư mục không hợp lệ.");
        var key = store.OpenSharedFolderKey(header.Key, local.UserId, KeyContext(session));
        if (key is not { Length: DeviceIdentity.KeyBytes }) throw new InvalidDataException("Khóa phiên đọc không hợp lệ.");
        try
        {
            using var payload = new MemoryStream(header.Size);
            await FileTransferCrypto.ReadAsync(stream, payload, header.Size, header.Hash, key, new ActivityProgress(activity), abort, ct).ConfigureAwait(false);
            payload.Position = 0;
            var manifest = await JsonSerializer.DeserializeAsync<FolderManifest>(payload, cancellationToken: ct).ConfigureAwait(false)
                ?? throw new InvalidDataException("Thiếu danh sách thư mục.");
            PeerFileTransferService.ValidateManifest(manifest, grant.Folder.Name);
            return await StageAsync(grant, local.NodeId, session, header.Hash, manifest, key, keys, stream, abort, progress, ct, activity).ConfigureAwait(false);
        }
        finally { Array.Clear(key, 0, key.Length); }
    }

    private async Task<SharedFolderOpenResult> StageAsync(ChatStore.FolderGrant grant, Guid node, Transcript session, string hash,
        FolderManifest manifest, byte[] key, DevicePublicKeys device, Stream stream, Action abort, IProgress<FileProgress>? progress, CancellationToken ct, Action activity)
    {
        var bytes = manifest.Files.Sum(f => f.FileSize);
        if (new DriveInfo(Path.GetPathRoot(options.DataDirectory)!).AvailableFreeSpace < bytes + 64L * 1024 * 1024)
            throw new IOException("Không đủ dung lượng để cập nhật thư mục.");
        var id = grant.Folder.Id;
        var generation = Guid.NewGuid();
        var target = GenerationPath(id, generation);
        // A v4 sender allows five minutes after the manifest for our signed Want.
        // Local cache reuse is only an optimization: cap it well below that deadline.
        using var reuseBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        reuseBudget.CancelAfter(TimeSpan.FromMinutes(2));
        await store.ReserveFolderGenerationAsync(id, generation, bytes, ct).ConfigureAwait(false);
        var previous = GetCachedPath(grant);
        var published = false;
        try
        {
            using (SharedFolderPaths.OpenDirectory(target, create: true)) { }
            long copied = 0;
            progress?.Report(new(0, bytes, AttachmentPhase.Preparing));
            var missing = await PlanMissingFilesAsync(manifest.Files.Length, ct, reuseBudget.Token,
                (index, token) => previous is null ? Task.FromResult(false) : TryReuseAsync(previous, target, manifest.Files[index], token),
                index =>
                {
                    copied += manifest.Files[index].FileSize;
                    activity();
                    progress?.Report(new(copied, bytes));
                }).ConfigureAwait(false);
            reuseBudget.CancelAfter(Timeout.InfiniteTimeSpan);
            var want = Guid.NewGuid();
            await SendAsync(stream, node, WantFrame, want, Sign("want", new Wanted(session, hash, missing.ToArray())), ct).ConfigureAwait(false);
            activity();
            foreach (var index in missing)
            {
                var file = manifest.Files[index];
                var path = SharedFolderPaths.Child(target, file.RelativePath);
                // Build only the parent needed for this item; thousands of optional empty
                // directories need not delay the signed Want sent to a legacy sender.
                using var parent = SharedFolderPaths.OpenDirectory(Path.GetDirectoryName(path)!, create: true);
                using var output = SharedFolderPaths.CreateFile(path);
                var fileKey = EntryKey(key, index);
                try
                {
                    var offset = copied;
                    // Deadline renewal must work even without a visible progress consumer.
                    var report = new ActivityProgress(activity, progress is null ? null : new OffsetProgress(progress, offset, bytes));
                    await FileTransferCrypto.ReadAsync(stream, output.Stream, file.FileSize, file.Sha256, fileKey, report, abort, ct).ConfigureAwait(false);
                    await output.Stream.FlushAsync(ct).ConfigureAwait(false);
                }
                finally { Array.Clear(fileKey, 0, fileKey.Length); }
                copied += file.FileSize;
            }
            var complete = await wire.ReadTcpResponseAsync(stream, node, want, CompleteFrame, ct, id.OwnerNodeId).ConfigureAwait(false);
            if (Verify<Completed>("complete", complete, device) != new Completed(session, hash))
                throw new InvalidDataException("Máy nguồn chưa xác nhận xong.");
            foreach (var directory in manifest.Directories.OrderBy(value => value.Count(c => c == '/')))
            {
                ct.ThrowIfCancellationRequested();
                using var created = SharedFolderPaths.OpenDirectory(SharedFolderPaths.Child(target, directory), create: true);
            }
            using (SharedFolderPaths.OpenDirectory(target)) MarkCachedTreeReadOnly(target, manifest, ct);
            var updated = DateTimeOffset.UtcNow;
            published = await store.PublishFolderGenerationAsync(grant.Folder.ConversationId, id, generation, FolderFingerprint(manifest), updated, ct)
                .ConfigureAwait(false);
            if (!published) return new(SharedFolderOpenStatus.Revoked);
            store.RequestSharedFolderCleanup();
            logger.LogDebug("Shared folder updated: {Entries} entries and {Bytes} bytes", manifest.Files.Length, bytes);
            return new(SharedFolderOpenStatus.Updated, target, updated);
        }
        finally
        {
            if (!published) store.RequestSharedFolderCleanup();
        }
    }

    internal static async Task<List<int>> PlanMissingFilesAsync(int count, CancellationToken caller, CancellationToken reuseBudget,
        Func<int, CancellationToken, Task<bool>> tryReuse, Action<int> reused)
    {
        var missing = new List<int>();
        for (int i = 0; i < count; i++)
        {
            caller.ThrowIfCancellationRequested();
            bool accepted = false;
            if (!reuseBudget.IsCancellationRequested)
                try { accepted = await tryReuse(i, reuseBudget).ConfigureAwait(false); }
                catch (OperationCanceledException) when (reuseBudget.IsCancellationRequested && !caller.IsCancellationRequested) { }
            caller.ThrowIfCancellationRequested();
            if (accepted) reused(i);
            else missing.Add(i);
        }
        return missing;
    }

    internal static async Task<bool> TryReuseAsync(string previous, string target, FolderFile file, CancellationToken ct,
        Func<Stream, Stream, CancellationToken, Task<byte[]>>? copyAndHash = null)
    {
        SharedFolderPaths.FileLease input;
        try { input = SharedFolderPaths.Read(SharedFolderPaths.Child(previous, file.RelativePath)); }
        catch (Exception ex) when (IsFolderFailure(ex) && !ct.IsCancellationRequested) { return false; }
        using (input)
        {
            if (input.Stream.Length != file.FileSize) return false;
            var path = SharedFolderPaths.Child(target, file.RelativePath);
            using var parent = SharedFolderPaths.OpenDirectory(Path.GetDirectoryName(path)!, create: true);
            bool created = false, accepted = false;
            try
            {
                bool matches;
                using (var output = SharedFolderPaths.CreateFile(path))
                {
                    created = true;
                    var digest = await (copyAndHash is null ? FrameworkIO.CopyAndHashAsync(input.Stream, output.Stream, ct) : copyAndHash(input.Stream, output.Stream, ct)).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    matches = string.Equals(FrameworkIO.Hex(digest), file.Sha256, StringComparison.OrdinalIgnoreCase);
                }
                accepted = matches;
                return accepted;
            }
            finally
            {
                // A timed-out or mismatched speculative copy must not occupy the path
                // that the verified network receive will use. Never delete outside staging.
                if (created && !accepted && !SharedFolderPaths.TryDeleteFile(path))
                    throw new IOException("Could not clear incomplete staged folder file.");
            }
        }
    }

    internal sealed class ActivityProgress(Action activity, IProgress<FileProgress>? progress = null) : IProgress<FileProgress>
    {
        public void Report(FileProgress value)
        {
            activity();
            progress?.Report(value);
        }
    }

    private sealed class OffsetProgress(IProgress<FileProgress> progress, long offset, long total) : IProgress<FileProgress>
    {
        public void Report(FileProgress value) => progress.Report(new(offset + value.Completed, total, value.Phase));
    }

    private static byte[] EntryKey(byte[] key, int index) => FrameworkIO.Hmac(key, Encoding.ASCII.GetBytes("LanChat/shared-folder/entry/" +
        index.ToString(System.Globalization.CultureInfo.InvariantCulture)));
    private byte[] KeyContext(Transcript value) => Encoding.ASCII.GetBytes($"LanChat/shared-folder/{options.ClusterId:N}/{value.Request:N}/{value.Nonce:N}");

    private Task SendAsync(Stream stream, Guid node, string type, Guid request, object payload, CancellationToken ct) =>
        WireProtocol.WriteAsync(stream, wire.Encode(node, type, payload, request), ct);

    private async Task<NetworkEnvelope> ReadRequestAsync(Stream stream, Guid node, Guid expected, string type, CancellationToken ct)
    {
        var frame = await wire.ReadTcpRequestAsync(stream, node, ct).ConfigureAwait(false);
        if (frame.SourceNodeId != expected || frame.MessageType != type) throw new InvalidDataException("Sai yêu cầu của phiên đọc thư mục.");
        return frame;
    }
}
