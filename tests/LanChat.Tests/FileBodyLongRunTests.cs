using System.Net;
using System.Net.Sockets;
using LanChat.Infrastructure;
using Xunit;

namespace LanChat.Tests;

public sealed class FileBodyLongRunTests
{
    [Fact]
    public async Task LargePayloadAndManySmallTransfersUseBoundedBuffersAndVerifyEveryOutput()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        // Do not allocate file-sized fixtures; exercise length arithmetic and bounded I/O.
        await TransferAsync(128L * 1024 * 1024 + 17, stop.Token);
        // Simulate two independent active downloads with surrounding small files.
        for (int i=0; i<20; i++)
            await Task.WhenAll(TransferAsync(i * 97L, stop.Token), TransferAsync(65_536L + i, stop.Token));
    }

    private static async Task TransferAsync(long size, CancellationToken ct)
    {
        var key = FrameworkIO.RandomBytes(32);
        using var source = new ZeroSource(size);
        var hash = FrameworkIO.Hex(await FrameworkIO.HashAsync(source, ct));
        source.Position = 0;
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            using var receiver = new TcpClient(AddressFamily.InterNetwork);
            var connect = receiver.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            using var sender = await listener.AcceptTcpClientAsync();
            await connect;
            using var cleanup = ct.Register(() => { receiver.Close(); sender.Close(); });
            using var sink = new CountingSink();
            await Task.WhenAll(
                FileTransferCrypto.ReadAsync(receiver.GetStream(), sink, size, hash, key, null, receiver.Close, ct),
                FileTransferCrypto.WriteAsync(source, sender.GetStream(), size, hash, key, ct));
            Assert.Equal(size, sink.Count);
            Assert.InRange(sink.BiggestWrite, 0, 65_536);
            Assert.InRange(source.BiggestRead, 0, 65_536);
        }
        finally { listener.Stop(); }
    }

    private sealed class ZeroSource(long length) : Stream
    {
        internal int BiggestRead;
        public override long Position { get; set; }
        public override long Length => length;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override int Read(byte[] buffer,int offset,int count)
        {
            var n = (int)Math.Min(length-Position,count);
            BiggestRead = Math.Max(BiggestRead,count);
            Array.Clear(buffer,offset,n); Position+=n; return n;
        }
        public override Task<int> ReadAsync(byte[] b,int o,int n,CancellationToken ct) { ct.ThrowIfCancellationRequested(); return Task.FromResult(Read(b,o,n)); }
        public override void Flush() {}
        public override void SetLength(long value) => throw new NotSupportedException();
        public override long Seek(long offset,SeekOrigin origin) => throw new NotSupportedException();
        public override void Write(byte[] b,int o,int n) => throw new NotSupportedException();
    }

    private sealed class CountingSink : MemoryStream
    {
        internal long Count;
        internal int BiggestWrite;
        public override Task WriteAsync(byte[] b,int o,int n,CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested(); Count+=n; BiggestWrite=Math.Max(BiggestWrite,n);
            return Task.CompletedTask;
        }
    }
}
