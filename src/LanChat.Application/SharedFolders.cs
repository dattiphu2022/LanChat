namespace LanChat.Application;

public sealed record SharedFolderChange(Guid ShareId, Guid RecipientNodeId, string Name, bool Revoked);
public sealed record SharedFolderId(Guid OwnerNodeId, Guid ShareId);
public sealed record SharedFolder(SharedFolderId Id, Guid ConversationId, string Name, bool IsOwner, bool IsPinned, DateTimeOffset? UpdatedAt);
public enum SharedFolderOpenStatus { Source, Updated, Cached, NotDownloaded, Revoked, CachedChanged, CachedUnverified }
public sealed record SharedFolderOpenResult(SharedFolderOpenStatus Status, string? Path = null, DateTimeOffset? UpdatedAt = null);

public interface ISharedFolderService
{
    Task<SharedFolder[]> ListAsync(Guid conversationId, CancellationToken ct = default);
    Task ShareAsync(Guid conversationId, string source, CancellationToken ct = default);
    Task RevokeAsync(Guid conversationId, SharedFolderId id, CancellationToken ct = default);
    Task SetPinnedAsync(Guid conversationId, SharedFolderId id, bool pinned, CancellationToken ct = default);
    Task<SharedFolderOpenResult> OpenAsync(Guid conversationId, SharedFolderId id, IProgress<FileProgress>? progress = null, CancellationToken ct = default);
    bool CanLaunch(Guid conversationId, SharedFolderId id, string path, CancellationToken ct = default);
    Task ClearCachedCopyAsync(Guid conversationId, SharedFolderId id, CancellationToken ct = default);
}
