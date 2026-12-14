using System.Security.Cryptography;
using System.Text;
using LanChat.Application;

namespace LanChat.Infrastructure;

// Only a session-specific answer rides the already encrypted authenticated channel.
public static class RemoteDesktopAuthentication
{
    private static readonly byte[] Domain = Encoding.ASCII.GetBytes("LanChat/ScreenDesktopPilotV1/ready");

    public static byte[] Derive(byte[] password, byte[] salt)
    {
        if (!RemoteDesktopSession.ValidPassword(password) || salt.Length != RemoteDesktopSession.SaltBytes)
            throw new ArgumentException("Invalid session password parameters.");
        using var kdf = new Rfc2898DeriveBytes(password, salt, RemoteDesktopSession.Iterations, HashAlgorithmName.SHA256);
        return kdf.GetBytes(RemoteDesktopSession.VerifierBytes);
    }

    internal static byte[] Prove(byte[] key, Guid nonce, byte[] verifier)
    {
        var transcript = new byte[Domain.Length + 16 + verifier.Length];
        Buffer.BlockCopy(Domain, 0, transcript, 0, Domain.Length);
        Buffer.BlockCopy(nonce.ToByteArray(), 0, transcript, Domain.Length, 16);
        Buffer.BlockCopy(verifier, 0, transcript, Domain.Length + 16, verifier.Length);
        try { using var hmac = new HMACSHA256(key); return hmac.ComputeHash(transcript); }
        finally { Array.Clear(transcript, 0, transcript.Length); }
    }

    internal static bool Verify(byte[] key, Guid nonce, byte[] verifier, ArraySegment<byte> proof)
    {
        if (proof.Count != 32) return false;
        var expected = Prove(key, nonce, verifier);
        try
        {
            var mismatch = 0;
            for (var i = 0; i < expected.Length; i++) mismatch |= expected[i] ^ proof.Array![proof.Offset + i];
            return mismatch == 0;
        }
        finally { Array.Clear(expected, 0, expected.Length); Array.Clear(proof.Array!, proof.Offset, proof.Count); }
    }
}
