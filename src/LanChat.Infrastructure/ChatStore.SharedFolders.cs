using LanChat.Application;
using LanChat.Domain;

namespace LanChat.Infrastructure;

public sealed partial class ChatStore
{
    private const string SharedFolderNotice = "Thư mục chia sẻ đã thay đổi. Cần phiên bản LanChat hỗ trợ để mở mục Các thư mục luôn được chia sẻ.";
    private const string SharedFolderProjection = "SharedFolders";
    private const long SharedFolderCacheLimit = 40L * 1024 * 1024 * 1024;
    private readonly SemaphoreSlim _sharedFolderCleanup = new(0, 1);

    internal sealed record FolderGrant(SharedFolder Folder, Guid OwnerUserId, Guid RecipientNodeId, Guid RecipientUserId, Guid? Generation, bool Revoked);
    internal sealed record FolderSource(string Path, string RootIdentity);
    internal sealed record FolderGeneration(SharedFolderId Share, Guid Id);

    internal void RequestSharedFolderCleanup()
    {
        try { _sharedFolderCleanup.Release(); }
        catch (SemaphoreFullException) { }
    }

    internal Task WaitForSharedFolderCleanupAsync(CancellationToken ct) => _sharedFolderCleanup.WaitAsync(ct);

    internal DevicePublicKeys? SharedFolderDeviceKeys(Guid node, Guid user, CancellationToken ct)
    {
        using var db = database.Open(ct);
        return db.Exists<LocalSettings>("NodeId=$0 AND UserId=$1", node, user) ||
            db.Scalar("SELECT EXISTS(SELECT 1 FROM TrustedDevices WHERE NodeId=$0 AND UserId=$1)", node, user) != 0
            ? FindDeviceKeys(db, user) : null;
    }

    internal string SignSharedFolder<T>(string purpose, T value) => Device.Sign(options.ClusterId, "shared-folder/" + purpose, value);
    internal byte[]? OpenSharedFolderKey(string envelope, Guid user, byte[] context) =>
        Device.Open(DeviceIdentity.ParseEnvelope(envelope), user, context);

    internal Task CreateSharedFolderAsync(Guid conversation, FolderSource source, string name, CancellationToken ct) => WriteAsync(async db =>
    {
        var local = db.Required<LocalSettings>();
        var other = db.One<ConversationMember>("ConversationId=$0 AND UserId<>$1 LIMIT 1", conversation, local.UserId);
        if (other is null || !db.Exists<Conversation>("Id=$0 AND Kind=$1", conversation, ConversationKind.Direct) ||
            !db.Exists<ConversationMember>("ConversationId=$0 AND UserId=$1", conversation, local.UserId) ||
            DirectConversation.GetId(options.ClusterId, local.UserId, other.UserId) != conversation)
            throw new InvalidOperationException("Chỉ chia sẻ thư mục trong chat riêng.");
        using var lookup = db.Command("SELECT NodeId FROM TrustedDevices WHERE UserId=$0", other.UserId);
        if (lookup.ExecuteScalar() is not string node || !Guid.TryParse(node, out var recipientNode))
            throw new InvalidOperationException("Chưa có khóa thiết bị của người nhận.");
        var id = Guid.NewGuid();
        db.Execute("INSERT INTO SharedFolderSources VALUES ($0,$1,$2)", id, source.Path, source.RootIdentity);
        await EmitSharedFolderNoticeAsync(db, local, conversation, other.UserId, new(id, recipientNode, name, false), ct).ConfigureAwait(false);
        return true;
    }, ct);

    internal Task RevokeSharedFolderAsync(Guid conversation, SharedFolderId id, CancellationToken ct) => WriteAsync(async db =>
    {
        var local = db.Required<LocalSettings>();
        var grant = ReadSharedFolder(db, local, conversation, id);
        if (grant is null || !grant.Folder.IsOwner) throw new InvalidOperationException("Chỉ chủ thư mục mới được ngừng chia sẻ.");
        if (grant.Revoked) return false;
        await EmitSharedFolderNoticeAsync(db, local, conversation, grant.RecipientUserId,
            new(id.ShareId, grant.RecipientNodeId, grant.Folder.Name, true), ct).ConfigureAwait(false);
        db.Execute("DELETE FROM SharedFolderSources WHERE ShareId=$0", id.ShareId);
        return true;
    }, ct);

