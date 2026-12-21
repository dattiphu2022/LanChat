using System.Diagnostics;
using LanChat.Application;
using LanChat.Domain;
using LanChat.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LanChat.Tests;

public class ReconnectDeliveryTests
{
    private static TaskCompletionSource<bool> Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static IDistributedStore Distributed(TestNode n) => n.Host.Services.GetRequiredService<IDistributedStore>();
    private static ChatStore Chat(TestNode n) => n.Host.Services.GetRequiredService<ChatStore>();
    private static ReplicationBackgroundService Worker(TestNode n, IClusterTransport transport) => new(Distributed(n), Chat(n), transport,
        n.Host.Services.GetRequiredService<IConsensusService>(), n.Options, n.Host.Services.GetRequiredService<FaultInjection>(),
        n.Host.Services.GetRequiredService<NodeRuntimeState>(), NullLogger<ReplicationBackgroundService>.Instance);

    private sealed class GapTransport(IDistributedStore target) : IClusterTransport
    {
        internal readonly TaskCompletionSource<bool> InNormal = Signal(), Missed = Signal(), Release = Signal();
        internal int Digests;
        internal volatile bool Drop;
        public async Task<T> CallAsync<T>(PeerEndpoint endpoint, string type, object payload, CancellationToken ct)
        {
            object result;
            if (type == "Digest")
            {
                if (Interlocked.Increment(ref Digests) == 1)
                {
                    InNormal.TrySetResult(true);
                    using var cancellation = ct.Register(() => Release.TrySetCanceled());
                    await Release.Task;
                }
                result = await target.GetDigestAsync(ct);
            }
            else if (type == "EventPush")
            {
                var events = (EventBatch)payload;
                if (Drop && events.Events.Any(e => e.Type == ReplicationEventType.MessageCreated)) { Missed.TrySetResult(true); throw new IOException("Temporary disconnection"); }
                result = await target.ImportEventsAsync(events, ct);
            }
            else result = await target.GetEventRangeAsync((EventRangeRequest)payload, ct);
            return (T)result;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AuthenticatedReturnBridgesPendingMessageWithoutWaitingForStalledHistory(bool shortFlap)
    {
        var cluster = Guid.NewGuid(); var secret = FrameworkIO.RandomBytes(32);
        await using var a = new TestNode(cluster, secret, "A"); await using var b = new TestNode(cluster, secret, "B");
        await a.InitializeAsync(); await b.InitializeAsync();
        var peer = await b.Store.GetNodeInfoAsync();
        var chat = Chat(a);
        long stamp = Stopwatch.GetTimestamp();
        chat.PeerPresence.Timestamp = () => Interlocked.Read(ref stamp);
        await a.Store.RememberPeerAsync(peer, "127.0.0.1");
        await b.Store.RememberPeerAsync(await a.Store.GetNodeInfoAsync(), "127.0.0.1");
        var conversation = await a.Store.OpenDirectAsync(peer.User.Id);
        var transport = new GapTransport(Distributed(b));
        using var worker = Worker(a, transport);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await worker.StartAsync(deadline.Token);
        try
        {
            await TestNode.WaitUntilAsync(() => Task.FromResult(transport.InNormal.Task.IsCompleted), 5);
            if (!shortFlap) Interlocked.Add(ref stamp, Stopwatch.Frequency * 16);
            transport.Drop = shortFlap;
            var message = await Distributed(a).SendToConversationAsync(conversation, "written while disconnected");
            if (shortFlap) await TestNode.WaitUntilAsync(() => Task.FromResult(transport.Missed.Task.IsCompleted), 4);
            var pending = (await Distributed(a).GetOutboxAsync()).Single(e => e.EntityId == message.Id);
            for (var i = 0; i < 4; i++) await Distributed(a).RecordOutboxResultAsync([pending.Id], false);
            Assert.DoesNotContain(await Distributed(a).GetOutboxAsync(), e => e.Id == pending.Id);
            var verifiedReturns = 0;
            chat.VerifiedPeerReturned += _ => Interlocked.Increment(ref verifiedReturns);
            await chat.ObservePeerAsync(peer, "127.0.0.1", ChatStore.PeerObservation.Discovery, default);
            Assert.Equal(0, Volatile.Read(ref verifiedReturns));
            Assert.Equal(1, Volatile.Read(ref transport.Digests));
            Assert.Empty(await b.Store.GetMessagesAsync(conversation));
            transport.Drop = false;
            await chat.ObservePresenceCallerAsync(peer, "127.0.0.1", deadline.Token);
            await TestNode.WaitUntilAsync(async () => (await b.Store.GetMessagesAsync(conversation)).Any(m => m.Id == message.Id), 4);
            Assert.False(transport.Release.Task.IsCompleted);
            for (var i = 0; i < 10; i++) await chat.ObservePresenceCallerAsync(peer, "127.0.0.1", deadline.Token);
            Assert.Equal(2, Volatile.Read(ref transport.Digests));
            Assert.Equal(1, Volatile.Read(ref verifiedReturns));
            Assert.Single(await b.Store.GetMessagesAsync(conversation), m => m.Id == message.Id);
        }
        finally { transport.Release.TrySetResult(true); await worker.StopAsync(default); }
    }

    private sealed class PageTransport(IDistributedStore source, bool empty) : IClusterTransport
    {
        internal bool Incomplete = true;
        internal int Pages, Ranges;
        public async Task<T> CallAsync<T>(PeerEndpoint peer, string type, object payload, CancellationToken ct)
        {
            object result;
            if (type == "Digest") result = await source.GetDigestAsync(ct);
            else if (type == "EventRange") { Ranges++; result = Incomplete && empty ? new EventBatch([]) : await source.GetEventRangeAsync((EventRangeRequest)payload, ct); }
            else
            {
                Pages++;
                var ids = ((EventBatch)payload).Events.Select(e => e.Id).ToArray();
                result = new EventAck(Incomplete && !empty ? Enumerable.Repeat(ids.First(), ids.Length).ToArray() : ids);
            }
            return (T)result;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IncompleteHistoryWithUnchangedCursorsIsRetried(bool emptyRange)
    {
        var cluster = Guid.NewGuid(); var secret = FrameworkIO.RandomBytes(32);
        await using var a = new TestNode(cluster, secret); await using var b = new TestNode(cluster, secret);
        await a.InitializeAsync(); await b.InitializeAsync();
        var peer = await b.Store.GetNodeInfoAsync(); await a.Store.RememberPeerAsync(peer, "127.0.0.1");
        var conversation = await a.Store.OpenDirectAsync(peer.User.Id);
        var message = await Distributed(a).SendToConversationAsync(conversation, "already stored");
        var transport = new PageTransport(Distributed(a), emptyRange);
        using var worker = Worker(a, transport); var route = new PeerEndpoint(peer.NodeId, "127.0.0.1", peer.ServicePort);
        await worker.ReconcilePeerAsync(route, default);
        if (!emptyRange) Assert.Contains(await Distributed(a).GetOutboxAsync(), e => e.EntityId == message.Id);
        transport.Incomplete = false;
        await worker.ReconcilePeerAsync(route, default);
        Assert.Equal(2, transport.Pages); Assert.Equal(2, transport.Ranges);
        await worker.ReconcilePeerAsync(route, default);
        Assert.Equal(2, transport.Pages); Assert.Equal(2, transport.Ranges);
    }

    [Fact]
    public async Task OutboxBackoffDoesNotInvalidateChatViews()
    {
        var cluster = Guid.NewGuid(); var secret = FrameworkIO.RandomBytes(32);
        await using var a = new TestNode(cluster, secret); await a.InitializeAsync();
        var chat = Chat(a); var before = chat.Revision;
        var pending = (await Distributed(a).GetOutboxAsync()).First();
        await Distributed(a).RecordOutboxResultAsync([pending.Id], false);
        Assert.DoesNotContain(await Distributed(a).GetOutboxAsync(), e => e.Id == pending.Id);
        Assert.Equal(before, chat.Revision);
    }
    [Fact]
    public async Task FreshFailedPeerIsNotCrowdedOutByOldHints()
    {
        var cluster = Guid.NewGuid(); var secret = FrameworkIO.RandomBytes(32);
        await using var a = new TestNode(cluster, secret); await using var b = new TestNode(cluster, secret);
        await a.InitializeAsync(); await b.InitializeAsync();
        var peer = await b.Store.GetNodeInfoAsync(); var chat = Chat(a);
        await a.Store.RememberPeerAsync(peer, "127.0.0.1");
        var verified = new List<Guid>(); chat.VerifiedPeerReturned += node => verified.Add(node);
        for (var i = 0; i < 260; i++) chat.NoteMissedLiveSend(Guid.NewGuid());
        chat.NoteMissedLiveSend(peer.NodeId);
        await chat.ObservePeerAsync(peer, "127.0.0.1", ChatStore.PeerObservation.Discovery, default);
        Assert.Empty(verified);
        await chat.ObservePresenceCallerAsync(peer, "127.0.0.1", default);
        await chat.ObservePresenceCallerAsync(peer, "127.0.0.1", default);
        Assert.Equal(peer.NodeId, Assert.Single(verified));
    }

    private sealed class AuthorizedHistoryTransport(TestNode owner, Guid newcomer) : IClusterTransport
    {
        internal bool Gap = true;
        public async Task<T> CallAsync<T>(PeerEndpoint peer, string type, object payload, CancellationToken ct)
        {
            var source = Distributed(owner); object result;
            if (type == "Digest") result = await source.GetDigestAsync(ct);
            else if (type == "EventPush") result = await source.ImportEventsAsync((EventBatch)payload, ct);
            else
            {
                var range = (EventRangeRequest)payload;
                if (Gap && range.OriginNodeId == peer.NodeId) result = new EventBatch([]);
                else
                {
                    var page = await source.GetEventRangeAsync(range, ct);
                    result = range.IncludeGroupHistory
                        ? await Chat(owner).AddGroupHistoryAsync(page, newcomer, ct) : page;
                }
            }
            return (T)result;
        }
    }

    [Fact]
    public async Task LaterAuthorizedMemberRecoversOlderMessageAfterEmptyRestorePage()
    {
        var cluster = Guid.NewGuid(); var secret = FrameworkIO.RandomBytes(32);
        await using var a = new TestNode(cluster, secret); await using var b = new TestNode(cluster, secret);
        await using var c = new TestNode(cluster, secret); var nodes = new[] { a, b, c };
        foreach (var node in nodes) await node.InitializeAsync();
        foreach (var node in nodes)
            foreach (var other in nodes.Where(n => n != node)) await node.Store.RememberPeerAsync(await other.Store.GetNodeInfoAsync(), "127.0.0.1");
        var ids = await Task.WhenAll(nodes.Select(n => n.Store.GetIdentityAsync()));
        async Task Apply(int index, ControlCommand command)
        {
            if (command.Type >= ControlCommandType.GroupCreated) command = Chat(a).SignGroupCommand(command, ids[0].NodeId, default);
            foreach (var node in nodes)
                Assert.True((await node.Host.Services.GetRequiredService<ConsensusService>().AppendAsync(new(1, ids[0].NodeId,
                    index - 1, index == 1 ? 0 : 1, [new(command.Id, index, 1, command)], index), ids[0].NodeId, default)).Success);
        }
        var group = Guid.NewGuid();
        await Apply(1, new(Guid.NewGuid(), ControlCommandType.FinalMembership, Guid.Empty, Guid.Empty, NewVoters: [ids[0].NodeId]));
        await Apply(2, new(Guid.NewGuid(), ControlCommandType.GroupCreated, ids[0].UserId, group, "History", Members: [ids[0].UserId, ids[1].UserId]));
        var earlier = await Distributed(a).SendToConversationAsync(group, "Old group message");
        var encrypted = await Distributed(a).GetEventRangeAsync(new(ids[0].NodeId, 0));
        await Distributed(c).ImportEventsAsync(encrypted);
        Assert.DoesNotContain(await c.Store.GetMessagesAsync(group), m => m.Id == earlier.Id);
        await Apply(3, new(Guid.NewGuid(), ControlCommandType.GroupMemberAdded, ids[0].UserId, group, TargetUserId: ids[2].UserId));
        var transport = new AuthorizedHistoryTransport(a, ids[2].NodeId);
        using var worker = Worker(c, transport);
        var route = new PeerEndpoint(ids[0].NodeId, "127.0.0.1", a.Options.ServicePort);
        await worker.ReconcilePeerAsync(route, default);
        Assert.DoesNotContain(await c.Store.GetMessagesAsync(group), m => m.Id == earlier.Id);
        transport.Gap = false;
        await worker.ReconcilePeerAsync(route, default);
        Assert.Equal(earlier.Text, Assert.Single(await c.Store.GetMessagesAsync(group), m => m.Id == earlier.Id).Text);
    }
}
