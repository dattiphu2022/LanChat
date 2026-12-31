using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using LanChat.Infrastructure;
using Xunit;

namespace LanChat.Tests;

public sealed class FileBodyProgressTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LiveFragmentedV4OnLoopbackCanExceedOneFrameDeadline(bool relay)
    {
        var payload = FrameworkIO.RandomBytes(65_537);
        var key = FrameworkIO.RandomBytes(32);
        var hash = FrameworkIO.Hex(FrameworkIO.Hash(payload));
        using var encoded = new MemoryStream();
        var writes = 0;
        await FileTransferCrypto.WriteAsync(new MemoryStream(payload), encoded, payload.Length, hash, key, default, () => writes++);
        Assert.Equal(3, writes); // salt plus two encrypted frames
        var bytes = encoded.ToArray();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            using var receiver = new TcpClient(AddressFamily.InterNetwork);
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var connecting = receiver.ConnectAsync(IPAddress.Loopback, port);
            using var sender = await listener.AcceptTcpClientAsync();
            await connecting;
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var idle = TimeSpan.FromMilliseconds(600);
            using var stopSockets = limit.Token.Register(() => { receiver.Close(); sender.Close(); });
            using var dest = new MemoryStream();
            var elapsed = Stopwatch.StartNew();
            var forwarded = 0;
            var read = relay
                ? FileTransferCrypto.RelayAsync(receiver.GetStream(), dest, payload.Length, receiver.Close, limit.Token, () => forwarded++, idle)
                : FileTransferCrypto.ReadAsync(receiver.GetStream(), dest, payload.Length, hash, key, null, receiver.Close, limit.Token, idle);
            // ~1.3s to deliver a complete frame. All individual gaps are much shorter than 600ms.
            for (int i = 0; i < bytes.Length; i += 4096)
            {
                await sender.GetStream().WriteAsync(bytes, i, Math.Min(4096, bytes.Length - i), limit.Token);
                if (i + 4096 < bytes.Length) await Task.Delay(80, limit.Token);
            }
            await read;
            Assert.True(elapsed.Elapsed > idle);
            Assert.Equal(relay ? bytes : payload, dest.ToArray());
            if (relay) Assert.InRange(forwarded, 2, bytes.Length);
        }
        finally { listener.Stop(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SilentPeerOrCallerCancellationClosesPendingReadExactlyOnce(bool cancel)
    {
        // This mimics older streams which do not observe cancellation until their socket is closed.
        var closed = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        using var caller = new CancellationTokenSource();
        using var reader = new TransferIdleReader(caller.Token, () =>
        {
            Interlocked.Increment(ref count); closed.TrySetResult(0);
        }, cancel ? TimeSpan.FromMinutes(1) : TimeSpan.FromMilliseconds(150));
        using var input = new PendingStream(closed.Task);
        var pending = reader.FillAsync(input, new byte[128], 128);
        if (cancel) caller.Cancel();
        Assert.Same(pending, await Task.WhenAny(pending, Task.Delay(4000)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task ProcessingBetweenFramesDoesNotConsumeNetworkIdleBudgetAndEofIsNotProgress()
    {
        var count = 0;
        using var reader = new TransferIdleReader(default, () => count++, TimeSpan.FromMilliseconds(100));
        using var input = new MemoryStream(new byte[] { 42, 43 });
        var b = new byte[1];
        await reader.FillAsync(input, b, 1);
        await Task.Delay(350);
        await reader.FillAsync(input, b, 1);
        Assert.Equal(43, (int)b[0]);
        await Assert.ThrowsAsync<EndOfStreamException>(() => reader.FillAsync(input, b, 1));
        Assert.Equal(0, count);
    }

    private sealed class PendingStream(Task<int> read) : MemoryStream
    {
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => read;
    }

    [Fact]
    public async Task SlowUpstreamRelayContinuallyFeedsDownstreamIdleReader()
    {
        var payload = FrameworkIO.RandomBytes(65_537);
        var key = FrameworkIO.RandomBytes(32);
        var hash = FrameworkIO.Hex(FrameworkIO.Hash(payload));
        using var encoded = new MemoryStream();
        await FileTransferCrypto.WriteAsync(new MemoryStream(payload), encoded, payload.Length, hash, key, default);
        var bytes = encoded.ToArray();
        var upstream = new TcpListener(IPAddress.Loopback, 0);
        var downstream = new TcpListener(IPAddress.Loopback, 0);
        upstream.Start(); downstream.Start();
        try
        {
            using var first = new TcpClient(AddressFamily.InterNetwork);
            using var last = new TcpClient(AddressFamily.InterNetwork);
            var openUp = first.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)upstream.LocalEndpoint).Port);
            using var relayIn = await upstream.AcceptTcpClientAsync(); await openUp;
            var openDown = last.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)downstream.LocalEndpoint).Port);
            using var relayOut = await downstream.AcceptTcpClientAsync(); await openDown;
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var abort = stop.Token.Register(() => { first.Close(); last.Close(); relayIn.Close(); relayOut.Close(); });
            using var decoded = new MemoryStream();
            var idle = TimeSpan.FromMilliseconds(650);
            var transfer = FileTransferCrypto.RelayAsync(relayIn.GetStream(), relayOut.GetStream(), payload.Length, relayIn.Close,
                stop.Token, null, idle);
            var receive = FileTransferCrypto.ReadAsync(last.GetStream(), decoded, payload.Length, hash, key, null, last.Close,
                stop.Token, idle);
            async Task Send()
            {
                for (int i = 0; i < bytes.Length; i += 4096)
                {
                    await first.GetStream().WriteAsync(bytes, i, Math.Min(4096, bytes.Length - i), stop.Token);
                    if (i + 4096 < bytes.Length) await Task.Delay(85, stop.Token);
                }
            }
            // The old relay waits >1.2s for a complete 64KiB block before forwarding even
            // the salt, making a downstream 650ms idle reader time out despite upstream activity.
            await Task.WhenAll(Send(), transfer, receive);
            Assert.Equal(payload, decoded.ToArray());
        }
        finally { upstream.Stop(); downstream.Stop(); }
    }
}