    private async Task EmitSharedFolderNoticeAsync(ChatDbContext db, LocalSettings local, Guid conversation, Guid other,
        SharedFolderChange change, CancellationToken ct)
    {
        var sender = db.Required<LocalUserProfile>("Id=$0", local.UserId);
        var recipient = db.Required<LocalUserProfile>("Id=$0", other);
        var audience = new[] { local.UserId, other };
        (local.PhysicalTicks, local.LogicalCounter) = HybridClock.Advance(local.PhysicalTicks, local.LogicalCounter);
        var notice = new ChatMessageDto(Guid.NewGuid(), Guid.NewGuid(), conversation, local.UserId, other, local.NodeId,
            ++local.LastSequence, MessageKind.System, SharedFolderNotice, DateTime.UtcNow.Ticks, local.PhysicalTicks, local.LogicalCounter);
        var content = new MessageContent(notice, ToProfile(sender), ToProfile(recipient), Audience: audience) { SharedFolder = change };
        await EmitAsync(db, local, ReplicationEventType.MessageCreated, notice.Id, conversation, content, ct, audience).ConfigureAwait(false);
    }

    private void ProjectSharedFolder(ChatDbContext db, LocalSettings local, MessageContent content)
    {
        if (content.SharedFolder is not { } change || change.ShareId == Guid.Empty || change.RecipientNodeId == Guid.Empty) return;
        var notice = content.Message;
        if (notice.RecipientUserId == Guid.Empty || notice.RecipientUserId == notice.SenderUserId ||
            notice.Kind != MessageKind.System || notice.Text != SharedFolderNotice || content.ForwardedFromMessageId.HasValue ||
            content.Attachments is { Length: > 0 } ||
            DirectConversation.GetId(options.ClusterId, notice.SenderUserId, notice.RecipientUserId) != notice.ConversationId ||
            !db.Exists<Conversation>("Id=$0 AND Kind=$1", notice.ConversationId, ConversationKind.Direct)) return;

        var owner = local.NodeId == notice.OriginNodeId && local.UserId == notice.SenderUserId;
        var recipient = local.NodeId == change.RecipientNodeId && local.UserId == notice.RecipientUserId;
        if (!owner && !recipient) return;
        try { PeerFileTransferService.ValidateFolderSegment(change.Name); }
        catch (InvalidDataException) { return; }

        var count = db.Execute("INSERT INTO SharedFolderGrants (OwnerNodeId,ShareId,ConversationId,OwnerUserId,RecipientNodeId,RecipientUserId,Name,Revoked) " +
            "VALUES ($0,$1,$2,$3,$4,$5,$6,$7) ON CONFLICT(OwnerNodeId,ShareId) DO UPDATE SET Revoked=1,PinnedAt=NULL,Generation=NULL,UpdatedAt=NULL " +
            "WHERE excluded.Revoked=1 AND SharedFolderGrants.Revoked=0 AND SharedFolderGrants.ConversationId=excluded.ConversationId " +
            "AND SharedFolderGrants.OwnerUserId=excluded.OwnerUserId AND SharedFolderGrants.RecipientNodeId=excluded.RecipientNodeId " +
            "AND SharedFolderGrants.RecipientUserId=excluded.RecipientUserId", notice.OriginNodeId, change.ShareId, notice.ConversationId,
            notice.SenderUserId, change.RecipientNodeId, notice.RecipientUserId, change.Name, change.Revoked ? 1 : 0);
        if (count == 0) return;
        db.NoteContentChange();
        if (change.Revoked) db.SharedFolderCleanupRequested = true;
    }

    internal async Task RepairSharedFolderNoticesAsync(CancellationToken ct)
    {
        using (var db = database.Open(ct))
            if (db.Scalar("SELECT EXISTS(SELECT 1 FROM LocalProjectionVersions WHERE Name=$0)", SharedFolderProjection) != 0) return;
        var after = Guid.Empty;
        while (true)
        {
            var page = await WriteAsync(db =>
            {
                var local = db.Required<LocalSettings>();
                var ids = new List<Guid>();
                using (var cmd = db.Command("SELECT Id FROM Messages WHERE Id>$0 AND Text=$1 AND Kind=$2 AND RecipientUserId<>$3 ORDER BY Id LIMIT 50",
                    after, SharedFolderNotice, MessageKind.System, Guid.Empty))
                using (var reader = cmd.ExecuteReader())
                    while (reader.Read()) ids.Add(reader.GetGuid(0));
                foreach (var id in ids)
                {
                    var item = db.One<ReplicationEvent>("EntityId=$0 AND Type=$1 ORDER BY PhysicalTicks,LogicalCounter,OriginNodeId,Id LIMIT 1",
                        id, ReplicationEventType.MessageCreated);
                    if (item is not null && ReadEncryptedEvent<MessageContent>(db, item, local.UserId) is { } content)
                        ProjectSharedFolder(db, local, content);
                }
                if (ids.Count == 0)
                    db.Execute("INSERT OR IGNORE INTO LocalProjectionVersions VALUES ($0)", SharedFolderProjection);
                return Task.FromResult(ids);
            }, ct).ConfigureAwait(false);
            if (page.Count == 0) return;
            after = page[page.Count - 1];
            await Task.Delay(1, ct).ConfigureAwait(false);
        }
    }

