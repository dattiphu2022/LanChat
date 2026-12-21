using System.Security.Cryptography;
using LanChat.Application;
using LanChat.Domain;

namespace LanChat.Infrastructure;

public sealed partial class ChatStore
{
    // Both queries use the same visibility rules as the attachment catalogue. A local
    // recovery search needs one indexed content hash, not a materialized copy of every file.
    private const string VisibleFileRows =
        " FROM Attachments a JOIN Messages m ON m.Id=a.MessageId " +
        "WHERE m.IsRecalled=0 AND m.IsDeletedLocal=0 AND EXISTS(SELECT 1 FROM ConversationMembers cm " +
        "JOIN LocalSettings ls ON ls.UserId=cm.UserId WHERE cm.ConversationId=m.ConversationId) ";

    internal AttachmentDto[] GetFileRecoveryCandidates(string normalizedHash, CancellationToken ct)
    {
        using var db = database.Open(ct);
        return db.Query<Attachment>("SELECT a.*" + VisibleFileRows + "AND a.Sha256=$0 AND a.MimeType<>$1",
            normalizedHash, FolderAttachment.MimeType).Select(ToAttachment).ToArray();
    }

    internal async Task RepairCachedFileRegistrationAsync(AttachmentDto file, string hash, string transferId, byte[] key, CancellationToken ct)
    {
        // A DTO by itself does not grant serving rights. Only restore the exact capability
        // from a visible, validated message; never mint one for an arbitrary local blob.
        if (file.Id == Guid.Empty || file.MessageId == Guid.Empty) return;
        bool MissingAndAuthorized(ChatDbContext db) =>
            db.Scalar("SELECT NOT EXISTS(SELECT 1 FROM FileTransferKeys WHERE Id=$0) AND EXISTS(SELECT 1" + VisibleFileRows +
                "AND a.Id=$1 AND a.MessageId=$2 AND a.Sha256=$3 AND a.FileKey=$4 AND a.FileSize=$5 " +
                "AND NOT EXISTS(SELECT 1 FROM Groups g WHERE g.Id=m.ConversationId AND g.IsDeleted=1))",
                transferId, file.Id, file.MessageId, hash, file.FileKey, file.FileSize) != 0;

        using (var db = database.Open(ct))
            if (!MissingAndAuthorized(db)) return;
        await WriteAsync(db =>
        {
            // Recheck membership and visibility under the writer lock before publishing.
            if (MissingAndAuthorized(db))
                RegisterFileKey(db, hash, transferId, ProtectedData.Protect(key, options.ClusterId.ToByteArray(), DataProtectionScope.CurrentUser));
            return Task.FromResult(true);
        }, ct).ConfigureAwait(false);
    }
}
