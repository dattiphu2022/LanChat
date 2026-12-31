using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using LanChat.Application;
using LanChat.Domain;
using LanChat.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace LanChat.Tests;

public sealed class FileRouteLatencyTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("alternate")]
    [InlineData("relay")]
    [InlineData("negative-first")]
    [InlineData("interrupted-winner")]
    [InlineData("cancel")]
    [InlineData("wrong-node")]
    [InlineData("slow-primary")]
    public async Task OnlinePeerWithMultipleInterfacesChoosesAnAuthenticatedHeader(string scenario)
    {
        var cluster = Guid.NewGuid(); var secret = FrameworkIO.RandomBytes(32);
        await using var sender = new TestNode(cluster, secret, "source");
        await using var receiver = new TestNode(cluster, secret, "receiver");
        await sender.InitializeAsync(); await receiver.InitializeAsync(); // No discovery / physical interfaces.
        var peer = await sender.Store.GetNodeInfoAsync();
        var payload = FrameworkIO.RandomBytes(145_007);
        var input = Path.Combine(sender.Options.DataDirectory, "fixture.bin");
        File.WriteAllBytes(input, payload);
        var item = await sender.Host.Services.GetRequiredService<IFileTransferService>().ImportLocalAsync(input);
        var receiving = receiver.Host.Services.GetRequiredService<IFileTransferService>();
        var directory = receiver.Host.Services.GetRequiredService<ChatStore>();
        var wire = sender.Host.Services.GetRequiredService<WireProtocol>();
        var tls = sender.Host.Services.GetRequiredService<ClusterTls>();

        // Two real loopback addresses, same authenticated peer. Presence alone does not
        // prove that its preferred file listener can return a usable header.
        var preferred = new TcpListener(IPAddress.Parse("127.0.0.2"), 0);
        var alternate = new TcpListener(IPAddress.Loopback, 0);
        preferred.Start(); alternate.Start();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var close = stop.Token.Register(() => { preferred.Stop(); alternate.Stop(); });
        using var user = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        var primaryReads = 0; var alternateReads = 0; var relayReads = 0;
        var both = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var negativeSent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var wakeNegative = stop.Token.Register(() => negativeSent.TrySetCanceled());
        using var wake = stop.Token.Register(() => both.TrySetCanceled());
        var primary = (IPEndPoint)preferred.LocalEndpoint;
        var secondary = (IPEndPoint)alternate.LocalEndpoint;
        sender.Options.ServicePort = primary.Port;
        await directory.RememberPeerAsync(await sender.Store.GetNodeInfoAsync(), primary.Address.ToString());
        sender.Options.ServicePort = secondary.Port;
        await directory.ObservePeerAsync(await sender.Store.GetNodeInfoAsync(), secondary.Address.ToString(), ChatStore.PeerObservation.Discovery, default);
        Assert.Equal(PresenceStatus.Online, Assert.Single(await directory.GetUsersAsync()).Presence);

        async Task Serve(TcpListener listener, bool first)
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    using var client = await listener.AcceptTcpClientAsync();
                    using var abort = stop.Token.Register(client.Close);
                    using var stream = await tls.AcceptAsync(client.GetStream(), stop.Token);
                    var req = await wire.ReadTcpRequestAsync(stream, peer.NodeId, stop.Token);
                    var relay = req.MessageType == "FileRelay";
                    Assert.True(relay || req.MessageType == "FileDownload");
                    if (first) Interlocked.Increment(ref primaryReads);
                    else Interlocked.Increment(ref alternateReads);
                    if (relay) Interlocked.Increment(ref relayReads);
                    if (Volatile.Read(ref primaryReads) != 0 && Volatile.Read(ref alternateReads) != 0) both.TrySetResult(true);
                    if (scenario == "cancel" || first && (scenario == "alternate" || scenario == "relay" ||
                        scenario == "interrupted-winner" && Volatile.Read(ref primaryReads) == 1))
                    {
                        // This is a responsive TLS connection but no file header ever arrives.
                        // Wait for the actual client to give up; don't simulate a server deadline.
                        try { Assert.Equal(0, await stream.ReadAsync(new byte[1], 0, 1, stop.Token)); }
                        catch (IOException) { }
                        continue;
                    }
                    if (first && scenario is "slow-primary" or "negative-first") await both.Task;
                    if (!first && scenario == "negative-first") { await negativeSent.Task; await Task.Delay(40, stop.Token); }
                    var correctNode = scenario != "wrong-node" && (first || scenario != "slow-primary");
                    var available = (scenario != "relay" || relay) && (scenario != "negative-first" || !first);
                    await WireProtocol.WriteAsync(stream, wire.Encode(correctNode ? peer.NodeId : Guid.NewGuid(),
                        req.MessageType + "Response", new FileAvailability(available, available ? payload.Length : 0),
                        req.RequestId), stop.Token);
                    if (first && scenario == "negative-first") negativeSent.TrySetResult(true);
                    if (correctNode && available)
                    {
                        if (!first && scenario == "interrupted-winner")
                        {
                            // The quick alternate wins the header race, then disconnects.
                            // A canceled slower route must be retried from a fresh temp file.
                            using var body = new MemoryStream();
                            await FileTransferCrypto.WriteAsync(new MemoryStream(payload), body, payload.Length, item.Sha256,
                                Convert.FromBase64String(item.FileKey!), stop.Token);
                            await stream.WriteAsync(body.ToArray(), 0, 70_000, stop.Token);
                        }
                        else await FileTransferCrypto.WriteAsync(new MemoryStream(payload), stream, payload.Length, item.Sha256,
                            Convert.FromBase64String(item.FileKey!), stop.Token);
                    }
                }
            }
            catch (Exception) when (stop.IsCancellationRequested) { }
        }

        var one = Serve(preferred, true); var two = Serve(alternate, false);
        var timer = Stopwatch.StartNew();
        try
        {
            var download = receiving.DownloadAsync(item, ct: user.Token);
            if (scenario == "cancel")
            {
                await both.Task; user.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download);
            }
            else if (scenario == "wrong-node")
                await Assert.ThrowsAsync<IOException>(() => download);
            else
                Assert.Equal(payload, File.ReadAllBytes(await download));
            timer.Stop();
            output.WriteLine("{0}: {1} ms; preferred {2}, alternate {3}, relay {4}",
                scenario, timer.ElapsedMilliseconds, primaryReads, alternateReads, relayReads);
            Assert.False(stop.IsCancellationRequested, "User cancellation/fallback must finish before the independent test deadline.");
            Assert.Equal(scenario == "interrupted-winner" ? 2 : 1, primaryReads);
            Assert.Equal(scenario == "relay" ? 2 : 1, alternateReads);
            Assert.Equal(scenario == "relay" ? 1 : 0, relayReads);
            var saved = Assert.Single(await directory.GetPeerEndpointsAsync());
            Assert.Equal(scenario is "alternate" or "relay" or "negative-first" ? secondary.Address.ToString() : primary.Address.ToString(), saved.Address);
            if (scenario is "cancel" or "wrong-node") Assert.Null(await receiving.GetLocalPathAsync(item.Sha256));
            Assert.Empty(Directory.EnumerateFiles(Path.Combine(receiver.Options.DataDirectory, "Attachments"), "*.part", SearchOption.AllDirectories));
        }
        finally { stop.Cancel(); await Task.WhenAll(one, two); }
    }

    [Fact]
    public async Task RepeatedBatchTransfersSurviveAlternatingStaleInterfacesWithoutDuplicateBodies()
    {
        var cluster = Guid.NewGuid(); var secret = FrameworkIO.RandomBytes(32);
        await using var sender = new TestNode(cluster, secret, "source-batch");
        await using var receiver = new TestNode(cluster, secret, "receiver-batch");
        await sender.InitializeAsync(); await receiver.InitializeAsync();
        var sending = sender.Host.Services.GetRequiredService<IFileTransferService>();
        var receiving = receiver.Host.Services.GetRequiredService<IFileTransferService>();
        var directory = receiver.Host.Services.GetRequiredService<ChatStore>();
        var tls = sender.Host.Services.GetRequiredService<ClusterTls>();
        var wire = sender.Host.Services.GetRequiredService<WireProtocol>();
        const int waves = 8, width = 4;
        var fileSizes = new[] { 31, 128 * 1024 + 7, 512 * 1024 + 13, 3 * 1024 * 1024 + 17 };
        var files = new List<AttachmentDto>();
        var data = new Dictionary<string, (byte[] Payload, AttachmentDto Meta)>();
        for (var i = 0; i < waves * width; i++)
        {
            var path = Path.Combine(sender.Options.DataDirectory, $"sample-{i}.bin");
            var bytes = FrameworkIO.RandomBytes(fileSizes[i % width]);
            File.WriteAllBytes(path, bytes);
            var item = await sending.ImportLocalAsync(path); files.Add(item);
            data.Add(FileTransferCrypto.TransferId(Convert.FromBase64String(item.FileKey!)), (bytes, item));
        }
        var endpoints = new[] { new TcpListener(IPAddress.Loopback, 0), new TcpListener(IPAddress.Parse("127.0.0.2"), 0) };
        foreach (var listener in endpoints) listener.Start();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        using var close = stop.Token.Register(() => { foreach (var listener in endpoints) listener.Stop(); });
        var peers = new NodeInfoDto[endpoints.Length];
        for (var i = 0; i < endpoints.Length; i++)
        {
            sender.Options.ServicePort = ((IPEndPoint)endpoints[i].LocalEndpoint).Port;
            peers[i] = await sender.Store.GetNodeInfoAsync(); // Re-sign actual service port.
            await directory.ObservePeerAsync(peers[i], ((IPEndPoint)endpoints[i].LocalEndpoint).Address.ToString(),
                ChatStore.PeerObservation.Discovery, stop.Token);
        }

        var bad = 0; var active = 0; var peak = 0; var requests = 0;
        var bodies = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
        async Task Handle(TcpClient client, int index)
        {
            using var connection = client;
            using var abort = stop.Token.Register(client.Close);
            var count = Interlocked.Increment(ref active); int seen;
            while (count > (seen = Volatile.Read(ref peak)) && Interlocked.CompareExchange(ref peak, count, seen) != seen) { }
            try
            {
                using var stream = await tls.AcceptAsync(client.GetStream(), stop.Token);
                var req = await wire.ReadTcpRequestAsync(stream, peers[index].NodeId, stop.Token);
                Assert.Equal("FileDownload", req.MessageType);
                Interlocked.Increment(ref requests);
                if (index == Volatile.Read(ref bad))
                {
                    try { Assert.Equal(0, await stream.ReadAsync(new byte[1], 0, 1, stop.Token)); }
                    catch (IOException) { }
                    return;
                }
                var id = WireProtocol.Payload<FileRequest>(req).TransferId;
                var (bytes, item) = data[id]; bodies.AddOrUpdate(id, 1, (_, n) => n + 1);
                await WireProtocol.WriteAsync(stream, wire.Encode(peers[index].NodeId, "FileDownloadResponse",
                    new FileAvailability(true, item.FileSize), req.RequestId), stop.Token);
                await FileTransferCrypto.WriteAsync(new MemoryStream(bytes), stream, item.FileSize, item.Sha256,
                    Convert.FromBase64String(item.FileKey!), stop.Token);
            }
            catch (Exception) when (stop.IsCancellationRequested) { }
            finally { Interlocked.Decrement(ref active); }
        }
        async Task Serve(int index)
        {
            var started = new List<Task>();
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    var client = await endpoints[index].AcceptTcpClientAsync();
                    started.Add(Handle(client, index));
                    for (var i = started.Count - 1; i >= 0; i--)
                        if (started[i].IsCompleted) { await started[i]; started.RemoveAt(i); }
                }
            }
            catch (Exception) when (stop.IsCancellationRequested) { }
            finally { await Task.WhenAll(started); }
        }
        var servers = new[] { Serve(0), Serve(1) };
        var watch = Stopwatch.StartNew();
        try
        {
            for (var wave = 0; wave < waves; wave++)
            {
                var index = wave % 2; Volatile.Write(ref bad, index);
                await directory.RememberPeerAsync(peers[index], ((IPEndPoint)endpoints[index].LocalEndpoint).Address.ToString());
                var batch = files.Skip(wave * width).Take(width);
                await Task.WhenAll(batch.Select(async item =>
                {
                    var path = await receiving.DownloadAsync(item, ct: stop.Token);
                    using var verified = File.OpenRead(path);
                    Assert.Equal(item.FileSize, verified.Length);
                    Assert.Equal(item.Sha256, FrameworkIO.Hex(await FrameworkIO.HashAsync(verified, stop.Token)).ToLowerInvariant());
                }));
                await TestNode.WaitUntilAsync(() => Task.FromResult(Volatile.Read(ref active) == 0));
            }
            Assert.Equal(waves * width, bodies.Count);
            Assert.True(bodies.Values.All(n => n == 1), "Each logical file must be requested for an actual body exactly once.");
            Assert.True(requests <= waves * width * 2, "With two interfaces, no route may be repeatedly redialed.");
            Assert.True(peak <= width * 2, "No more than two simultaneous direct routes per transfer of this peer.");
            Assert.False(stop.IsCancellationRequested, "Batch did not finish before its independent deadline.");
            Assert.Empty(Directory.EnumerateFiles(Path.Combine(receiver.Options.DataDirectory, "Attachments"), "*.part", SearchOption.AllDirectories));
            output.WriteLine("{0} waves, {1} files, {2} bytes, {3} header requests, peak {4} sockets, {5} ms",
                waves, bodies.Count, files.Sum(x => x.FileSize), requests, peak, watch.ElapsedMilliseconds);
        }
        finally { stop.Cancel(); await Task.WhenAll(servers); }
    }
}