    internal SharedFolder[] ListSharedFolders(Guid conversation, CancellationToken ct)
    {
        using var db = database.Open(ct);
        var local = db.Required<LocalSettings>();
        if (!db.Exists<ConversationMember>("ConversationId=$0 AND UserId=$1", conversation, local.UserId)) return [];
        using var cmd = db.Command("SELECT OwnerNodeId,ShareId,ConversationId,Name,PinnedAt,UpdatedAt FROM SharedFolderGrants " +
            "WHERE ConversationId=$0 AND Revoked=0 AND (OwnerNodeId=$1 OR RecipientNodeId=$1) ORDER BY PinnedAt DESC,Name,ShareId",
            conversation, local.NodeId);
        using var reader = cmd.ExecuteReader();
        var result = new List<SharedFolder>();
        while (reader.Read())
        {
            var key = new SharedFolderId(reader.GetGuid(0), reader.GetGuid(1));
            result.Add(new(key, reader.GetGuid(2), reader.GetString(3), key.OwnerNodeId == local.NodeId, !reader.IsDBNull(4),
                reader.IsDBNull(5) ? null : new DateTimeOffset(reader.GetInt64(5), TimeSpan.Zero)));
        }
        return result.ToArray();
    }

    internal FolderGrant? GetSharedFolder(Guid conversation, SharedFolderId id, CancellationToken ct)
    {
        using var db = database.Open(ct);
        return ReadSharedFolder(db, db.Required<LocalSettings>(), conversation, id);
    }

