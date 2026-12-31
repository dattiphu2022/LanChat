using System.Globalization;
using System.Security.Cryptography;
using LanChat.Application;

namespace LanChat.Infrastructure;

// A private, sequential piece stream, negotiated only inside authenticated FileDownload
// envelopes. Peers never discover a public swarm or reveal the file key in a request.
internal sealed record ResumeFileRequest(string TransferId, int ResumeVersion = 0, long ResumeOffset = 0);
internal sealed record ResumeFileAvailability(bool Available, long Length, int ResumeVersion = 0, long ResumeOffset = 0);

internal static class FileResumeBody
{
    internal const int Version = 1;
    internal const int PieceBytes = 1024 * 1024;

    internal static bool IsValidOffset(long offset, long total) =>
        total >= PieceBytes && offset >= 0 && offset < total && offset % PieceBytes == 0;

    private static string Context(string wholeHash, long total, long offset, Guid requestId) =>
        "resume1/" + requestId.ToString("N") + "/" + wholeHash.ToLowerInvariant() + "/" +
        total.ToString(CultureInfo.InvariantCulture) + "/" + offset.ToString(CultureInfo.InvariantCulture);

    internal static async Task WriteAsync(Stream input, Stream network, long total, long offset, string wholeHash,
        byte[] key, Guid requestId, CancellationToken ct, Action? wrote = null)
    {
        if (!IsValidOffset(offset, total) || !input.CanSeek || input.Length != total || requestId == Guid.Empty)
            throw new InvalidDataException("Không thể tiếp tục tệp ở vị trí này.");
        input.Position = offset;
        var buffer = new byte[PieceBytes];
        using var hash = SHA256.Create();
        try
        {
            while (offset < total)
            {
                ct.ThrowIfCancellationRequested();
                int count = (int)Math.Min(PieceBytes, total - offset);
                for (int i = 0; i < count;)
                {
                    var n = await input.ReadAsync(buffer, i, count - i, ct).ConfigureAwait(false);
                    if (n == 0) throw new EndOfStreamException();
                    i += n;
                }
                var digest = hash.ComputeHash(buffer, 0, count);
                await network.WriteAsync(digest, 0, digest.Length, ct).ConfigureAwait(false);
                wrote?.Invoke();
                using var piece = new MemoryStream(buffer, 0, count, false);
                await FileTransferCrypto.WriteAsync(piece, network, count, FrameworkIO.Hex(digest), key, ct, wrote,
                    Context(wholeHash, total, offset, requestId)).ConfigureAwait(false);
                offset += count;
            }
        }
        finally { Array.Clear(buffer, 0, buffer.Length); }
    }

    private sealed class ChunkProgress(IProgress<FileProgress> target, long start, long total) : IProgress<FileProgress>
    {
        // Show authenticated 64 KiB frames even on a slow link. Hold the final frame's
        // completion until the whole piece is verified and accepted by local storage.
        public void Report(FileProgress value)
        {
            if (value.Phase == AttachmentPhase.Downloading && value.Completed < value.Total)
                target.Report(new(start + value.Completed, total));
        }
    }

    internal static async Task ReadAsync(Stream network, long total, long offset, string wholeHash, byte[] key,
        Guid requestId, Func<byte[], int, byte[], CancellationToken, Task> append, IProgress<FileProgress>? progress,
        Action abort, CancellationToken ct)
    {
        if (!IsValidOffset(offset, total) || requestId == Guid.Empty)
            throw new InvalidDataException("Vị trí tải tiếp không hợp lệ.");
        var buffer = new byte[PieceBytes];
        var digest = new byte[32];
        try
        {
            while (offset < total)
            {
                using (var reader = new TransferIdleReader(ct, abort, FileTransferCrypto.BodyReadIdle))
                    await reader.FillAsync(network, digest, digest.Length).ConfigureAwait(false);
                int count = (int)Math.Min(PieceBytes, total - offset);
                using var output = new MemoryStream(buffer, 0, count, true);
                var frames = progress is null ? null : new ChunkProgress(progress, offset, total);
                await FileTransferCrypto.ReadAsync(network, output, count, FrameworkIO.Hex(digest), key, frames, abort,
                    ct, rangeContext: Context(wholeHash, total, offset, requestId)).ConfigureAwait(false);
                // No part writes until every encrypted frame and SHA-256 of this piece passed.
                try { await append(buffer, count, digest, ct).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { throw new ResumeWriteException(ex); }
                offset += count;
                progress?.Report(new(offset, total));
            }
        }
        finally { Array.Clear(buffer, 0, buffer.Length); }
    }
}

internal sealed class ResumeWriteException(Exception inner) : IOException("Không ghi được phần tệp tải tiếp.", inner);
