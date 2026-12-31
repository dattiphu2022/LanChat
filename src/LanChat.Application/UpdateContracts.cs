namespace LanChat.Application;

public sealed record UpdatePackage(string Tag, long Size, string Digest)
{
    public const string AssetName = "LanChat-Setup-Windows-x64.exe";
    private const long MaxPackageBytes = 1073741824;
    // LAN sends a signed header only after hashing the selected installer. Allow a
    // bounded conservative 8 MiB/s disk rate, but keep the normal body idle limit.
    public static TimeSpan LanPreparationTimeout(long size) =>
        TimeSpan.FromSeconds(30 + Math.Min(MaxPackageBytes, Math.Max(0L, size)) / (8d * 1024 * 1024));
    public string Id => Tag + "/" + Digest.Substring(7);
    public string Version => Tag.Substring(1);
    public static bool IsValid(UpdatePackage? package) => package is { Size: > 0 and <= MaxPackageBytes, Digest.Length: 71 } &&
        TryVersion(package.Tag, out _) && package.Digest.StartsWith("sha256:", StringComparison.Ordinal) && package.Digest.Skip(7).All(Uri.IsHexDigit);
    public static bool TryVersion(string? tag, out Version version)
    {
        version = new Version(0, 0);
        if (tag is null || !tag.StartsWith("v", StringComparison.Ordinal) || !System.Version.TryParse(tag.Substring(1), out var parsed) ||
            parsed.Build < 0 || parsed.Revision >= 0 || tag != "v" + parsed.ToString(3)) return false;
        version = parsed; return true;
    }
}

public static class UpdateReleaseNotes
{
    public const string FileName = "release_note.md";
    public const int MaxLength = 16 * 1024;

    public static string? Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        text = text!.Trim();
        if (text.Length <= MaxLength) return text;
        var length = char.IsHighSurrogate(text[MaxLength - 1]) ? MaxLength - 1 : MaxLength;
        return text.Substring(0, length).TrimEnd();
    }
}

public sealed record SignedUpdateManifest(UpdatePackage Package, Guid PublisherNodeId, string? Signature = null, string? ReleaseNotes = null);
public sealed record UpdateInfoRequest(NodeInfoDto Caller, bool IncludeReleaseNotes = false);
public sealed record UpdateDownloadRequest(NodeInfoDto Caller, string PackageId);
public sealed record UpdateReply(SignedUpdateManifest? Manifest = null, string? Error = null);

public interface IUpdatePackageProvider
{
    UpdatePackage? GetPackage(Guid networkId);
    string? GetReleaseNotes(UpdatePackage package);
    Stream OpenPackage(Guid networkId, string packageId);
}

public interface ILanUpdateClient
{
    Task<SignedUpdateManifest> CheckAsync(PeerEndpoint peer, CancellationToken ct = default);
    Task<Stream> OpenAsync(PeerEndpoint peer, UpdatePackage package, CancellationToken ct = default);
}
