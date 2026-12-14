using LanChat.Application;
using LanChat.Domain;

namespace LanChat.Infrastructure;

public sealed partial class ChatStore
{
    internal sealed record ScreenPeer(Guid LocalNode, Guid LocalUser, Guid Node, Guid User, string Name, DevicePublicKeys Keys);

    internal ScreenPeer RemoteScreenPeer(Guid conversation, CancellationToken ct)
    {
        using var db = database.Open(ct);
        var local = db.Required<LocalSettings>();
        var other = db.One<ConversationMember>("ConversationId=$0 AND UserId<>$1 LIMIT 1", conversation, local.UserId);
        if (other is null || !db.Exists<Conversation>("Id=$0 AND Kind=$1", conversation, ConversationKind.Direct) ||
            !db.Exists<ConversationMember>("ConversationId=$0 AND UserId=$1", conversation, local.UserId) ||
            DirectConversation.GetId(options.ClusterId, local.UserId, other.UserId) != conversation)
            throw new InvalidOperationException("Chỉ hỗ trợ chia sẻ màn hình trong chat riêng.");
        using var lookup = db.Command("SELECT NodeId FROM TrustedDevices WHERE UserId=$0", other.UserId);
        var keys = FindDeviceKeys(db, other.UserId);
        if (keys is null || lookup.ExecuteScalar() is not string node || !Guid.TryParse(node, out var peer) || peer == local.NodeId)
            throw new InvalidOperationException("Chưa xác minh thiết bị của người cùng chat.");
        var profile = db.One<LocalUserProfile>("Id=$0", other.UserId);
        return new(local.NodeId, local.UserId, peer, other.UserId, profile?.DisplayName ?? "Thiết bị đã xác minh", keys);
    }

    internal string SignRemoteScreen<T>(string purpose, T value) => Device.Sign(options.ClusterId, "remote-screen-v1/" + purpose, value);
    internal byte[]? OpenRemoteScreenKey(string envelope, Guid user, byte[] context) =>
        Device.Open(DeviceIdentity.ParseEnvelope(envelope), user, context);
}
