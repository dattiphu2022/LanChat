using System.IO.Compression;

namespace LanChat.Infrastructure;

/// <summary>Ordered, lossless frames over a fixed grid: the decoder does not trust remote coordinates.</summary>
internal sealed class RemoteScreenDelta(int width, int height)
{
    internal const int MaxWidth = 1920, MaxHeight = 1080, BytesPerPixel = 4, Tile = 128;
    internal const int MaxPacket = MaxWidth * MaxHeight * BytesPerPixel + 64 * 1024;
    private readonly int _stride = Valid(width, height) ? width * BytesPerPixel : throw new InvalidDataException("Screen size is not supported.");
    private readonly int _columns = (width + Tile - 1) / Tile;
    private readonly int _rows = (height + Tile - 1) / Tile;
    internal int Pixels => _stride * height;
    internal int Tiles => _columns * _rows;
    internal static bool Valid(int width, int height) => width is > 0 and <= MaxWidth && height is > 0 and <= MaxHeight;

    private (int X, int Y, int RowBytes, int Count) GetTile(int index)
    {
        var x = index % _columns * Tile;
        var y = index / _columns * Tile;
        return (x, y, Math.Min(Tile, width - x) * BytesPerPixel, Math.Min(Tile, height - y));
    }

    private bool Changed(byte[] current, byte[] previous, int i)
    {
        var (x, y, bytes, rows) = GetTile(i);
        var offset = y * _stride + x * BytesPerPixel;
        for (var row = 0; row < rows; row++, offset += _stride)
            if (!current.AsSpan(offset, bytes).SequenceEqual(previous.AsSpan(offset, bytes))) return true;
        return false;
    }

    internal sealed class Encoder(RemoteScreenDelta owner) : IDisposable
    {
        private readonly ushort[] _indices = new ushort[owner.Tiles];
        private readonly byte[] _tile = new byte[Tile * Tile * BytesPerPixel + 2];
        private readonly MemoryStream _encoded = new(capacity: Math.Min(owner.Pixels + 65536, MaxPacket));
        internal ArraySegment<byte> Encode(byte[] current, byte[]? previous)
        {
            if (current.Length != owner.Pixels || (previous is not null && previous.Length != owner.Pixels))
                throw new ArgumentException("Unexpected screen source dimensions.");
            var count = 0;
            for (var i = 0; i < owner.Tiles; i++)
                if (previous is null || owner.Changed(current, previous, i)) _indices[count++] = (ushort)i;
            if (count == 0) return new ArraySegment<byte>(Array.Empty<byte>());
            _encoded.Position = 0;
            _encoded.SetLength(0);
            using (var compressed = new DeflateStream(_encoded, CompressionLevel.Fastest, leaveOpen: true))
            {
                WriteIndex(compressed, count);
                for (var index = 0; index < count; index++)
                {
                    var i = _indices[index];
                    _tile[0] = (byte)i;
                    _tile[1] = (byte)(i >> 8);
                    var (x, y, bytes, rows) = owner.GetTile(i);
                    var offset = y * owner._stride + x * BytesPerPixel;
                    for (var row = 0; row < rows; row++, offset += owner._stride)
                        Buffer.BlockCopy(current, offset, _tile, 2 + row * bytes, bytes);
                    compressed.Write(_tile, 0, 2 + rows * bytes);
                }
            }
            if (_encoded.Length > MaxPacket) throw new InvalidDataException("Screen frame is too large.");
            return new ArraySegment<byte>(_encoded.GetBuffer(), 0, checked((int)_encoded.Length));
        }
        private static void WriteIndex(Stream stream, int value)
        {
            stream.WriteByte((byte)value);
            stream.WriteByte((byte)(value >> 8));
        }
        public void Dispose()
        {
            Array.Clear(_tile, 0, _tile.Length);
            if (_encoded.TryGetBuffer(out var data) && data.Array is not null) Array.Clear(data.Array, 0, data.Array.Length);
            _encoded.Dispose();
        }
    }

    internal void Apply(ArraySegment<byte> encoded, byte[] target, bool first)
    {
        if (encoded.Count <= 0 || encoded.Count > MaxPacket || target.Length != Pixels)
            throw new InvalidDataException("Screen frame is invalid.");
        using var input = new MemoryStream(encoded.Array!, encoded.Offset, encoded.Count, writable: false);
        using var compressed = new DeflateStream(input, CompressionMode.Decompress);
        var count = ReadIndex(compressed);
        if (count <= 0 || count > Tiles || (first && count != Tiles))
            throw new InvalidDataException("Screen frame is not a complete base or valid update.");
        var last = -1;
        for (var j = 0; j < count; j++)
        {
            var index = ReadIndex(compressed);
            if (index <= last || index >= Tiles) throw new InvalidDataException("Invalid screen tile order.");
            last = index;
            var (x, y, bytes, rows) = GetTile(index);
            var offset = y * _stride + x * BytesPerPixel;
            for (var row = 0; row < rows; row++, offset += _stride)
            {
                for (var n = 0; n < bytes;)
                {
                    var read = compressed.Read(target, offset + n, bytes - n);
                    if (read == 0) throw new EndOfStreamException("Truncated screen tile.");
                    n += read;
                }
            }
        }
        if (compressed.ReadByte() != -1) throw new InvalidDataException("Unexpected screen frame data.");
    }

    private static int ReadIndex(Stream stream)
    {
        var low = stream.ReadByte();
        var high = stream.ReadByte();
        if (low == -1 || high == -1) throw new EndOfStreamException("Truncated screen frame header.");
        return low | high << 8;
    }
}
