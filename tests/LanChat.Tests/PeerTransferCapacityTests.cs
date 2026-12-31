using System.Net;
using System.Net.Sockets;
using System.Diagnostics;
using LanChat.Application;
using LanChat.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace LanChat.Tests;

public sealed class PeerTransferCapacityTests(ITestOutputHelper output)
{
    [Fact]
    public async Task LongLivedFileReadersLeaveControlAndRecoveryCapacity()
    {
        var cluster = Guid.NewGuid();
        var secret = FrameworkIO.RandomBytes(32);
        await using var source = new TestNode(cluster, secret, "source");
        await using var receiver = new TestNode(cluster, secret, "reader");
        await source.InitializeAsync(true);
        await receiver.InitializeAsync();
        var peer = await source.Store.GetNodeInfoAsync();
        var caller = await receiver.Store.GetIdentityAsync();
        var tls = receiver.Host.Services.GetRequiredService<ClusterTls>();
        var wire = receiver.Host.Services.GetRequiredService<WireProtocol>();
        var path = Path.Combine(source.Options.DataDirectory, "held-body.bin");
        using (var file = File.Create(path)) file.SetLength(16L * 1024 * 1024 + 17);
        var attachment = await source.Host.Services.GetRequiredService<IFileTransferService>().ImportLocalAsync(path);
        var transfer = FileTransferCrypto.TransferId(Convert.FromBase64String(attachment.FileKey!));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var held = new List<(TcpClient Client, Stream Stream)>();
        int admitted = 0;
        async Task<(TcpClient Client, Stream Stream)?> OpenReaderAsync()
        {
            var client = new TcpClient(AddressFamily.InterNetwork) { ReceiveBufferSize = 1024 };
            bool opened = false; Stream? stream = null;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            using var abort = deadline.Token.Register(client.Close);
            try
            {
                await client.ConnectAsync(IPAddress.Loopback, source.Options.ServicePort);
                // TLS stream lifetime is owned by the retained socket until our intentional reader exit.
                stream = await tls.ConnectAsync(client.GetStream(), deadline.Token);
                var request = Guid.NewGuid();
                await WireProtocol.WriteAsync(stream, wire.Encode(caller.NodeId, "FileDownload",
                    new { TransferId = transfer }, request), deadline.Token);
                var reply = await wire.ReadTcpResponseAsync(stream, caller.NodeId, request, "FileDownloadResponse",
                    deadline.Token, peer.NodeId);
                Assert.True(WireProtocol.Payload<FileAvailability>(reply).Available);
                opened = true;
                return (client, stream);
            }
            catch (Exception ex) when (!stop.IsCancellationRequested &&
                ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException or System.Security.Authentication.AuthenticationException)
            { return null; }
            finally { if (!opened) { try { stream?.Dispose(); } finally { client.Dispose(); } } }
        }

        async Task ProbeAsync()
        {
            using var client = new TcpClient(AddressFamily.InterNetwork);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(4));
            using var abort = deadline.Token.Register(client.Close);
            await client.ConnectAsync(IPAddress.Loopback, source.Options.ServicePort);
            using var stream = await tls.ConnectAsync(client.GetStream(), deadline.Token);
            var request = Guid.NewGuid();
            await WireProtocol.WriteAsync(stream, wire.Encode(caller.NodeId, "NodeInfo", new { }, request), deadline.Token);
            var reply = await wire.ReadTcpResponseAsync(stream, caller.NodeId, request, "NodeInfoResponse",
                deadline.Token, peer.NodeId);
            Assert.Equal(peer.NodeId, WireProtocol.Payload<NodeInfoDto>(reply).NodeId);
        }

