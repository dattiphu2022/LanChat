using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;

namespace LanChat.Infrastructure;

/// <summary>AES-GCM from the existing file crypto stack, with unique direction/sequence nonces and authenticated lengths.</summary>
internal sealed class RemoteScreenPackets(byte[] key, uint direction, int maximum, bool pilot = false, bool desktop = false) : IDisposable
{
    // Per-direction epoch keys extend long desktop sessions without increasing traffic per GCM key.
    private const ulong PacketsPerEpoch = 16_384;
    private AesGcm? _cipher = desktop ? null : new(key, DeviceIdentity.TagBytes);
    internal readonly record struct Meta(byte Kind, Guid Id);
    private readonly byte[] _header = new byte[pilot ? 29 : 12], _nonce = new byte[DeviceIdentity.NonceBytes];
    internal Meta Metadata { get; private set; }
    private byte[] _encrypted = Array.Empty<byte>(), _clear = Array.Empty<byte>();
    private ulong _sequence;
    private bool _disposed;

    internal async Task WriteAsync(Stream stream, ArraySegment<byte> content, CancellationToken ct, int bytesPerSecond = 0, Meta meta = default)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(RemoteScreenPackets));
        ct.ThrowIfCancellationRequested();
        var count = content.Count;
        if (count > maximum) throw new InvalidDataException("Screen packet exceeds its negotiated limit.");
        BinaryPrimitives.WriteInt32BigEndian(_header.AsSpan(8), count);
        BinaryPrimitives.WriteUInt64BigEndian(_header, _sequence);
        if (pilot) { _header[12] = meta.Kind; Array.Copy(meta.Id.ToByteArray(), 0, _header, 13, 16); }
        PrepareNonce();
        Ensure(ref _encrypted, count + DeviceIdentity.TagBytes, maximum + DeviceIdentity.TagBytes);
        _cipher!.Encrypt(_nonce, content.Array!.AsSpan(content.Offset, count), _encrypted.AsSpan(0, count), _encrypted.AsSpan(count, DeviceIdentity.TagBytes), _header);
        ct.ThrowIfCancellationRequested();
        await stream.WriteAsync(_header, 0, _header.Length, ct).ConfigureAwait(false);
        var length = count + DeviceIdentity.TagBytes;
        if (bytesPerSecond <= 0 || length <= 16 * 1024)
            await stream.WriteAsync(_encrypted, 0, length, ct).ConfigureAwait(false);
        else
        {
            // Pace sustained motion as well as the first full frame, leaving room for normal chat and file traffic.
            // No queue: one frame in flight; cancellation also closes the underlying socket.
            var clock = Stopwatch.StartNew();
            for (var sent = 0; sent < length;)
            {
                ct.ThrowIfCancellationRequested();
                var slice = Math.Min(32 * 1024, length - sent);
                await stream.WriteAsync(_encrypted, sent, slice, ct).ConfigureAwait(false);
                sent += slice;
                var due = TimeSpan.FromSeconds((double)sent / bytesPerSecond) - clock.Elapsed;
                if (due > TimeSpan.Zero) await Task.Delay(due, ct).ConfigureAwait(false);
            }
        }
        _sequence++;
    }

    internal async Task<ArraySegment<byte>> ReadAsync(Stream stream, CancellationToken ct)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(RemoteScreenPackets));
        await ReadAsync(stream, _header, _header.Length, ct).ConfigureAwait(false);
        var count = BinaryPrimitives.ReadInt32BigEndian(_header.AsSpan(8));
        if (count < 0 || count > maximum || BinaryPrimitives.ReadUInt64BigEndian(_header) != _sequence)
            throw new InvalidDataException("Unexpected screen packet sequence or length.");
        PrepareNonce();
        Ensure(ref _encrypted, count + DeviceIdentity.TagBytes, maximum + DeviceIdentity.TagBytes);
        Ensure(ref _clear, count, maximum);
        await ReadAsync(stream, _encrypted, count + DeviceIdentity.TagBytes, ct).ConfigureAwait(false);
        _cipher!.Decrypt(_nonce, _encrypted.AsSpan(0, count), _encrypted.AsSpan(count, DeviceIdentity.TagBytes), _clear.AsSpan(0, count), _header);
        if (pilot)
        {
            var id = new byte[16];
            Array.Copy(_header, 13, id, 0, id.Length);
            Metadata = new(_header[12], new Guid(id));
        }
        _sequence++;
        return new ArraySegment<byte>(_clear, 0, count);
    }

    private void PrepareNonce()
    {
        if (!desktop && _sequence >= 100_000 || _sequence == ulong.MaxValue)
            throw new InvalidDataException("Screen packet limit exceeded.");
        if (desktop && _sequence % PacketsPerEpoch == 0)
        {
            var epoch = new byte[20];
            BinaryPrimitives.WriteUInt64BigEndian(epoch, 0x4C434445534B5631); // LCDESKV1
            BinaryPrimitives.WriteUInt32BigEndian(epoch.AsSpan(8), direction);
            BinaryPrimitives.WriteUInt64BigEndian(epoch.AsSpan(12), _sequence / PacketsPerEpoch);
            using var hmac = new HMACSHA256(key);
            var epochKey = hmac.ComputeHash(epoch);
            try
            {
                _cipher?.Dispose();
                _cipher = new AesGcm(epochKey, DeviceIdentity.TagBytes);
            }
            finally { Array.Clear(epochKey, 0, epochKey.Length); }
        }
        BinaryPrimitives.WriteUInt32BigEndian(_nonce, direction);
        BinaryPrimitives.WriteUInt64BigEndian(_nonce.AsSpan(4), _sequence);
    }

    private static async Task ReadAsync(Stream stream, byte[] buffer, int count, CancellationToken ct)
    {
        for (var offset = 0; offset < count;)
        {
            var read = await stream.ReadAsync(buffer, offset, count - offset, ct).ConfigureAwait(false);
            if (read == 0) throw new EndOfStreamException("Remote screen disconnected.");
            offset += read;
        }
    }

    private static void Ensure(ref byte[] buffer, int size, int cap)
    {
        if (buffer.Length >= size) return;
        var next = Math.Min(cap, Math.Max(size, Math.Max(1024, buffer.Length * 2)));
        Array.Clear(buffer, 0, buffer.Length);
        buffer = new byte[next];
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cipher?.Dispose();
        _cipher = null;
        Array.Clear(_encrypted, 0, _encrypted.Length);
        Array.Clear(_clear, 0, _clear.Length);
        _encrypted = _clear = Array.Empty<byte>();
    }
}
