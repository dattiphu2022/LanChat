// SPDX-License-Identifier: MIT
using System.Security.Cryptography;
using LanChat.Infrastructure;
using Xunit;

namespace LanChat.Tests;

public sealed class ResumePrefixStoreTests : IDisposable
{
    private const int P = FileResumeBody.PieceBytes;
    private readonly string root = Path.Combine(Path.GetTempPath(), "LanChatResumeTests-" + Guid.NewGuid().ToString("N"));
    private static readonly string H = new('a', 64), K = new('b', 64);
    public void Dispose() { if (Directory.Exists(root)) Directory.Delete(root, true); }
    private Task<ResumePrefixStore?> Open(long size, string? h = null, string? k = null) =>
        ResumePrefixStore.TryOpenAsync(root, h ?? H, k ?? K, size, CancellationToken.None);
    private static byte[] Block(int seed, int size = P) { var v = new byte[size]; new Random(seed).NextBytes(v); return v; }
    private static byte[] Hash(byte[] bytes) { using var sha = SHA256.Create(); return sha.ComputeHash(bytes); }
    private static Task Append(ResumePrefixStore s, byte[] b) => s.AppendVerifiedAsync(b, b.Length, Hash(b), CancellationToken.None);

    [Fact]
    public async Task RestartResumesOnlyVerifiedPiecesAndPublishesNothing()
    {
        var b = Block(19); var last = Block(2, 123); long size = b.Length + last.Length;
        var expected = b.Concat(last).ToArray(); var h = BitConverter.ToString(Hash(expected)).Replace("-", "");
        string path;
        using (var s = (await Open(size, h))!)
        {
            await Append(s, b); path = s.PartPath;
            Assert.Throws<InvalidDataException>(s.CloseForPublication);
            Assert.False(Directory.Exists(Path.Combine(root, "Attachments")));
        }
        using (var s = (await Open(size, h.ToLowerInvariant(), K.ToUpperInvariant()))!)
        {
            Assert.Equal(P, s.Offset); await Append(s, last); Assert.Equal(size, s.Offset);
        }
        using (var s = (await Open(size, h))!)
        {
            Assert.Equal(size, s.Offset); s.CloseForPublication();
            Assert.Equal(Hash(expected), Hash(File.ReadAllBytes(path)));
            Assert.Null(await Open(size, h)); // publication holds the lease even after closing data streams
            s.Discard();
        }
        Assert.False(File.Exists(path)); Assert.False(Directory.Exists(Path.Combine(root, "Attachments")));
    }

