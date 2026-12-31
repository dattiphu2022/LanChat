// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace LanChat.Infrastructure;

/// <summary>
/// Local scratch space, never a published attachment or a source for serving peers.
/// The caller owns the blob download gate. The lease additionally excludes concurrent
/// writers/cleanup for this exact identity until Dispose, even across app instances.
/// </summary>
internal sealed class ResumePrefixStore : IDisposable
{
    internal const long MaxBlobBytes = 20L << 30;
    internal const long CapacityBytes = 24L << 30;
    internal const int MaxEntries = 32;
    private const int Piece = FileResumeBody.PieceBytes;
    private const int CommitEveryPieces = 4;
    private const int HashSize = 32;
    private static readonly TimeSpan Retention = TimeSpan.FromDays(7);
    private readonly string dir;
    private readonly long total;
    private readonly byte[] identity;
    private FileStream? lease, body, hashes;
    private long committed;
    internal long Offset { get; private set; }
    internal string PartPath => Path.Combine(dir, "part");
    private string Journal => Path.Combine(dir, "pieces");
    private string Marker => Path.Combine(dir, "mark");

    private ResumePrefixStore(string dir, long total, byte[] identity, FileStream lease)
    { this.dir = dir; this.total = total; this.identity = identity; this.lease = lease; }

