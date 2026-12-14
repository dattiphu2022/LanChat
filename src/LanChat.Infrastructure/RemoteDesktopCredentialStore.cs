using System.Security.Cryptography;
using System.Text;
using LanChat.Application;

namespace LanChat.Infrastructure;

public sealed class RemoteDesktopCredential : IDisposable
{
    private byte[]? _hash;
    public byte[] Salt { get; }
    public byte[] CopyVerifier() => (byte[])(_hash ?? throw new ObjectDisposedException(nameof(RemoteDesktopCredential))).Clone();

    internal RemoteDesktopCredential(byte[] salt, byte[] hash)
    {
        Salt = salt;
        _hash = hash;
    }

    public static RemoteDesktopCredential Create(byte[] password)
    {
        var salt = FrameworkIO.RandomBytes(RemoteDesktopSession.SaltBytes);
        return new(salt, RemoteDesktopAuthentication.Derive(password, salt));
    }

    public void Dispose()
    {
        var hash = Interlocked.Exchange(ref _hash, null);
        if (hash is not null) Array.Clear(hash, 0, hash.Length);
    }
}

/// <summary>One optional verifier per private conversation and pinned device, scoped to this Windows user.</summary>
public sealed class RemoteDesktopCredentialStore(string dataDirectory)
{
    private string PathFor(Guid chat) => Path.Combine(dataDirectory, "remote-desktop", chat.ToString("N") + ".dpapi");

    public bool Has(Guid chat) => File.Exists(PathFor(chat));

    public RemoteDesktopCredential Load(Guid chat, RemoteDesktopPeer peer)
    {
        var path = PathFor(chat);
        using var file = File.OpenRead(path);
        if (file.Length is <= 0 or > 1024) throw new InvalidDataException("Invalid saved verifier.");
        using var encrypted = new MemoryStream();
        file.CopyTo(encrypted);
        var clear = ProtectedData.Unprotect(encrypted.ToArray(), Entropy(peer), DataProtectionScope.CurrentUser);
        try
        {
            if (clear.Length != 1 + RemoteDesktopSession.SaltBytes + RemoteDesktopSession.VerifierBytes || clear[0] != 1)
                throw new InvalidDataException("Invalid saved verifier.");
            var salt = new byte[RemoteDesktopSession.SaltBytes];
            var hash = new byte[RemoteDesktopSession.VerifierBytes];
            Buffer.BlockCopy(clear, 1, salt, 0, salt.Length);
            Buffer.BlockCopy(clear, 1 + salt.Length, hash, 0, hash.Length);
            return new RemoteDesktopCredential(salt, hash);
        }
        finally { Array.Clear(clear, 0, clear.Length); }
    }

    public void Save(Guid chat, RemoteDesktopPeer peer, RemoteDesktopCredential credential)
    {
        var path = PathFor(chat);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var verifier = credential.CopyVerifier();
        var clear = new byte[1 + credential.Salt.Length + verifier.Length];
        try
        {
            clear[0] = 1;
            Buffer.BlockCopy(credential.Salt, 0, clear, 1, credential.Salt.Length);
            Buffer.BlockCopy(verifier, 0, clear, 1 + credential.Salt.Length, verifier.Length);
            var protectedBytes = ProtectedData.Protect(clear, Entropy(peer), DataProtectionScope.CurrentUser);
            using (var file = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                file.Write(protectedBytes, 0, protectedBytes.Length);
            if (File.Exists(path)) File.Replace(tmp, path, null);
            else File.Move(tmp, path);
        }
        finally
        {
            Array.Clear(verifier, 0, verifier.Length);
            Array.Clear(clear, 0, clear.Length);
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    public void Delete(Guid chat) => File.Delete(PathFor(chat));
    private static byte[] Entropy(RemoteDesktopPeer peer) =>
        Encoding.UTF8.GetBytes("LanChat/ScreenDesktopPilotV1/saved:" + peer.Node.ToString("N") + ":" + peer.Binding);
}