    private static FolderGrant? ReadSharedFolder(ChatDbContext db, LocalSettings local, Guid conversation, SharedFolderId id)
    {
        using var cmd = db.Command("SELECT Name,OwnerUserId,RecipientNodeId,RecipientUserId,PinnedAt,Generation,UpdatedAt,Revoked " +
            "FROM SharedFolderGrants WHERE OwnerNodeId=$0 AND ShareId=$1 AND ConversationId=$2 AND " +
            "((OwnerNodeId=$3 AND OwnerUserId=$4) OR (RecipientNodeId=$3 AND RecipientUserId=$4)) AND " +
            "EXISTS (SELECT 1 FROM ConversationMembers WHERE ConversationId=$2 AND UserId=$4)",
            id.OwnerNodeId, id.ShareId, conversation, local.NodeId, local.UserId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        return new(new(id, conversation, reader.GetString(0), id.OwnerNodeId == local.NodeId, !reader.IsDBNull(4),
            reader.IsDBNull(6) ? null : new DateTimeOffset(reader.GetInt64(6), TimeSpan.Zero)), reader.GetGuid(1),
            reader.GetGuid(2), reader.GetGuid(3), reader.IsDBNull(5) ? null : reader.GetGuid(5), reader.GetInt64(7) != 0);
    }

    internal FolderSource? GetSharedFolderSource(Guid share, CancellationToken ct)
    {
        using var db = database.Open(ct);
        using var cmd = db.Command("SELECT Path,RootIdentity FROM SharedFolderSources WHERE ShareId=$0", share);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? new(reader.GetString(0), reader.GetString(1)) : null;
    }

    internal Task PinSharedFolderAsync(Guid conversation, SharedFolderId id, bool pinned, CancellationToken ct) => WriteAsync(db =>
    {
        var grant = ReadSharedFolder(db, db.Required<LocalSettings>(), conversation, id);
        if (grant is null || grant.Revoked) throw new InvalidOperationException("Thư mục không còn được chia sẻ.");
        db.Execute("UPDATE SharedFolderGrants SET PinnedAt=$2 WHERE OwnerNodeId=$0 AND ShareId=$1",
            id.OwnerNodeId, id.ShareId, pinned ? DateTime.UtcNow.Ticks : (long?)null);
        db.NoteContentChange();
        return Task.FromResult(true);
    }, ct);

    internal Task ReserveFolderGenerationAsync(SharedFolderId id, Guid generation, long bytes, CancellationToken ct) => WriteAsync(db =>
    {
        if (db.Scalar("SELECT COALESCE(SUM(Bytes),0) FROM SharedFolderGenerations") > SharedFolderCacheLimit - bytes)
            throw new IOException("Bộ nhớ thư mục chia sẻ của mạng đã đầy.");
        db.Execute("INSERT INTO SharedFolderGenerations (Id,OwnerNodeId,ShareId,Bytes) VALUES ($0,$1,$2,$3)", generation, id.OwnerNodeId, id.ShareId, bytes);
        return Task.FromResult(true);
    }, ct);

    internal string? GetFolderGenerationFingerprint(SharedFolderId id, Guid generation, CancellationToken ct)
    {
        using var db = database.Open(ct);
        using var query = db.Command("SELECT Fingerprint FROM SharedFolderGenerations WHERE Id=$0 AND OwnerNodeId=$1 AND ShareId=$2",
            generation, id.OwnerNodeId, id.ShareId);
        return query.ExecuteScalar() as string;
    }

    internal Task<bool> PublishFolderGenerationAsync(Guid conversation, SharedFolderId id, Guid generation, string fingerprint,
        DateTimeOffset updated, CancellationToken ct)
        => WriteAsync(db =>
        {
            var grant = ReadSharedFolder(db, db.Required<LocalSettings>(), conversation, id);
            if (grant is null || grant.Revoked || grant.Folder.IsOwner) return Task.FromResult(false);
            if (db.Execute("UPDATE SharedFolderGenerations SET Fingerprint=$3 WHERE Id=$0 AND OwnerNodeId=$1 AND ShareId=$2",
                generation, id.OwnerNodeId, id.ShareId, fingerprint) != 1)
                throw new IOException("Không tìm thấy bản thư mục đã chuẩn bị.");
            db.Execute("UPDATE SharedFolderGrants SET Generation=$2,UpdatedAt=$3 WHERE OwnerNodeId=$0 AND ShareId=$1",
                id.OwnerNodeId, id.ShareId, generation, updated.UtcDateTime.Ticks);
            db.NoteContentChange();
            return Task.FromResult(true);
        }, ct);

    internal Task ClearSharedFolderAsync(Guid conversation, SharedFolderId id, bool revoked, CancellationToken ct) => WriteAsync(db =>
    {
        var grant = ReadSharedFolder(db, db.Required<LocalSettings>(), conversation, id);
        if (grant is null || grant.Folder.IsOwner) return Task.FromResult(false);
        db.Execute("UPDATE SharedFolderGrants SET Generation=NULL,UpdatedAt=NULL,Revoked=MAX(Revoked,$2), " +
            "PinnedAt=CASE WHEN $2=1 THEN NULL ELSE PinnedAt END WHERE OwnerNodeId=$0 AND ShareId=$1",
            id.OwnerNodeId, id.ShareId, revoked ? 1 : 0);
        db.NoteContentChange();
        db.SharedFolderCleanupRequested = true;
        return Task.FromResult(true);
    }, ct);

    internal FolderGeneration[] GetUnusedFolderGenerations(CancellationToken ct)
    {
        using var db = database.Open(ct);
        using var cmd = db.Command("SELECT OwnerNodeId,ShareId,Id FROM SharedFolderGenerations s WHERE NOT EXISTS " +
            "(SELECT 1 FROM SharedFolderGrants g WHERE g.OwnerNodeId=s.OwnerNodeId AND g.ShareId=s.ShareId AND g.Generation=s.Id AND g.Revoked=0)");
        using var reader = cmd.ExecuteReader();
        var result = new List<FolderGeneration>();
        while (reader.Read()) result.Add(new(new(reader.GetGuid(0), reader.GetGuid(1)), reader.GetGuid(2)));
        return result.ToArray();
    }

    internal Task RemoveFolderGenerationAsync(Guid id, CancellationToken ct) => WriteAsync(db =>
        Task.FromResult(db.Execute("DELETE FROM SharedFolderGenerations WHERE Id=$0", id)), ct);
}