    [Fact]
    public async Task IncorrectPieceOrCancellationCannotCommitPartialData()
    {
        var a = Block(9); var b = Block(10);
        using (var s = (await Open(P * 2L))!)
        {
            await Append(s, a);
            await Assert.ThrowsAsync<InvalidDataException>(() => s.AppendVerifiedAsync(b, b.Length, Hash(a), default));
            await Assert.ThrowsAsync<InvalidDataException>(() => s.AppendVerifiedAsync(b, b.Length - 1, Hash(b), default));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => s.AppendVerifiedAsync(b, b.Length, Hash(b), new CancellationToken(true)));
            Assert.Equal(P, s.Offset);
        }
        using var resumed = (await Open(P * 2L))!;
        Assert.Equal(P, resumed.Offset);
        await Append(resumed, b); resumed.CloseForPublication(); Assert.Equal(P * 2L, new FileInfo(resumed.PartPath).Length);
    }

    [Fact]
    public async Task TornBytesAndHashJournalCannotExtendCommittedPrefix()
    {
        string path;
        using (var s = (await Open(4L * P))!) { await Append(s, Block(1)); path = s.PartPath; }
        var dir = Path.GetDirectoryName(path)!;
        using (var f = File.Open(path, FileMode.Append)) f.SetLength(3L * P);
        using (var f = File.Open(Path.Combine(dir, "pieces"), FileMode.Append)) f.SetLength(32 * 3);
        File.WriteAllBytes(Path.Combine(dir, "next"), Block(2, 84));
        using (var s = (await Open(4L * P))!) { Assert.Equal(P, s.Offset); await Append(s, Block(2)); }
        Assert.Equal(P * 2L, new FileInfo(path).Length);
        Assert.Equal(64, new FileInfo(Path.Combine(dir, "pieces")).Length);
    }

    [Fact]
    public async Task IncorrectInteriorPieceTruncatesAtFirstDamageAndCorrectSuffixCanBeRetried()
    {
        var a = Block(3); var b = Block(4); var c = Block(5);
        string path;
        using (var s = (await Open(4L * P))!) { await Append(s, a); await Append(s, b); await Append(s, c); path = s.PartPath; }
        using (var f = File.OpenWrite(path)) { f.Position = P; f.WriteByte((byte)(b[0] ^ 0xff)); }
        using (var s = (await Open(4L * P))!) { Assert.Equal(P, s.Offset); await Append(s, b); await Append(s, c); }
        using var valid = (await Open(4L * P))!; Assert.Equal(3L * P, valid.Offset);
    }

    [Fact]
    public async Task TornHashEntryRollsBackOnlyItsPieceAndItsSuffix()
    {
        var a = Block(3); string path;
        using (var s = (await Open(4L * P))!) { await Append(s, a); await Append(s, a); await Append(s, a); path = s.PartPath; }
        using (var f = File.OpenWrite(Path.Combine(Path.GetDirectoryName(path)!, "pieces"))) f.SetLength(38);
        using var s2 = (await Open(4L * P))!; Assert.Equal(P, s2.Offset);
    }

    [Fact]
    public async Task MalformedOrOversizedMarkerNeverAuthorizesExistingBytes()
    {
        var a = Block(8); string path;
        using (var s = (await Open(3L * P))!) { await Append(s, a); path = s.PartPath; }
        var marker = Path.Combine(Path.GetDirectoryName(path)!, "mark");
        var mark = File.ReadAllBytes(marker);
        mark[44] ^= 0x70; File.WriteAllBytes(marker, mark);
        using (var s = (await Open(3L * P))!) { Assert.Equal(0, s.Offset); await Append(s, a); }
        using (var f = File.OpenWrite(marker)) f.SetLength(32_768);
        using var s2 = (await Open(3L * P))!; Assert.Equal(0, s2.Offset);
    }

    [Fact]
    public async Task LeaseIsExclusiveAndHashSizeTransferIdBindSeparatePartialFiles()
    {
        using var first = (await Open(3L * P))!;
        Assert.Null(await Open(3L * P));
        using var otherKey = (await Open(3L * P, k: new string('c', 64)))!;
        using var otherHash = (await Open(3L * P, new string('d', 64)))!;
        using var otherSize = (await Open(3L * P + 1))!;
        Assert.Equal(4, new[] { first.PartPath, otherKey.PartPath, otherHash.PartPath, otherSize.PartPath }.Distinct().Count());
        await Append(first, Block(21)); first.Discard();
        using var again = (await Open(3L * P))!; Assert.Equal(0, again.Offset);
        first.Discard(); // expired handle must not delete another transfer
        await Append(again, Block(22)); Assert.Equal(P, again.Offset);
    }

    [Fact]
    public async Task RefusesInvalidIdsAndOutOfRangeLengthWithoutTouchingFilesystem()
    {
        Assert.Null(await Open(0)); Assert.Null(await Open(P - 1));
        await Assert.ThrowsAsync<InvalidDataException>(() => Open(P, "../outside"));
        await Assert.ThrowsAsync<InvalidDataException>(() => Open(P, k: new string('/', 64)));
        await Assert.ThrowsAsync<InvalidDataException>(() => Open(-1));
        await Assert.ThrowsAsync<InvalidDataException>(() => Open(ResumePrefixStore.MaxBlobBytes + 1));
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public async Task FullSizeQuotaIsReservedWithoutPreallocatingAndRetainedPartialWins()
    {
        var b = Block(1);
        using (var s = (await Open(ResumePrefixStore.MaxBlobBytes))!) { await Append(s, b); }
        Assert.Null(await Open(5L << 30, k: new string('e', 64)));
        using (var s = (await Open(ResumePrefixStore.MaxBlobBytes))!) { Assert.Equal(P, s.Offset); s.Discard(); }
        using var other = (await Open(5L << 30, k: new string('e', 64)))!;
        Assert.Equal(0, other.Offset);
    }

    [Fact]
    public async Task StaleCleanupSkipsLiveLeasesAndReclaimsInactiveSlots()
    {
        string path, mark;
        using (var s = (await Open(ResumePrefixStore.MaxBlobBytes))!)
        {
            path = s.PartPath; mark = Path.Combine(Path.GetDirectoryName(path)!, "mark");
            var a = Block(3); for (int i=0;i<4;i++) await Append(s, a);
            File.SetLastWriteTimeUtc(mark, DateTime.UtcNow.AddDays(-9));
            Assert.Null(await Open(5L << 30, k: new string('e', 64)));
            Assert.True(File.Exists(path));
        }
        using var other = (await Open(5L << 30, k: new string('e', 64)))!;
        Assert.False(File.Exists(path)); Assert.Equal(0, other.Offset);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnrecoverableFreshCheckpointDoesNotReserveTwentyGiB(bool malformed)
    {
        string path;
        using (var s = (await Open(ResumePrefixStore.MaxBlobBytes))!)
        { await Append(s, Block(33)); path = s.PartPath; }
        if (malformed)
            File.WriteAllBytes(Path.Combine(Path.GetDirectoryName(path)!, "mark"), new byte[84]);
        else
        {
            using (var f = File.OpenWrite(path)) { f.Position = 0; f.WriteByte((byte)(Block(33)[0] ^ 255)); }
            using var damaged = (await Open(ResumePrefixStore.MaxBlobBytes))!;
            Assert.Equal(0, damaged.Offset); // Persists a valid zero-offset marker after rehash.
        }
        using var other = await Open(5L << 30, k: new string('e', 64));
        Assert.NotNull(other);
        Assert.False(File.Exists(path));
    }

}