    internal static async Task<ResumePrefixStore?> TryOpenAsync(string dataDirectory, string fullHash, string transferId,
        long total, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!IsHex64(fullHash) || !IsHex64(transferId) || total < 0 || total > MaxBlobBytes)
            throw new InvalidDataException("Thông tin tải tiếp không hợp lệ.");
        if (total < Piece) return null; // Zero and small files use the existing downloader.
        var id = Digest(Encoding.ASCII.GetBytes("LanChat/resume/1:" + fullHash.ToLowerInvariant() + ":" +
            transferId.ToLowerInvariant() + ":" + total.ToString(CultureInfo.InvariantCulture)));
        var key = total.ToString("x", CultureInfo.InvariantCulture) + "-" + Hex(id);
        var root = Path.Combine(Path.GetFullPath(dataDirectory), "Resume-v1");
        var dir = Path.Combine(root, key);
        ResumePrefixStore? store = null;
        try
        {
            Directory.CreateDirectory(root);
            CheckRegularPath(root);
            // The catalogue is held only during short metadata operations, never across network or disk hashing.
            using (var catalogue = await OpenCatalogueAsync(root, ct).ConfigureAwait(false))
            {
                if (catalogue is null || !Admit(root, dir, total, ct)) return null;
                Directory.CreateDirectory(dir);
                CheckRegularPath(dir);
                var guard = Exclusive(Path.Combine(dir, "lease"));
                store = new ResumePrefixStore(dir, total, id, guard);
            }
            await store.RecoverAsync(ct).ConfigureAwait(false);
            return store;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            store?.CloseBestEffort();
            ct.ThrowIfCancellationRequested();
            return null; // Cannot create/resume scratch space; allow the original non-resumable path.
        }
        catch
        {
            store?.CloseBestEffort();
            throw;
        }
    }

    private static async Task<FileStream?> OpenCatalogueAsync(string root, CancellationToken ct)
    {
        for (int i = 0; i < 5; i++)
        {
            ct.ThrowIfCancellationRequested();
            try { return Exclusive(Path.Combine(root, "catalog")); }
            catch (IOException) when (i < 4) { await Task.Delay(20, ct).ConfigureAwait(false); }
        }
        return null;
    }

    private static bool Admit(string root, string requested, long total, CancellationToken ct)
    {
        int slots = 0, visited = 0; long bytes = 0;
        foreach (string entry in Directory.EnumerateDirectories(root))
        {
            ct.ThrowIfCancellationRequested();
            if (++visited > MaxEntries * 2) return false;
            string name = Path.GetFileName(entry);
            int sep = name.IndexOf('-');
            if (sep < 1 || sep > 9 || !IsHex64(name.Substring(sep + 1)) ||
                !long.TryParse(name.Substring(0, sep), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var size) ||
                size is <= 0 or > MaxBlobBytes || !string.Equals(size.ToString("x", CultureInfo.InvariantCulture), name.Substring(0, sep),
                    StringComparison.Ordinal)) return false;
            CheckRegularPath(entry);
            // Do not decide whether an entry is stale before owning its lease. A download
            // can finish a checkpoint and release its lease in the middle of this scan.
            if (TryPrune(entry, size, ParseHex(name.Substring(sep + 1)))) continue;
            if (string.Equals(entry, requested, StringComparison.OrdinalIgnoreCase)) continue;
            slots++; bytes += size;
        }
        return slots < MaxEntries && bytes <= CapacityBytes - total;
    }

    private static bool TryPrune(string entry, long total, byte[] identity)
    {
        try
        {
            var lockPath = Path.Combine(entry, "lease");
            using (Exclusive(lockPath))
            {
                var marker = Path.Combine(entry, "mark");
                var part = Path.Combine(entry, "part");
                var pieces = Path.Combine(entry, "pieces");
                CheckRegularPath(marker); CheckRegularPath(part); CheckRegularPath(pieces);
                // A damaged/zero checkpoint cannot resume even one piece. Do not reserve a
                // potentially 20 GiB slot for seven days when all bytes must be fetched again.
                if (ReadMarker(marker, total, identity) >= Piece &&
                    File.GetLastWriteTimeUtc(marker) >= DateTime.UtcNow - Retention &&
                    File.Exists(part) && File.Exists(pieces) && new FileInfo(part).Length >= Piece && new FileInfo(pieces).Length >= HashSize)
                    return false;
                DeleteContents(entry); // Never recursively remove unknown files or follow links.
            }
            File.Delete(lockPath); // catalogue prevents a competing open between unlock and delete
            Directory.Delete(entry, false);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    private static FileStream Exclusive(string path)
    {
        CheckRegularPath(path);
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private static void CheckRegularPath(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Đường dẫn tải tiếp không phải vị trí nội bộ thông thường.");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    private static FileStream OpenData(string path)
    {
        CheckRegularPath(path);
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 65536,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
    }

    private async Task RecoverAsync(CancellationToken ct)
    {
        body = OpenData(PartPath);
        hashes = OpenData(Journal);
        CheckRegularPath(Marker);
        long previous = ReadMarker(Marker, total, identity), valid = 0;
        if (previous != 0)
        {
            var bytes = new byte[Piece]; var expected = new byte[HashSize];
            using var sha = SHA256.Create();
            while (valid < previous)
            {
                ct.ThrowIfCancellationRequested();
                int n = (int)Math.Min(Piece, total - valid);
                if (!await ReadExactlyAsync(body, bytes, n, ct).ConfigureAwait(false) ||
                    !await ReadExactlyAsync(hashes, expected, HashSize, ct).ConfigureAwait(false) ||
                    !sha.ComputeHash(bytes, 0, n).SequenceEqual(expected)) break;
                valid += n;
            }
        }
        // Bytes/digests beyond the atomic marker (or first damaged piece) never count.
        body.SetLength(valid); body.Position = valid;
        hashes.SetLength(DigestOffset(valid)); hashes.Position = hashes.Length;
        Offset = valid; committed = previous;
        if (previous != valid) Checkpoint();
        ct.ThrowIfCancellationRequested();
    }

    private static async Task<bool> ReadExactlyAsync(Stream stream, byte[] buffer, int count, CancellationToken ct)
    {
        for (int pos = 0; pos < count;)
        {
            int n = await stream.ReadAsync(buffer, pos, count - pos, ct).ConfigureAwait(false);
            if (n == 0) return false;
            pos += n;
        }
        return true;
    }

    // Fixed-size atomic marker: magic | context digest | total | committed offset | SHA-256 of preceding fields.
    // Piece digests append only, so checkpoint I/O is linear in file size even for a 20 GiB file.
    private static byte[] MarkerBytes(long total, byte[] identity, long offset)
    {
        using var m = new MemoryStream();
        using var w = new BinaryWriter(m, Encoding.UTF8, true);
        w.Write(0x3143504c); w.Write(identity); w.Write(total); w.Write(offset); w.Flush();
        w.Write(Digest(m.ToArray())); w.Flush();
        return m.ToArray();
    }

    private static long ReadMarker(string marker, long total, byte[] identity)
    {
        if (!File.Exists(marker)) return 0;
        using var m = new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (m.Length != 84) return 0;
        using var r = new BinaryReader(m);
        var bytes = r.ReadBytes(84);
        if (bytes.Length != 84) return 0;
        using var mr = new BinaryReader(new MemoryStream(bytes, false));
        mr.BaseStream.Position = 44;
        long n = mr.ReadInt64();
        return n >= 0 && n <= total && (n % Piece == 0 || n == total) &&
               bytes.SequenceEqual(MarkerBytes(total, identity, n)) ? n : 0;
    }

    internal async Task AppendVerifiedAsync(byte[] buffer, int count, byte[] pieceSha, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var output = body ?? throw new ObjectDisposedException(nameof(ResumePrefixStore));
        var journal = hashes!;
        if (count <= 0 || count > buffer.Length || count != Math.Min(Piece, total - Offset) ||
            pieceSha is not { Length: HashSize }) throw new InvalidDataException("Mảnh tệp không hợp lệ.");
        using var sha = SHA256.Create();
        var actual = sha.ComputeHash(buffer, 0, count);
        if (!actual.SequenceEqual(pieceSha)) throw new InvalidDataException("Mảnh tệp sai SHA-256.");
        // A canceled/torn write may have advanced either stream. Only Offset is authoritative.
        output.Position = Offset; journal.Position = DigestOffset(Offset);
        await output.WriteAsync(buffer, 0, count, ct).ConfigureAwait(false);
        await journal.WriteAsync(actual, 0, actual.Length, ct).ConfigureAwait(false);
        Offset += count;
        if (Offset == total || Offset - committed >= (long)Piece * CommitEveryPieces) Checkpoint();
    }

    private static long DigestOffset(long offset) => (offset / Piece + (offset % Piece == 0 ? 0 : 1)) * HashSize;

    private void Checkpoint()
    {
        if (Offset == committed) return;
        body!.Flush(true); hashes!.Flush(true);
        string next = Path.Combine(dir, "next");
        CheckRegularPath(next); CheckRegularPath(Marker);
        using (var f = new FileStream(next, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            byte[] mark = MarkerBytes(total, identity, Offset); f.Write(mark, 0, mark.Length); f.Flush(true);
        }
        if (File.Exists(Marker)) File.Replace(next, Marker, null);
        else File.Move(next, Marker);
        committed = Offset;
    }

    internal void CloseForPublication()
    {
        if (lease is null) throw new ObjectDisposedException(nameof(ResumePrefixStore));
        if (Offset != total) throw new InvalidDataException("Tệp chưa đủ số byte để xuất bản.");
        Checkpoint();
        CloseStreams();
        // Lease remains held while the caller verifies the complete canonical SHA and publishes atomically.
    }

    private void CloseStreams()
    {
        try { body?.Dispose(); } finally { body = null; try { hashes?.Dispose(); } finally { hashes = null; } }
    }

    private void CloseAndRelease()
    {
        try { CloseStreams(); } finally { lease?.Dispose(); lease = null; }
    }

    private void CloseBestEffort()
    {
        try { CloseAndRelease(); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void DeleteContents(string dir)
    {
        foreach (string name in new[] { "mark", "next", "pieces", "part" })
        {
            var path = Path.Combine(dir, name);
            CheckRegularPath(path); File.Delete(path);
        }
    }

    // Discard only while our lease is held; a stale caller cannot delete a successor's partial.
    internal void Discard()
    {
        if (lease is null) return;
        try { CloseStreams(); DeleteContents(dir); }
        finally { lease.Dispose(); lease = null; }
    }

    public void Dispose()
    {
        if (lease is null) return;
        try { if (body != null) Checkpoint(); }
        // Best effort only on interruption: preserve the last durable marker. Do not
        // mask the original cancellation/network error if the disk also filled up.
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        finally { CloseBestEffort(); }
    }

    private static bool IsHex64(string? s) => s is { Length: 64 } && s.All(c =>
        (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'));
    private static byte[] ParseHex(string hex)
    {
        var bytes = new byte[HashSize];
        for (int i = 0; i < bytes.Length; i++) bytes[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
        return bytes;
    }

    private static string Hex(byte[] bytes) => BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
    private static byte[] Digest(byte[] bytes) { using var sha = SHA256.Create(); return sha.ComputeHash(bytes); }
}
