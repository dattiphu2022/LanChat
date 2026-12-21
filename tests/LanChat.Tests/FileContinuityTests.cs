using System.Net;
using System.Net.Sockets;
using LanChat.Application;
using LanChat.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LanChat.Tests;

public sealed class FileContinuityTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task InterruptedBodyTriesRemainingRouteWithoutPublishingPartial(bool alternateFails, bool cancel)
    {
        var cluster = Guid.NewGuid(); var secret = FrameworkIO.RandomBytes(32);
        await using var sender = new TestNode(cluster, secret, "sender");
        await using var receiver = new TestNode(cluster, secret, "receiver");
        await sender.InitializeAsync(); await receiver.InitializeAsync(); // No discovery or real listeners.
        var payload = FrameworkIO.RandomBytes(145_007);
        var input = Path.Combine(sender.Options.DataDirectory, "fixture.txt"); File.WriteAllBytes(input, payload);
        var file = await sender.Host.Services.GetRequiredService<IFileTransferService>().ImportLocalAsync(input);
        var receiving = receiver.Host.Services.GetRequiredService<IFileTransferService>();
        var s = await sender.Store.GetNodeInfoAsync();
        var r = receiver.Host.Services.GetRequiredService<ChatStore>();
        var wire = sender.Host.Services.GetRequiredService<WireProtocol>();
        var tls = sender.Host.Services.GetRequiredService<ClusterTls>();
        var primary = new TcpListener(IPAddress.Loopback, 0);
        var second = new TcpListener(IPAddress.Loopback, s.ServicePort);
        primary.Start(); second.Start();
        var firstPort = ((IPEndPoint)primary.LocalEndpoint).Port;
        var secondPort = ((IPEndPoint)second.LocalEndpoint).Port;
        await r.RememberPeerAsync(s, "127.0.0.1");
        using (var db = receiver.Host.Services.GetRequiredService<ChatDatabase>().Open())
            db.Execute("UPDATE PeerNodes SET ServicePort=$0 WHERE NodeId=$1", firstPort, s.NodeId);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var close = stop.Token.Register(() => { primary.Stop(); second.Stop(); });
        var probes = new int[2];
        async Task Serve(TcpListener listener, int index, bool truncate)
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    using var client = await listener.AcceptTcpClientAsync();
                    using var stream = await tls.AcceptAsync(client.GetStream(), stop.Token);
                    var req = await wire.ReadTcpRequestAsync(stream, s.NodeId, stop.Token);
                    var direct = req.MessageType == "FileDownload";
                    await WireProtocol.WriteAsync(stream, wire.Encode(s.NodeId, req.MessageType + "Response",
                        new FileAvailability(direct, direct ? payload.Length : 0), req.RequestId), stop.Token);
                    if (!direct) continue;
                    Interlocked.Increment(ref probes[index]);
                    using var body = new MemoryStream();
                    await FileTransferCrypto.WriteAsync(new MemoryStream(payload), body, payload.Length, file.Sha256,
                        Convert.FromBase64String(file.FileKey!), stop.Token);
                    var bytes = body.ToArray();
                    await stream.WriteAsync(bytes, 0, truncate ? 70_000 : bytes.Length, stop.Token);
                    await stream.FlushAsync(stop.Token); // Clean EOF mid-file, ordinary link loss.
                }
            }
            catch (Exception) when (stop.IsCancellationRequested) { }
        }
        var one = Serve(primary, 0, true); var two = Serve(second, 1, alternateFails);
        try
        {
            if (cancel)
            {
                using var user = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                var progress = new ProgressObserver(p => { if (p.Completed > 0) user.Cancel(); });
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => receiving.DownloadAsync(file, progress, user.Token));
                Assert.Null(await receiving.GetLocalPathAsync(file.Sha256));
                Assert.Equal(firstPort, (await r.GetPeerEndpointsAsync()).Single().Port);
            }
            else if (alternateFails)
            {
                await Assert.ThrowsAsync<IOException>(() => receiving.DownloadAsync(file, ct: stop.Token));
                Assert.Null(await receiving.GetLocalPathAsync(file.Sha256));
                Assert.Equal(firstPort, (await r.GetPeerEndpointsAsync()).Single().Port);
            }
            else
            {
                var path = await receiving.DownloadAsync(file, ct: stop.Token);
                Assert.Equal(payload, File.ReadAllBytes(path));
                Assert.Equal(secondPort, (await r.GetPeerEndpointsAsync()).Single().Port);
            }
            Assert.Equal(new[] { 1, cancel ? 0 : 1 }, probes);
            Assert.Empty(Directory.EnumerateFiles(Path.Combine(receiver.Options.DataDirectory, "Attachments"), "*.part", SearchOption.AllDirectories));
        }
        finally { stop.Cancel(); await Task.WhenAll(one, two); }
    }

    private sealed class ProgressObserver(Action<FileProgress> report) : IProgress<FileProgress>
    {
        public void Report(FileProgress value) => report(value);
    }

    [Fact]
    public async Task IdenticalResharedFileRepairsServingRegistrationOnlyForVisibleMetadata()
    {
        var cluster = Guid.NewGuid(); var secret = FrameworkIO.RandomBytes(32);
        await using var a = new TestNode(cluster, secret, "sender");
        await using var b = new TestNode(cluster, secret, "receiver");
        await a.InitializeAsync(); await b.InitializeAsync();
        await a.Store.RememberPeerAsync(await b.Store.GetNodeInfoAsync(), "127.0.0.1");
        await b.Store.RememberPeerAsync(await a.Store.GetNodeInfoAsync(), "127.0.0.1");
        var fileA = a.Host.Services.GetRequiredService<IFileTransferService>();
        var fileB = b.Host.Services.GetRequiredService<IFileTransferService>();
        var chatA = a.Host.Services.GetRequiredService<ChatStore>(); var chatB = b.Host.Services.GetRequiredService<ChatStore>();
        var data = FrameworkIO.RandomBytes(1001);
        var input = Path.Combine(a.Options.DataDirectory, "reshare.txt"); File.WriteAllBytes(input, data);
        var same = Path.Combine(b.Options.DataDirectory, "earlier.txt"); File.WriteAllBytes(same, data);
        await fileB.ImportLocalAsync(same);
        var file = await fileA.ImportLocalAsync(input);
        var conversation = await a.Store.OpenDirectAsync((await b.Store.GetIdentityAsync()).UserId);
        await chatA.SendToConversationAsync(conversation, "", attachments: [file]);
        await chatB.ImportEventsAsync(await chatA.GetEventRangeAsync(new((await a.Store.GetIdentityAsync()).NodeId, 0)));
        var visible = Assert.Single(await chatB.GetAttachmentsAsync(conversation));
        string Id(string key) => FileTransferCrypto.TransferId(Convert.FromBase64String(key));
        Assert.Null(chatB.FindFileKey(Id(visible.FileKey!), default));
        Assert.Equal(data, File.ReadAllBytes(await fileB.DownloadAsync(visible)));
        Assert.Equal(visible.Sha256, chatB.FindFileKey(Id(visible.FileKey!), default)?.Hash);
        var forged = visible with { FileKey = Convert.ToBase64String(FrameworkIO.RandomBytes(32)) };
        await fileB.DownloadAsync(forged);
        Assert.Null(chatB.FindFileKey(Id(forged.FileKey!), default));

        var childKey = Convert.ToBase64String(FrameworkIO.RandomBytes(32));
        await fileB.DownloadAsync(visible with { Id = Guid.Empty, FileKey = childKey });
        Assert.Null(chatB.FindFileKey(Id(childKey), default));
        var absent = Guid.NewGuid();
        var arbitrary = visible with { Id = absent, FileKey = Convert.ToBase64String(FrameworkIO.RandomBytes(32)) };
        await fileB.DownloadAsync(arbitrary);
        Assert.Null(chatB.FindFileKey(Id(arbitrary.FileKey!), default));


        for (var i = 0; i < 3; i++)
        {
            var another = await fileA.ImportLocalAsync(input);
            var message = await chatA.SendToConversationAsync(conversation, "", attachments: [another]);
            await chatB.ImportEventsAsync(await chatA.GetEventRangeAsync(new((await a.Store.GetIdentityAsync()).NodeId, 0)));
            var dto = (await chatB.GetAttachmentsAsync(conversation)).Single(f => f.Id == another.Id);

            if (i == 0) await chatB.DeleteLocalAsync(message.Id);
            else if (i == 1)
            {
                await chatA.RecallMessageAsync(message.Id);
                await chatB.ImportEventsAsync(await chatA.GetEventRangeAsync(new((await a.Store.GetIdentityAsync()).NodeId, 0)));
            }
            else
            {
                using var db = b.Host.Services.GetRequiredService<ChatDatabase>().Open();
                db.Execute("DELETE FROM ConversationMembers WHERE ConversationId=$0 AND UserId=$1", conversation,
                    (await b.Store.GetIdentityAsync()).UserId);
            }
            Assert.DoesNotContain(chatB.GetFileRecoveryCandidates(dto.Sha256, default), f => f.Id == dto.Id);
            await fileB.DownloadAsync(dto);
            Assert.Null(chatB.FindFileKey(Id(dto.FileKey!), default));
        }
    }
}
