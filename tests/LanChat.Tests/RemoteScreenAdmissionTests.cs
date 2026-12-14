using System.Net;
using System.Net.Sockets;
using LanChat.Application;
using LanChat.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LanChat.Tests;

public sealed partial class RemoteScreenTests
{
    [Fact]
    public async Task UnarmedSignedRequestDoesNotUseCooldownOrBlockApprovedPeerDuringAnotherHandshake()
    {
        var cluster = Guid.NewGuid();
        var secret = FrameworkIO.RandomBytes(32);
        await using var owner = new TestNode(cluster, secret);
        await using var viewer = new TestNode(cluster, secret);
        var pair = await PairAdmissionAsync(owner, viewer);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var listener = new AdmissionListener(IPAddress.Loopback, owner.Options.ServicePort);
        var serving = ServeAdmissionAsync(owner, listener.Socket, 3, deadline.Token);
        var ready = await Get(owner).GetDesktopPeerAsync(pair.Conversation, deadline.Token);
        var armed = 0;
        var offers = 0;
        using var consent = Get(owner).Listen(
            (_, _) => { Interlocked.Increment(ref offers); return Task.FromResult<RemoteScreenApproval?>(null); },
            offer => Volatile.Read(ref armed) == 1 && offer.Desktop && offer.ConversationId == pair.Conversation &&
                offer.ViewerNodeId == ready.Node && offer.DesktopBinding == ready.Binding);
        Task NeverRender(RemoteScreenFrame _, CancellationToken __) => throw new InvalidOperationException("No capture was approved.");
        try
        {
            var unavailable = await Assert.ThrowsAsync<IOException>(() => Get(viewer).ViewDesktopAsync(pair.Conversation,
                NeverRender, new(desktop: true), null, deadline.Token));
            Assert.Contains("chưa đồng ý", unavailable.Message);
            Assert.Equal(0, Volatile.Read(ref offers));

            // An incomplete but otherwise well-formed handshake must not reserve the active session slot.
            using var stalled = new TcpClient(AddressFamily.InterNetwork);
            await stalled.ConnectAsync(IPAddress.Loopback, owner.Options.ServicePort, deadline.Token);
            using var tls = await viewer.Host.Services.GetRequiredService<ClusterTls>().ConnectAsync(stalled.GetStream(), deadline.Token);
            var wire = viewer.Host.Services.GetRequiredService<WireProtocol>();
            var hello = new { pair.Conversation, Viewer = pair.Viewer.NodeId, ViewerUser = pair.Viewer.User.Id,
                Owner = pair.Owner.NodeId, OwnerUser = pair.Owner.User.Id };
            var id = Guid.NewGuid();
            await WireProtocol.WriteAsync(tls, wire.Encode(pair.Viewer.NodeId, RemoteScreenService.DesktopType, hello, id), deadline.Token);
            await wire.ReadTcpResponseAsync(tls, pair.Viewer.NodeId, id, "ScreenViewV1Challenge", deadline.Token, pair.Owner.NodeId);

            Volatile.Write(ref armed, 1);
            var denied = await Assert.ThrowsAsync<IOException>(() => Get(viewer).ViewDesktopAsync(pair.Conversation,
                NeverRender, new(desktop: true), null, deadline.Token));
            Assert.Contains("chưa đồng ý", denied.Message);
            Assert.Equal(1, Volatile.Read(ref offers));
            stalled.Close();
        }
        finally { deadline.Cancel(); await serving; }
    }

    [Fact]
    public async Task InitialDesktopUsesOnlyKnownAlternateWhenPreferredLoopbackIsUnreachable()
    {
        var cluster = Guid.NewGuid();
        var secret = FrameworkIO.RandomBytes(32);
        await using var owner = new TestNode(cluster, secret);
        await using var viewer = new TestNode(cluster, secret);
        var pair = await PairAdmissionAsync(owner, viewer);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await viewer.Store.RememberPeerAsync(pair.Owner, "127.0.0.2", deadline.Token);
        var store = viewer.Host.Services.GetRequiredService<ChatStore>();
        var preferred = Assert.Single(await store.GetPeerEndpointsAsync(deadline.Token), p => p.NodeId == pair.Owner.NodeId);
        Assert.Equal("127.0.0.2", preferred.Address);
        Assert.Contains(store.GetAlternatePeerEndpoints(preferred, deadline.Token), p => p.Address == "127.0.0.1");

        // This listener deliberately accepts only 127.0.0.1, not the stale preferred address.
        using var listener = new AdmissionListener(IPAddress.Loopback, owner.Options.ServicePort);
        var serving = ServeAdmissionAsync(owner, listener.Socket, 1, deadline.Token);
        var offers = 0;
        using var consent = Get(owner).Listen((offer, _) =>
        {
            Assert.Equal(pair.Viewer.NodeId, offer.ViewerNodeId);
            Interlocked.Increment(ref offers);
            return Task.FromResult<RemoteScreenApproval?>(null);
        });
        try
        {
            var denied = await Assert.ThrowsAsync<IOException>(() => Get(viewer).ViewDesktopAsync(pair.Conversation,
                (_, _) => throw new InvalidOperationException("No capture was approved."), new(desktop: true), null, deadline.Token));
            Assert.Contains("chưa đồng ý", denied.Message);
            Assert.Equal(1, Volatile.Read(ref offers));
        }
        finally { deadline.Cancel(); await serving; }
    }

