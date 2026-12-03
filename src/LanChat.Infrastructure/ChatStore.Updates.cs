using LanChat.Application;

namespace LanChat.Infrastructure;

public sealed partial class ChatStore
{
    internal async Task<SignedUpdateManifest> SignUpdateAsync(UpdatePackage package, CancellationToken ct, string? releaseNotes = null)
    {
        var identity = await GetIdentityAsync(ct).ConfigureAwait(false);
        var manifest = new SignedUpdateManifest(package, identity.NodeId, ReleaseNotes: UpdateReleaseNotes.Normalize(releaseNotes));
        return manifest with { Signature = Device.Sign(options.ClusterId, "update-package", UpdateSignatureData(manifest)) };
    }
    internal void VerifyUpdate(SignedUpdateManifest manifest, Guid nodeId, CancellationToken ct)
    {
        if (manifest.PublisherNodeId != nodeId || !UpdatePackage.IsValid(manifest.Package) ||
            manifest.ReleaseNotes is { Length: > UpdateReleaseNotes.MaxLength })
            throw new InvalidDataException("Thông tin cập nhật không khớp máy nguồn.");
        using var db = database.Open(ct);
        var peer = db.Required<LanChat.Domain.PeerNode>("NodeId=$0", nodeId);
        var keys = FindDeviceKeys(db, peer.UserId);
        DeviceIdentity.Verify(options.ClusterId, "update-package", UpdateSignatureData(manifest), keys, manifest.Signature);
    }

    // Older peers sign only these three fields when a manifest has no notes.
    private static object UpdateSignatureData(SignedUpdateManifest manifest) => manifest.ReleaseNotes is null
        ? new { manifest.Package, manifest.PublisherNodeId, Signature = (string?)null }
        : manifest with { Signature = null };
}
