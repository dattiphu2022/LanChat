using System.Buffers.Binary;
using System.Diagnostics;
using System.Drawing;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using LanChat.Application;
using LanChat.Infrastructure;
using LanChat.WinForms.Forms;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;
using Xunit.Abstractions;

namespace LanChat.Tests;

public sealed partial class RemoteScreenTests(ITestOutputHelper output)
{
    [Fact]
    public void OrdinaryDisplayCaptureIncludesLayeredWindowsForBothCopyPaths()
    {
        Assert.Equal(0x00CC0020 | 0x40000000, GdiScreenSource.CaptureRasterOperation);
    }

    [Fact]
    public void Native1080pIsPreservedAndOtherSizesNeverUpscaleOrExceedBounds()
    {
        Assert.Equal((1920, 1080), GdiScreenSource.Fit(new Rectangle(0, 0, 1920, 1080)));
        Assert.Equal((1280, 720), GdiScreenSource.Fit(new Rectangle(-1280, 0, 1280, 720)));
        Assert.Equal((1920, 1080), GdiScreenSource.Fit(new Rectangle(0, 0, 3840, 2160)));
        Assert.Equal((607, 1080), GdiScreenSource.Fit(new Rectangle(0, 0, 1080, 1920)));
        Assert.Throws<InvalidDataException>(() => new RemoteScreenDelta(1921, 1080));
        Assert.Throws<InvalidDataException>(() => new RemoteScreenDelta(1, 1081));
    }

    [Fact]
    public void Lossless1080pFullThenDeltaSuppressesUnchangedAndMeasuresSyntheticWork()
    {
        var codec = new RemoteScreenDelta(1920, 1080);
        using var sender = new RemoteScreenDelta.Encoder(codec);
        var source = new byte[codec.Pixels]; var previous = new byte[source.Length]; var received = new byte[source.Length];
        new Random(145).NextBytes(source); Buffer.BlockCopy(source, 0, previous, 0, source.Length);
        var begin = Stopwatch.StartNew();
        var first = sender.Encode(source, null); codec.Apply(first, received, first: true);
        var firstMs = begin.Elapsed.TotalMilliseconds;
        var firstBytes = first.Count;
        Assert.True(source.AsSpan().SequenceEqual(received));
        Assert.InRange(firstBytes, 1, RemoteScreenDelta.MaxPacket);
        Assert.Equal(0, sender.Encode(source, previous).Count);
        source[0] ^= 77;
        var partial = sender.Encode(source, previous);
        Assert.Throws<InvalidDataException>(() => codec.Apply(partial, received, first: true));
        source[0] ^= 77;
        var times = new List<double>(); var bytes = new List<int>();
        using var process = Process.GetCurrentProcess();
        var beforeCpu = process.TotalProcessorTime;
        var wall = Stopwatch.StartNew();
        for (var i = 0; i < 20; i++)
        {
            var o = i * 48 * 4;
            for (var x = 0; x < 32; x++) source[o + x] ^= 77;
            var t = Stopwatch.StartNew();
            var diff = sender.Encode(source, previous);
            codec.Apply(diff, received, first: false);
            times.Add(t.Elapsed.TotalMilliseconds);
            bytes.Add(diff.Count);
            Assert.True(source.AsSpan().SequenceEqual(received));
            Assert.True(diff.Count < firstBytes / 25);
            Buffer.BlockCopy(source, 0, previous, 0, source.Length);
        }
        var cpu = (process.TotalProcessorTime - beforeCpu).TotalMilliseconds;
        times.Sort(); bytes.Sort();
        output.WriteLine($"Synthetic 1080p codec; initial {firstBytes:N0} bytes / {firstMs:F1} ms; deltas p50/p95 {times[9]:F1}/{times[18]:F1} ms, {bytes[9]:N0}/{bytes[18]:N0} bytes; process CPU {cpu:F1} ms / wall {wall.Elapsed.TotalMilliseconds:F1} ms; no GDI, UI, network, or per-session RAM measurement.");
    }

    [Fact]
    public void DecoderRejectsEmptyRepeatAndOutOfRangeTiles()
    {
        var codec = new RemoteScreenDelta(129, 129);
        var result = new byte[codec.Pixels];
        Assert.Throws<InvalidDataException>(() => codec.Apply(new ArraySegment<byte>(Array.Empty<byte>()), result, first: true));
        ArraySegment<byte> Pack(params byte[] data)
        {
            using var sink = new MemoryStream();
            using (var zipper = new DeflateStream(sink, CompressionLevel.Fastest, true)) zipper.Write(data, 0, data.Length);
            return new ArraySegment<byte>(sink.ToArray());
        }
        Assert.Throws<InvalidDataException>(() => codec.Apply(Pack(0, 0), result, first: false));
        Assert.Throws<InvalidDataException>(() => codec.Apply(Pack(1, 0, 4, 0), result, first: false));
        Assert.Throws<EndOfStreamException>(() => codec.Apply(Pack(1, 0, 0, 0), result, first: false));
    }