    [Fact]
    public async Task OldBuildClosingBeforeDesktopChallengeHasExplicitWarningWithNoDowngrade()
    {
        var cluster = Guid.NewGuid();
        var secret = FrameworkIO.RandomBytes(32);
        await using var owner = new TestNode(cluster, secret);
        await using var viewer = new TestNode(cluster, secret);
        var pair = await PairAdmissionAsync(owner, viewer);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var listener = new AdmissionListener(IPAddress.Loopback, owner.Options.ServicePort);
        var oldPeer = ReceiveWithoutDesktopChallenge();
        async Task<string> ReceiveWithoutDesktopChallenge()
        {
            using var socket = await listener.Socket.AcceptTcpClientAsync();
            using var stream = await owner.Host.Services.GetRequiredService<ClusterTls>().AcceptAsync(socket.GetStream(), deadline.Token);
            var request = await owner.Host.Services.GetRequiredService<WireProtocol>()
                .ReadTcpRequestAsync(stream, pair.Owner.NodeId, deadline.Token);
            return request.MessageType;
        }
        try
        {
            var error = await Assert.ThrowsAsync<IOException>(() => Get(viewer).ViewDesktopAsync(pair.Conversation,
                (_, _) => throw new InvalidOperationException("No capture was approved."), new(desktop: true), null, deadline.Token));
            Assert.Equal(RemoteScreenService.DesktopType, await oldPeer);
            Assert.Contains("cùng số phiên bản", error.Message);
            Assert.Contains("không tự hạ cấp", error.Message);
            Assert.False(listener.Socket.Pending());
        }
        finally { deadline.Cancel(); listener.Dispose(); await oldPeer; }
    }

    private static async Task<(Guid Conversation, NodeInfoDto Owner, NodeInfoDto Viewer)> PairAdmissionAsync(TestNode owner, TestNode viewer)
    {
        await owner.InitializeAsync();
        await viewer.InitializeAsync();
        foreach (var host in new[] { owner, viewer })
            host.Host.Services.GetRequiredService<RemoteScreenService>().AllowLoopbackForTests = true;
        var a = await owner.Store.GetNodeInfoAsync();
        var b = await viewer.Store.GetNodeInfoAsync();
        await owner.Store.RememberPeerAsync(b, "127.0.0.1");
        await viewer.Store.RememberPeerAsync(a, "127.0.0.1");
        var conversation = await owner.Store.OpenDirectAsync(b.User.Id);
        Assert.Equal(conversation, await viewer.Store.OpenDirectAsync(a.User.Id));
        return (conversation, a, b);
    }

    private static async Task ServeAdmissionAsync(TestNode owner, TcpListener listener, int count, CancellationToken token)
    {
        using var stop = token.Register(listener.Stop);
        var identity = await owner.Store.GetIdentityAsync(token);
        var wire = owner.Host.Services.GetRequiredService<WireProtocol>();
        var service = owner.Host.Services.GetRequiredService<RemoteScreenService>();
        var tls = owner.Host.Services.GetRequiredService<ClusterTls>();
        var handlers = new List<Task>();
        try
        {
            for (var i = 0; i < count; i++)
                handlers.Add(HandleAsync(await listener.AcceptTcpClientAsync()));
        }
        catch (Exception ex) when (token.IsCancellationRequested && ex is SocketException or ObjectDisposedException or InvalidOperationException) { }
        finally { await Task.WhenAll(handlers); }

        async Task HandleAsync(TcpClient socket)
        {
            using (socket)
            using (token.Register(socket.Close))
            {
                using var stream = await tls.AcceptAsync(socket.GetStream(), token);
                var request = await wire.ReadTcpRequestAsync(stream, identity.NodeId, token);
                await service.ServeAsync(socket, stream, request, token);
            }
        }
    }

    private sealed class AdmissionListener : IDisposable
    {
        internal TcpListener Socket { get; }
        internal AdmissionListener(IPAddress address, int port)
        {
            Socket = new TcpListener(address, port) { ExclusiveAddressUse = true };
            Socket.Start();
        }
        public void Dispose() => Socket.Stop();
    }
}
