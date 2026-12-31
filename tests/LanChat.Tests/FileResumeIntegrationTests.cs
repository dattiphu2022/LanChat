using System.Net;
using System.Net.Sockets;
using LanChat.Application;
using LanChat.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LanChat.Tests;

public sealed class FileResumeIntegrationTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ReopenAfterMidPieceDisconnectRequestsOnlyVerifiedPrefixOrSafelyRestartsLegacy(bool legacy, bool recoverWithinAction)
    {
        const int piece = FileResumeBody.PieceBytes;
        var cluster = Guid.NewGuid(); var secret = FrameworkIO.RandomBytes(32);
        await using var source = new TestNode(cluster, secret, "source");
        await source.InitializeAsync();
        var plain = FrameworkIO.RandomBytes(3 * piece + 347);
        var sourcePath = Path.Combine(source.Options.DataDirectory, "original.bin");
        File.WriteAllBytes(sourcePath, plain);
        var item = await source.Host.Services.GetRequiredService<IFileTransferService>().ImportLocalAsync(sourcePath);
        var key = Convert.FromBase64String(item.FileKey!);
        var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        source.Options.ServicePort = ((IPEndPoint)listener.LocalEndpoint).Port;
        var peer = await source.Store.GetNodeInfoAsync();
        var tls = source.Host.Services.GetRequiredService<ClusterTls>();
        var wire = source.Host.Services.GetRequiredService<WireProtocol>();
        using var stopping = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        using var stopListener = stopping.Token.Register(listener.Stop);
        var offsets = new List<long>();
        long secondBytes = 0; int onlineAgain = 0;
        async Task Serve()
        {
            try
            {
                while (true)
                {
                    using var socket = await listener.AcceptTcpClientAsync();
                    using var dead = stopping.Token.Register(socket.Close);
                    using var stream = await tls.AcceptAsync(socket.GetStream(), stopping.Token);
                    var envelope = await wire.ReadTcpRequestAsync(stream, peer.NodeId, stopping.Token);
                    if (envelope.MessageType == "FileRelay")
                    {
                        await WireProtocol.WriteAsync(stream, wire.Encode(peer.NodeId, "FileRelayResponse",
                            new FileAvailability(false, 0), envelope.RequestId), stopping.Token);
                        continue;
                    }
                    Assert.Equal("FileDownload", envelope.MessageType);
                    var r = WireProtocol.Payload<ResumeFileRequest>(envelope);
                    Assert.Equal(1, r.ResumeVersion);
                    if (offsets.Count == 1 && !recoverWithinAction && Volatile.Read(ref onlineAgain) == 0)
                    {
                        await WireProtocol.WriteAsync(stream, wire.Encode(peer.NodeId, "FileDownloadResponse",
                            new FileAvailability(false, 0), envelope.RequestId), stopping.Token);
                        continue;
                    }
                    offsets.Add(r.ResumeOffset);
                    bool oldBody = legacy && offsets.Count == 2;
                    object response = oldBody
                        ? new { Available = true, Length = (long)plain.Length } // exact historical wire header
                        : new ResumeFileAvailability(true, plain.Length, 1, r.ResumeOffset);
                    await WireProtocol.WriteAsync(stream, wire.Encode(peer.NodeId, "FileDownloadResponse",
                        response, envelope.RequestId), stopping.Token);
                    using var bytes = new MemoryStream();
                    if (oldBody)
                        await FileTransferCrypto.WriteAsync(new MemoryStream(plain), bytes, plain.Length,
                            item.Sha256, key, stopping.Token);
                    else
                        await FileResumeBody.WriteAsync(new MemoryStream(plain), bytes, plain.Length, r.ResumeOffset,
                            item.Sha256, key, envelope.RequestId, stopping.Token);
                    var count = offsets.Count == 1 ? piece + 30000 : (int)bytes.Length;
                    await stream.WriteAsync(bytes.GetBuffer(), 0, count, stopping.Token);
                    if (offsets.Count == 2) { secondBytes = count; return; }
                }
            }
            catch (Exception) when (stopping.IsCancellationRequested) { }
        }
        var serving = Serve(); string receiverDirectory;
        try
        {
            await using (var first = new TestNode(cluster, secret, "receiver"))
            {
                await first.InitializeAsync(); receiverDirectory = first.Options.DataDirectory;
                await first.Store.RememberPeerAsync(peer, "127.0.0.1");
                var files = first.Host.Services.GetRequiredService<IFileTransferService>();
                if (recoverWithinAction)
                    Assert.Equal(plain, File.ReadAllBytes(await files.DownloadAsync(item, ct: stopping.Token)));
                else
                {
                    await Assert.ThrowsAsync<IOException>(() => files.DownloadAsync(item, ct: stopping.Token));
                    Assert.Null(await files.GetLocalPathAsync(item.Sha256, stopping.Token));
                }
            }
            Interlocked.Exchange(ref onlineAgain, 1);
            await using (var reopened = new TestNode(cluster, secret, directory: receiverDirectory))
            {
                await reopened.InitializeAsync();
                var files = reopened.Host.Services.GetRequiredService<IFileTransferService>();
                string saved = await files.DownloadAsync(item, ct: stopping.Token);
                Assert.Equal(plain, File.ReadAllBytes(saved));
            }
            await serving;
            Assert.Equal(new long[] { 0, piece }, offsets);
            // Includes all tags/digests/salts on the wire; no retransmission of prefix by new peers.
            Assert.InRange(secondBytes, legacy ? plain.Length : plain.Length - piece,
                (long)(legacy ? plain.Length : plain.Length - piece) + 4096);
        }
        finally { stopping.Cancel(); await serving; }
    }

    private sealed class PieceProgress(List<FileProgress> values) : IProgress<FileProgress>
    {
        public void Report(FileProgress value) => values.Add(value);
    }

    [Fact]
    public async Task TornPieceShowsUsefulProgressButCommitsNothing()
    {
        const int frame = 65536, piece = FileResumeBody.PieceBytes;
        var input = new byte[piece * 2 + 1]; var hash = FrameworkIO.Hex(FrameworkIO.Hash(input));
        var key = FrameworkIO.RandomBytes(32); var request = Guid.NewGuid();
        using var wire = new MemoryStream();
        await FileResumeBody.WriteAsync(new MemoryStream(input), wire, input.Length, piece, hash, key, request, default);
        // Digest (32), salt (32), then 3 complete authenticated 64 KiB frames plus a torn fourth.
        wire.SetLength(64 + 3L * (frame + DeviceIdentity.TagBytes) + 10);
        wire.Position = 0;
        var values = new List<FileProgress>(); var accepted = 0;
        await Assert.ThrowsAsync<EndOfStreamException>(() => FileResumeBody.ReadAsync(wire, input.Length, piece,
            hash, key, request, (buf, n, h, ct) => { accepted++; return Task.CompletedTask; },
            new PieceProgress(values), () => { }, default));
        Assert.Equal(0, accepted);
        Assert.Equal(new long[] { piece + frame, piece + 2 * frame, piece + 3 * frame }, values.Select(v => v.Completed));
        Assert.All(values, v => { Assert.Equal(input.Length, v.Total); Assert.Equal(AttachmentPhase.Downloading, v.Phase); });
    }

    [Fact]
    public async Task CompleteWrongCheckpointNeverPublishesAndFreshDownloadRecoversWithinSameAction()
    {
        var cluster = Guid.NewGuid(); var secret = FrameworkIO.RandomBytes(32);
        await using var source = new TestNode(cluster, secret, "source");
        await using var receiver = new TestNode(cluster, secret, "receiver");
        await source.InitializeAsync(true); await receiver.InitializeAsync();
        await receiver.Store.RememberPeerAsync(await source.Store.GetNodeInfoAsync(), "127.0.0.1");
        var p = FileResumeBody.PieceBytes;
        var correct = FrameworkIO.RandomBytes(p + 41);
        var input = Path.Combine(source.Options.DataDirectory, "target.bin"); File.WriteAllBytes(input, correct);
        var item = await source.Host.Services.GetRequiredService<IFileTransferService>().ImportLocalAsync(input);
        var id = FileTransferCrypto.TransferId(Convert.FromBase64String(item.FileKey!));
        using (var partial = await ResumePrefixStore.TryOpenAsync(receiver.Options.DataDirectory, item.Sha256, id, correct.Length, default))
        using (var sha = System.Security.Cryptography.SHA256.Create())
        {
            Assert.NotNull(partial);
            // Each journal entry and local digest agrees with the data, but the whole file does not.
            var wrong = new byte[p]; var wrongTail = new byte[41];
            await partial!.AppendVerifiedAsync(wrong, p, sha.ComputeHash(wrong), default);
            await partial.AppendVerifiedAsync(wrongTail, wrongTail.Length, sha.ComputeHash(wrongTail), default);
        }
        var service = receiver.Host.Services.GetRequiredService<IFileTransferService>();
        Assert.Null(await service.GetLocalPathAsync(item.Sha256));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Assert.Equal(correct, File.ReadAllBytes(await service.DownloadAsync(item, ct: timeout.Token)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RealSenderReturnsHistoricalBodyToOldReaderAndRequestedSuffixToNewReader(bool extended)
    {
        var cluster = Guid.NewGuid(); var secret = FrameworkIO.RandomBytes(32);
        await using var source = new TestNode(cluster, secret, "source");
        await using var receiver = new TestNode(cluster, secret, "receiver");
        await source.InitializeAsync(true); await receiver.InitializeAsync();
        var peer = await source.Store.GetNodeInfoAsync(); var caller = await receiver.Store.GetIdentityAsync();
        var plain = FrameworkIO.RandomBytes(FileResumeBody.PieceBytes * 2 + 31);
        var path = Path.Combine(source.Options.DataDirectory, "sender-compat.bin");
        File.WriteAllBytes(path, plain);
        var item = await source.Host.Services.GetRequiredService<IFileTransferService>().ImportLocalAsync(path);
        var key = Convert.FromBase64String(item.FileKey!); var transferId = FileTransferCrypto.TransferId(key);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var socket = new TcpClient(AddressFamily.InterNetwork);
        await socket.ConnectAsync(IPAddress.Loopback, source.Options.ServicePort);
        using var abort = stop.Token.Register(socket.Close);
        using var stream = await receiver.Host.Services.GetRequiredService<ClusterTls>().ConnectAsync(socket.GetStream(), stop.Token);
        var wire = receiver.Host.Services.GetRequiredService<WireProtocol>(); var id = Guid.NewGuid();
        var start = extended ? FileResumeBody.PieceBytes : 0;
        object request = extended ? new ResumeFileRequest(transferId, 1, start) : new { TransferId = transferId };
        await WireProtocol.WriteAsync(stream, wire.Encode(caller.NodeId, "FileDownload", request, id), stop.Token);
        var header = await wire.ReadTcpResponseAsync(stream, caller.NodeId, id, "FileDownloadResponse", stop.Token, peer.NodeId);
        var a = WireProtocol.Payload<ResumeFileAvailability>(header); Assert.True(a.Available);
        Assert.Equal(extended ? 1 : 0, a.ResumeVersion); Assert.Equal(start, a.ResumeOffset);
        using var output = new MemoryStream();
        if (extended)
            await FileResumeBody.ReadAsync(stream, plain.Length, start, item.Sha256, key, id,
                (buf,n,d,ct) => output.WriteAsync(buf, 0, n, ct), null, socket.Close, stop.Token);
        else
        {
            Assert.DoesNotContain("Resume", header.PayloadJson);
            await FileTransferCrypto.ReadAsync(stream, output, plain.Length, item.Sha256, key, null, socket.Close, stop.Token);
        }
        Assert.Equal(plain.Skip(start).ToArray(), output.ToArray());
    }
}