    [Fact]
    public async Task PacketsRejectReplayDirectionTamperingAndOversizedHeaderBeforeAllocating()
    {
        var key = FrameworkIO.RandomBytes(32);
        using var sender = new RemoteScreenPackets(key, 123, 32);
        using var correct = new RemoteScreenPackets(key, 123, 32);
        using var wrongDirection = new RemoteScreenPackets(key, 456, 32);
        using var buffer = new MemoryStream();
        await sender.WriteAsync(buffer, new ArraySegment<byte>(new byte[] { 5, 6, 7 }), default);
        var bytes = buffer.ToArray();
        using var replay = new MemoryStream(bytes.Concat(bytes).ToArray());
        Assert.Equal(new byte[] { 5, 6, 7 }, (await correct.ReadAsync(replay, default)).ToArray());
        await Assert.ThrowsAsync<InvalidDataException>(() => correct.ReadAsync(replay, default));
        await Assert.ThrowsAnyAsync<CryptographicException>(() => wrongDirection.ReadAsync(new MemoryStream(bytes), default));
        bytes[bytes.Length - 1] ^= 1;
        using var verifier = new RemoteScreenPackets(key, 123, 32);
        await Assert.ThrowsAnyAsync<CryptographicException>(() => verifier.ReadAsync(new MemoryStream(bytes), default));
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(8), RemoteScreenDelta.MaxPacket + 1);
        await Assert.ThrowsAsync<InvalidDataException>(() => verifier.ReadAsync(new MemoryStream(bytes), default));
    }

    [Theory]
    [InlineData("10.0.3.2", "10.0.3.55", "255.255.255.0", true)]
    [InlineData("10.0.3.2", "10.0.4.55", "255.255.255.0", false)]
    [InlineData("10.0.3.2", "127.0.0.1", "255.255.255.0", false)]
    [InlineData("10.0.3.2", "10.0.4.55", "0.0.0.0", false)]
    public void ChecksActualOnLinkIpv4(string local, string remote, string mask, bool result) =>
        Assert.Equal(result, RemoteScreenService.SubnetContains(IPAddress.Parse(local), IPAddress.Parse(remote), IPAddress.Parse(mask)));

    [Fact]
    public async Task SyntheticPeersNeedConsentAndOnlyOneSessionThenSharerCanStop()
    {
        var cluster = Guid.NewGuid(); var secret = FrameworkIO.RandomBytes(32);
        await using var owner = new TestNode(cluster, secret, "DEMO sharer");
        await using var viewer = new TestNode(cluster, secret, "DEMO viewer");
        var pair = await PairAsync(owner, viewer);
        using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var stop = new CancellationTokenSource();
        var presented = new TaskCompletionSource<RemoteScreenOffer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var approved = new TaskCompletionSource<RemoteScreenApproval?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var received = new TaskCompletionSource<RemoteScreenFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowAcknowledgment = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var opens = 0; var closes = 0; var frames = 0; byte sampled = 0;
        using var listener = Get(owner).Listen((offer, _) => { presented.TrySetResult(offer); return approved.Task; });
        var watching = Get(viewer).ViewAsync(pair.Conversation, (frame, _) =>
        {
            Interlocked.Increment(ref frames);
            sampled = frame.Pixels[0]; received.TrySetResult(frame); return allowAcknowledgment.Task;
        }, wait.Token);
        await Task.WhenAny(presented.Task, watching, Task.Delay(6000, wait.Token));
        Assert.True(presented.Task.IsCompleted, watching.Exception?.ToString());
        Assert.Equal(pair.Viewer.NodeId, (await presented.Task).ViewerNodeId);
        Assert.Equal(0, opens); Assert.Equal(0, frames);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Get(viewer).ViewAsync(pair.Conversation, (_, _) => Task.CompletedTask, wait.Token));
        approved.SetResult(new RemoteScreenApproval(1920, 1080, () =>
        {
            Interlocked.Increment(ref opens);
            return new SyntheticFrame();
        }, stop.Token, () => Interlocked.Increment(ref closes)));
        await Task.WhenAny(received.Task, watching, Task.Delay(7000, wait.Token));
        Assert.True(received.Task.IsCompleted, watching.Exception?.ToString());
        var frameInfo = await received.Task;
        Assert.Equal((1920, 1080), (frameInfo.Width, frameInfo.Height)); Assert.Equal((byte)42, sampled);
        stop.Cancel(); allowAcknowledgment.TrySetResult(true);
        var outcome = await Record.ExceptionAsync(() => watching);
        Assert.NotNull(outcome);
        await TestNode.WaitUntilAsync(() => Task.FromResult(Volatile.Read(ref closes) == 1));
        Assert.Equal(1, opens); Assert.Equal(1, frames);
    }

    [Fact]
    public async Task DeniedRequestAndUnavailableFeatureProduceNoFrames()
    {
        var cluster = Guid.NewGuid(); var secret = FrameworkIO.RandomBytes(32);
        await using var owner = new TestNode(cluster, secret);
        await using var viewer = new TestNode(cluster, secret);
        var pair = await PairAsync(owner, viewer);
        using var expire = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var calls = 0; var frames = 0;
        Task Frame(RemoteScreenFrame f, CancellationToken _) { Interlocked.Increment(ref frames); return Task.CompletedTask; }
        await Assert.ThrowsAnyAsync<IOException>(() => Get(viewer).ViewAsync(pair.Conversation, Frame, expire.Token));
        using var listener = Get(owner).Listen((_, _) => { Interlocked.Increment(ref calls); return Task.FromResult<RemoteScreenApproval?>(null); });
        var error = await Assert.ThrowsAnyAsync<IOException>(() => Get(viewer).ViewAsync(pair.Conversation, Frame, expire.Token));
        Assert.Contains("chưa đồng ý", error.Message); Assert.Equal(1, calls); Assert.Equal(0, frames);
    }

    [Fact]
    public async Task WrongViewerIdentityDoesNotDisplayConsent()
    {
        var cluster = Guid.NewGuid(); var secret = FrameworkIO.RandomBytes(32);
        await using var owner = new TestNode(cluster, secret);
        await using var viewer = new TestNode(cluster, secret);
        var pair = await PairAsync(owner, viewer);
        using var expire = new CancellationTokenSource(TimeSpan.FromSeconds(7));
        var offers = 0;
        using var listener = Get(owner).Listen((_, _) => { Interlocked.Increment(ref offers); return Task.FromResult<RemoteScreenApproval?>(null); });
        using var client = new TcpClient(AddressFamily.InterNetwork);
        using var abort = expire.Token.Register(client.Close);
        await client.ConnectAsync(IPAddress.Loopback, owner.Options.ServicePort, expire.Token);
        using var stream = await viewer.Host.Services.GetRequiredService<ClusterTls>().ConnectAsync(client.GetStream(), expire.Token);
        var request = new { pair.Conversation, Viewer = pair.Viewer.NodeId, ViewerUser = Guid.NewGuid(),
            Owner = pair.Owner.NodeId, OwnerUser = pair.Owner.User.Id };
        var wire = viewer.Host.Services.GetRequiredService<WireProtocol>();
        await WireProtocol.WriteAsync(stream, wire.Encode(pair.Viewer.NodeId, RemoteScreenService.RequestType, request, Guid.NewGuid()), expire.Token);
        await Assert.ThrowsAnyAsync<IOException>(() => WireProtocol.ReadAsync(stream, expire.Token));
        Assert.Equal(0, offers);
    }


    [Fact]
    public async Task KnownClusterMemberCannotSpoofTrustedDeviceProof()
    {
        var cluster = Guid.NewGuid(); var secret = FrameworkIO.RandomBytes(32);
        await using var owner = new TestNode(cluster, secret);
        await using var viewer = new TestNode(cluster, secret);
        await using var imposter = new TestNode(cluster, secret);
        var pair = await PairAsync(owner, viewer);
        await imposter.InitializeAsync();
        using var expire = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var offers = 0;
        using var listener = Get(owner).Listen((_, _) => { Interlocked.Increment(ref offers); return Task.FromResult<RemoteScreenApproval?>(null); });
        using var client = new TcpClient(AddressFamily.InterNetwork);
        using var abort = expire.Token.Register(client.Close);
        await client.ConnectAsync(IPAddress.Loopback, owner.Options.ServicePort, expire.Token);
        using var stream = await imposter.Host.Services.GetRequiredService<ClusterTls>().ConnectAsync(client.GetStream(), expire.Token);
        var hello = new { pair.Conversation, Viewer = pair.Viewer.NodeId, ViewerUser = pair.Viewer.User.Id,
            Owner = pair.Owner.NodeId, OwnerUser = pair.Owner.User.Id };
        var wire = imposter.Host.Services.GetRequiredService<WireProtocol>();
        var request = Guid.NewGuid();
        await WireProtocol.WriteAsync(stream, wire.Encode(pair.Viewer.NodeId, RemoteScreenService.RequestType, hello, request), expire.Token);
        var challenge = await wire.ReadTcpResponseAsync(stream, pair.Viewer.NodeId, request, "ScreenViewV1Challenge", expire.Token, pair.Owner.NodeId);
        var payload = WireProtocol.Payload<JsonElement>(challenge);
        var body = payload.GetProperty("Body");
        var proof = new { Body = body, Signature = imposter.Host.Services.GetRequiredService<ChatStore>().SignRemoteScreen("proof", body) };
        await WireProtocol.WriteAsync(stream, wire.Encode(pair.Viewer.NodeId, "ScreenViewV1Proof", proof, Guid.NewGuid()), expire.Token);
        await Assert.ThrowsAnyAsync<IOException>(() => WireProtocol.ReadAsync(stream, expire.Token));
        Assert.Equal(0, offers);
    }

    [Fact]
    public async Task ViewerDisconnectCancelsPendingConsentAndNeverStartsCapture()
    {
        var cluster = Guid.NewGuid(); var secret = FrameworkIO.RandomBytes(32);
        await using var owner = new TestNode(cluster, secret);
        await using var viewer = new TestNode(cluster, secret);
        var pair = await PairAsync(owner, viewer);
        var presented = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var opened = 0; var frames = 0;
        using var stop = new CancellationTokenSource();
        using var viewerTime = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var listener = Get(owner).Listen(async (_, token) =>
        {
            using var end = token.Register(() => cancelled.TrySetResult(true));
            presented.SetResult(true);
            await cancelled.Task;
            // Simulate clicking approval while the remote viewer is already disconnecting.
            return new RemoteScreenApproval(1, 1, () => { Interlocked.Increment(ref opened); return new SyntheticFrame(); }, stop.Token, () => { });
        });
        var watching = Get(viewer).ViewAsync(pair.Conversation, (_, _) => { Interlocked.Increment(ref frames); return Task.CompletedTask; }, viewerTime.Token);
        Assert.Same(presented.Task, await Task.WhenAny(presented.Task, watching, Task.Delay(6000)));
        viewerTime.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => watching);
        Assert.Same(cancelled.Task, await Task.WhenAny(cancelled.Task, Task.Delay(5000)));
        Assert.Equal(0, opened);
        Assert.Equal(0, frames);
    }

    [Fact]
    public async Task PacingOfMovingFrameObservesStopWithoutWaitingToFlush()
    {
        using var sender = new RemoteScreenPackets(FrameworkIO.RandomBytes(32), 507, 1024 * 1024);
        using var stream = new MemoryStream();
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(120));
        var clock = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            sender.WriteAsync(stream, new ArraySegment<byte>(new byte[512 * 1024]), stop.Token, 64 * 1024));
        Assert.InRange(stream.Length, 1, 128 * 1024);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3));
    }

    private static IRemoteScreenService Get(TestNode node) => node.Host.Services.GetRequiredService<IRemoteScreenService>();
    private static async Task<(Guid Conversation, NodeInfoDto Owner, NodeInfoDto Viewer)> PairAsync(TestNode owner, TestNode viewer)
    {
        await owner.InitializeAsync(); await viewer.InitializeAsync();
        owner.Host.Services.GetRequiredService<RemoteScreenService>().AllowLoopbackForTests = true;
        viewer.Host.Services.GetRequiredService<RemoteScreenService>().AllowLoopbackForTests = true;
        var a = await owner.Store.GetNodeInfoAsync(); var b = await viewer.Store.GetNodeInfoAsync();
        await owner.Store.RememberPeerAsync(b, "127.0.0.1"); await viewer.Store.RememberPeerAsync(a, "127.0.0.1");
        var conversation = await owner.Store.OpenDirectAsync(b.User.Id);
        Assert.Equal(conversation, await viewer.Store.OpenDirectAsync(a.User.Id));
        await owner.Host.StartAsync();
        return (conversation, a, b);
    }
    private sealed class SyntheticFrame : IRemoteScreenSource
    {
        public void Capture(byte[] target) { target[0] = 42; }
        public void Dispose() { }
    }
}