        try
        {
            // Model multiple connected machines continuously downloading, not unauthenticated sockets.
            for (int n = 0; n < 32; n++)
            {
                var client = await OpenReaderAsync();
                if (client is null) continue;
                held.Add(client.Value); admitted++;
            }
            var elapsed = Stopwatch.StartNew();
            await ProbeAsync(); // Baseline exhausts all 32 general connection slots here.
            Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(4));
            output.WriteLine($"Admitted {admitted}/32; NodeInfo completed in {elapsed.ElapsedMilliseconds} ms.");
            Assert.Equal(24, admitted);
        }
        finally { foreach (var reader in held) { try { reader.Client.Dispose(); } finally { reader.Stream.Dispose(); } } }

        await TestNode.WaitUntilAsync(async () =>
        {
            var client = await OpenReaderAsync();
            if (client is null) return false;
            try { client.Value.Client.Dispose(); } finally { client.Value.Stream.Dispose(); }
            return true;
        }, 10);
        await ProbeAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OneWayReceiverWatchHandlesRealDisconnectButNotNormalCompletion(bool disconnect)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            using var peer = new TcpClient(AddressFamily.InterNetwork);
            await peer.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            using var sender = await listener.AcceptTcpClientAsync();
            using var transfer = new CancellationTokenSource();
            using var stop = new CancellationTokenSource();
            var watched = PeerConnectionManager.ObserveOneWayReceiverAsync(sender, transfer, stop.Token);
            await Task.Delay(300);
            Assert.False(transfer.IsCancellationRequested);
            if (disconnect)
            {
                peer.Client.Shutdown(SocketShutdown.Both);
                peer.Close();
                Assert.Same(watched, await Task.WhenAny(watched, Task.Delay(2500)));
                await watched;
                Assert.True(transfer.IsCancellationRequested);
            }
            else
            {
                stop.Cancel();
                await watched;
                Assert.False(transfer.IsCancellationRequested);
                // Stopping the watcher never closes a healthy socket.
                using var read = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                using var closes = read.Token.Register(peer.Close);
                await sender.GetStream().WriteAsync(new byte[] { 173 }, 0, 1, read.Token);
                var bytes = new byte[1];
                Assert.Equal(1, await peer.GetStream().ReadAsync(bytes, 0, 1, read.Token));
                Assert.Equal(173, bytes[0]);
            }
        }
        finally { listener.Stop(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedLosingProbeNeverMasksWinningRouteAndEveryLoserIsClosed(bool cancelCaller)
    {
        using var caller = new CancellationTokenSource();
        using var race = CancellationTokenSource.CreateLinkedTokenSource(caller.Token);
        var selected = new TrackedOwner();
        var failedDispose = new TrackedOwner(throwOnDispose: true);
        var cleanDispose = new TrackedOwner();
        var faulted = new TaskCompletionSource<IDisposable?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var onCancel = race.Token.Register(() => faulted.TrySetException(new Microsoft.Data.Sqlite.SqliteException("fixture", 5)));
        Task<IDisposable?>[] losers = [faulted.Task, Task.FromResult<IDisposable?>(failedDispose),
            Task.FromResult<IDisposable?>(cleanDispose)];
        var errors = new List<Exception>();
        if (cancelCaller) caller.Cancel();
        var retired = PeerFileTransferService.CompleteProbeRaceAsync(race, losers, value => value, selected, caller.Token, errors.Add);
        if (cancelCaller) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => retired);
        else await retired;
        Assert.Equal(2, errors.Count);
        Assert.True(failedDispose.Disposed && cleanDispose.Disposed);
        Assert.Equal(cancelCaller, selected.Disposed);
        if (!cancelCaller) selected.Dispose();
    }

    private sealed class TrackedOwner(bool throwOnDispose = false) : IDisposable
    {
        public bool Disposed { get; private set; }
        public void Dispose()
        {
            Disposed = true;
            if (throwOnDispose) throw new IOException("fixture");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SharedFolderBodyRenewsRoundDeadlineWithoutGui(bool sourceSide)
    {
        // Same production body codec and renewal callback; a short equivalent outer
        // deadline makes the old absolute 30 minute failure reproducible in CI.
        var data = new byte[8 * 65536 + 7];
        var key = FrameworkIO.RandomBytes(32);
        var hash = FrameworkIO.Hex(FrameworkIO.Hash(data));
        var interval = TimeSpan.FromMilliseconds(400);
        async Task Run(bool renewable)
        {
            using var wire = new MemoryStream();
            using var outer = new CancellationTokenSource(interval);
            void Activity() => outer.CancelAfter(interval);
            if (sourceSide)
            {
                using var delayed = new DelayedMemoryStream(data);
                await FileTransferCrypto.WriteAsync(delayed, wire, data.Length, hash, key, outer.Token,
                    renewable ? (Action)Activity : null);
                wire.Position = 0;
                using var decoded = new MemoryStream();
                await FileTransferCrypto.ReadAsync(wire, decoded, data.Length, hash, key, null, () => { }, default);
                Assert.Equal(data, decoded.ToArray());
            }
            else
            {
                await FileTransferCrypto.WriteAsync(new MemoryStream(data), wire, data.Length, hash, key, default);
                using var delayed = new DelayedMemoryStream(wire.ToArray());
                using var decoded = new MemoryStream();
                await FileTransferCrypto.ReadAsync(delayed, decoded, data.Length, hash, key,
                    renewable ? new SharedFolderService.ActivityProgress(Activity) : null, () => { }, outer.Token);
                Assert.Equal(data, decoded.ToArray());
            }
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(false));
        var elapsed = Stopwatch.StartNew();
        await Run(true);
        Assert.True(elapsed.Elapsed > interval);
        output.WriteLine($"Round survives {elapsed.ElapsedMilliseconds} ms with a {interval.TotalMilliseconds} ms idle deadline.");
    }

    private sealed class DelayedMemoryStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            await Task.Delay(90, cancellationToken);
            return await base.ReadAsync(buffer, offset, count, cancellationToken);
        }
    }

    [Theory]
    [InlineData(0, 30)]
    [InlineData(1L * 1024 * 1024 * 1024, 158)]
    [InlineData(20L * 1024 * 1024 * 1024, 2590)]
    public void PreHeaderWaitAllowsKnownLargeFilesAtConservativeDiskRate(long bytes, double seconds)
    {
        var actual = PeerFileTransferService.SourceResponseTimeout(bytes);
        Assert.Equal(TimeSpan.FromSeconds(seconds), actual);
        Assert.True(actual <= PeerFileTransferService.FilePreparationLimit);
        Assert.True(actual.TotalSeconds >= bytes / (30d * 1024 * 1024));
        Assert.Equal(TimeSpan.FromSeconds(30 + Math.Min(bytes, 1073741824L) / (8d * 1024 * 1024)),
            UpdatePackage.LanPreparationTimeout(bytes));
    }

    [Fact]
    public async Task SharedFolderReuseBudgetStopsSpeculativeCopyAndRequestsMissingFiles()
    {
        // Native private generation fixtures: old verified cache, new staging; no live root.
        var root = Path.Combine(Path.GetTempPath(), "LanChat.Tests", Guid.NewGuid().ToString("N"));
        var previous = Path.Combine(root, "previous");
        var target = Path.Combine(root, "target");
        Directory.CreateDirectory(previous); Directory.CreateDirectory(target);
        var first = new byte[] { 42, 43, 44 };
        File.WriteAllBytes(Path.Combine(previous, "good.dat"), first);
        File.WriteAllBytes(Path.Combine(previous, "slow.dat"), first);
        var items = new[] { "good.dat", "slow.dat", "third.dat" }.Select(name =>
            new FolderFile(name, first.Length, FrameworkIO.Hex(FrameworkIO.Hash(first)))).ToArray();
        using var caller = new CancellationTokenSource();
        using var reuse = CancellationTokenSource.CreateLinkedTokenSource(caller.Token);
        var called = new List<int>(); var accepted = new List<int>();
        var missing = await SharedFolderService.PlanMissingFilesAsync(items.Length, caller.Token, reuse.Token, async (index, token) =>
        {
            called.Add(index);
            if (index == 0) return await SharedFolderService.TryReuseAsync(previous, target, items[index], token);
            return await SharedFolderService.TryReuseAsync(previous, target, items[index], token, async (_, output, ct) =>
            {
                await output.WriteAsync(first, 0, 1, ct);
                reuse.Cancel(); // simulated deadline mid-copy, no dependence on disk timing
                ct.ThrowIfCancellationRequested();
                return FrameworkIO.Hash(first);
            });
        }, accepted.Add);
        Assert.Equal(new[] { 0, 1 }, called);
        Assert.Equal(new[] { 0 }, accepted);
        Assert.Equal(new[] { 1, 2 }, missing);
        Assert.False(File.Exists(Path.Combine(target, "slow.dat")));
        Assert.Equal(first, File.ReadAllBytes(Path.Combine(target, "good.dat")));
        // New transfer can now create the missing file at the exact staging path.
        using var newFile = SharedFolderPaths.CreateFile(Path.Combine(target, "slow.dat"));
        newFile.Stream.Write(first, 0, first.Length);
    }
}