using System.Diagnostics;
using System.Collections.Concurrent;
using LanChat.Application;
using LanChat.Domain;
using LanChat.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Xunit.Abstractions;

namespace LanChat.Tests;

public sealed class EventDrivenReplicationTests(ITestOutputHelper output)
{
    private static TaskCompletionSource<bool> Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static IDistributedStore Distributed(TestNode n) => n.Host.Services.GetRequiredService<IDistributedStore>();
    private static ChatStore Chat(TestNode n) => n.Host.Services.GetRequiredService<ChatStore>();
    private static ReplicationBackgroundService Worker(TestNode n, IClusterTransport transport) => new(Distributed(n), Chat(n), transport,
        n.Host.Services.GetRequiredService<IConsensusService>(), n.Options, n.Host.Services.GetRequiredService<FaultInjection>(),
        n.Host.Services.GetRequiredService<NodeRuntimeState>(), NullLogger<ReplicationBackgroundService>.Instance);

    private sealed class ObservedTransport(IDistributedStore recipient, bool holdHistory) : IClusterTransport
    {
        internal readonly TaskCompletionSource<bool> InsideDigest = Signal(), Release = Signal();
        internal int Digests;
        internal readonly ConcurrentQueue<(CancellationToken Round, string Operation, Guid[] Entities)> Calls = new();
        public async Task<T> CallAsync<T>(PeerEndpoint peer, string type, object payload, CancellationToken ct)
        {
            var entities = payload is EventBatch batch ? batch.Events.Select(e => e.EntityId).ToArray() : [];
            Calls.Enqueue((ct, type, entities));
            object result;
            switch (type)
            {
                case "Digest":
                    Interlocked.Increment(ref Digests);
                    InsideDigest.TrySetResult(true);
                    if (holdHistory)
                    {
                        using var cancel = ct.Register(() => Release.TrySetCanceled());
                        await Release.Task;
                    }
                    result = await recipient.GetDigestAsync(ct);
                    break;
                case "EventRange":
                    result = await recipient.GetEventRangeAsync((EventRangeRequest)payload, ct);
                    break;
                case "EventPush":
                    result = await recipient.ImportEventsAsync((EventBatch)payload, ct);
                    break;
                default: throw new InvalidOperationException(type);
            }
            return (T)result;
        }
    }

    [Fact]
    public async Task MutationsFollowCommitWhileDigestIsBlocked()
    {
        var cluster = Guid.NewGuid(); var secret = FrameworkIO.RandomBytes(32);
        await using var a = new TestNode(cluster, secret); await using var b = new TestNode(cluster, secret);
        await a.InitializeAsync(); await b.InitializeAsync();
        var peer = await b.Store.GetNodeInfoAsync();
        await a.Store.RememberPeerAsync(peer, "127.0.0.1");
        await b.Store.RememberPeerAsync(await a.Store.GetNodeInfoAsync(), "127.0.0.1");
        var conversation = await a.Store.OpenDirectAsync(peer.User.Id);
        var transport = new ObservedTransport(Distributed(b), true);
        var reverse = new ObservedTransport(Distributed(a), true);
        using var worker = Worker(a, transport);
        using var recipientWorker = Worker(b, reverse);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await worker.StartAsync(deadline.Token);
        await recipientWorker.StartAsync(deadline.Token);
        try
        {
            await TestNode.WaitUntilAsync(() => Task.FromResult(transport.InsideDigest.Task.IsCompleted && reverse.InsideDigest.Task.IsCompleted), 5);
            var db = Distributed(a);
            var message = await db.SendToConversationAsync(conversation, "Synthetic event");
            Task<MessageDetails> Details() => Distributed(b).GetMessageDetailsAsync(message.Id);
            await TestNode.WaitUntilAsync(async () => (await b.Store.GetMessagesAsync(conversation)).Any(m => m.Id == message.Id), 3);
            var watch = Stopwatch.StartNew();
            await db.EditMessageAsync(message.Id, "Edited");
            await TestNode.WaitUntilAsync(async () => (await Details()).Message.Text == "Edited", 3);
            output.WriteLine("Edit: {0} ms", watch.ElapsedMilliseconds);
            watch.Restart();
            const string heart = "\u2764\uFE0F";
            await Distributed(b).ReactAsync(message.Id, heart, true);
            await TestNode.WaitUntilAsync(async () => (await db.GetMessageDetailsAsync(message.Id)).Reactions.Contains(heart), 3);
            output.WriteLine("Reaction: {0} ms", watch.ElapsedMilliseconds);
            watch.Restart();
            await db.RecallMessageAsync(message.Id);
            await TestNode.WaitUntilAsync(async () => (await Details()).Message.IsRecalled, 3);
            output.WriteLine("Recall: {0} ms", watch.ElapsedMilliseconds);
            Assert.False(transport.Release.Task.IsCompleted);
            Assert.False(reverse.Release.Task.IsCompleted);
            Assert.Equal(1, Volatile.Read(ref transport.Digests));
            Assert.Equal(1, Volatile.Read(ref reverse.Digests));
            Assert.Empty((await Details()).Reactions);
            Assert.Single(await b.Store.GetMessagesAsync(conversation), item => item.Id == message.Id);
        }
        finally
        {
            transport.Release.TrySetResult(true);
            reverse.Release.TrySetResult(true);
            await Task.WhenAll(worker.StopAsync(deadline.Token), recipientWorker.StopAsync(deadline.Token));
        }
    }

    [Fact]
    public async Task ExpiredKnownRouteGetsDurablePushWithoutAnotherDigest()
    {
        var cluster = Guid.NewGuid(); var secret = FrameworkIO.RandomBytes(32);
        await using var a = new TestNode(cluster, secret); await using var b = new TestNode(cluster, secret);
        await a.InitializeAsync(); await b.InitializeAsync();
        var peer = await b.Store.GetNodeInfoAsync();
        var chat = Chat(a);
        a.Options.ReconciliationInterval = TimeSpan.FromHours(1);
        long now = Stopwatch.GetTimestamp();
        chat.PeerPresence.Timestamp = () => Interlocked.Read(ref now);
        await a.Store.RememberPeerAsync(peer, "127.0.0.1");
        await b.Store.RememberPeerAsync(await a.Store.GetNodeInfoAsync(), "127.0.0.1");
        var conversation = await a.Store.OpenDirectAsync(peer.User.Id);
        var transport = new ObservedTransport(Distributed(b), false);
        using var worker = Worker(a, transport);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(24));
        await worker.StartAsync(deadline.Token);
        try
        {
            await TestNode.WaitUntilAsync(() => Task.FromResult(transport.InsideDigest.Task.IsCompleted), 5);
            // Join the real worker synchronization gate rather than guessing that the first round finished.
            await worker.SynchronizeAsync(deadline.Token);
            Interlocked.Add(ref now, Stopwatch.Frequency * 16);
            using (var local = a.Host.Services.GetRequiredService<ChatDatabase>().Open())
                local.Execute("UPDATE PeerAddresses SET LastObservedTicks=0 WHERE NodeId=$0", peer.NodeId);
            Assert.Empty(chat.GetActivePeerEndpoints(default));
            var watch = Stopwatch.StartNew();
            var message = await Distributed(a).SendToConversationAsync(conversation, "Old known route");
            await TestNode.WaitUntilAsync(async () => (await b.Store.GetMessagesAsync(conversation)).Any(m => m.Id == message.Id), 4);
            output.WriteLine("Known route without heartbeat: {0} ms", watch.ElapsedMilliseconds);
            // Let that round finish, then inspect the exact round that carried the message.
            // A later safety Digest belongs to a different cancellation token.
            await worker.SynchronizeAsync(deadline.Token);
            var push = transport.Calls.First(call => call.Operation == "EventPush" && call.Entities.Contains(message.Id));
            Assert.DoesNotContain(transport.Calls, call => call.Round == push.Round && call.Operation == "Digest");
            Assert.Single(await b.Store.GetMessagesAsync(conversation), item => item.Id == message.Id);
        }
        finally { await worker.StopAsync(default); }
    }

    [Fact]
    public async Task ObserverRunsAfterCommitAndCannotFailSend()
    {
        var cluster = Guid.NewGuid(); var secret = FrameworkIO.RandomBytes(32);
        await using var a = new TestNode(cluster, secret); await using var b = new TestNode(cluster, secret);
        await a.InitializeAsync(); await b.InitializeAsync();
        var peer = await b.Store.GetNodeInfoAsync();
        await a.Store.RememberPeerAsync(peer, "127.0.0.1");
        var conversation = await a.Store.OpenDirectAsync(peer.User.Id);
        var chat = Chat(a);
        var seen = Guid.Empty;
        chat.ContentCommitted += () => throw new InvalidOperationException("Synthetic observer");
        chat.ContentCommitted += () => seen = a.Store.GetMessagesAsync(conversation).GetAwaiter().GetResult().Single().Id;
        var message = await Distributed(a).SendToConversationAsync(conversation, "Durable");
        Assert.Equal(message.Id, seen);
    }

    [Fact]
    public async Task CancelledWriteDoesNotNotifyOrChangeCommittedProfile()
    {
        await using var a = new TestNode(Guid.NewGuid(), FrameworkIO.RandomBytes(32), "Before");
        await a.InitializeAsync();
        var chat = Chat(a);
        var profile = await chat.GetProfileAsync();
        var before = chat.Revision;
        var callbacks = 0;
        chat.ContentCommitted += () => Interlocked.Increment(ref callbacks);
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => chat.WriteAsync(db =>
        {
            var row = db.Required<LocalUserProfile>("Id=$0", profile.Id);
            row.DisplayName = "Uncommitted";
            db.SaveChanges();
            cancel.Cancel();
            return Task.FromResult(true);
        }, cancel.Token));
        Assert.Equal(0, Volatile.Read(ref callbacks));
        Assert.Equal(before, chat.Revision);
        var actual = await chat.GetProfileAsync();
        Assert.Equal(profile.Id, actual.Id);
        Assert.Equal(profile.DisplayName, actual.DisplayName);
    }

    private sealed class NoRouteTransport : IClusterTransport
    {
        internal int Attempts;
        public Task<T> CallAsync<T>(PeerEndpoint peer, string type, object payload, CancellationToken ct)
        {
            Interlocked.Increment(ref Attempts);
            return Task.FromException<T>(new IOException("Known peer is temporarily offline"));
        }
    }

    [Fact]
    public async Task PendingMessageSurvivesFailedRoundAndProcessRestartWithSameId()
    {
        var cluster = Guid.NewGuid();
        var secret = FrameworkIO.RandomBytes(32);
        await using var recipient = new TestNode(cluster, secret, "Recipient");
        await recipient.InitializeAsync();
        var peer = await recipient.Store.GetNodeInfoAsync();
        string root;
        Message saved;
        Guid senderNode;
        await using (var sender = new TestNode(cluster, secret, "Sender"))
        {
            root = sender.Options.DataDirectory;
            await sender.InitializeAsync();
            senderNode = (await sender.Store.GetIdentityAsync()).NodeId;
            await sender.Store.RememberPeerAsync(peer, "127.0.0.1");
            await recipient.Store.RememberPeerAsync(await sender.Store.GetNodeInfoAsync(), "127.0.0.1");
            var conversation = await sender.Store.OpenDirectAsync(peer.User.Id);
            saved = await Distributed(sender).SendToConversationAsync(conversation, "Persisted through restart");
            var transport = new NoRouteTransport();
            using var worker = Worker(sender, transport);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await worker.SynchronizeAsync(deadline.Token);
            Assert.True(Volatile.Read(ref transport.Attempts) > 0);
            Assert.Equal(1, await sender.Store.GetPendingCountAsync());
            Assert.Empty(await recipient.Store.GetMessagesAsync(conversation));
        }

        await using var reopened = new TestNode(cluster, secret, "Reopened", root);
        await reopened.InitializeAsync();
        Assert.Equal(senderNode, (await reopened.Store.GetIdentityAsync()).NodeId);
        Assert.Equal(saved.Id, Assert.Single(await reopened.Store.GetMessagesAsync(saved.ConversationId)).Id);
        var live = new ObservedTransport(Distributed(recipient), false);
        using var recovered = Worker(reopened, live);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await recovered.StartAsync(timeout.Token);
        try
        {
            await TestNode.WaitUntilAsync(async () => await reopened.Store.GetPendingCountAsync() == 0 &&
                (await recipient.Store.GetMessagesAsync(saved.ConversationId)).Any(item => item.Id == saved.Id), 8);
            await recovered.SynchronizeAsync(timeout.Token);
            var actual = Assert.Single(await recipient.Store.GetMessagesAsync(saved.ConversationId));
            Assert.Equal(saved.Id, actual.Id);
            Assert.Equal(saved.Text, actual.Text);
            Assert.Equal(senderNode, actual.OriginNodeId);
            Assert.Equal(0, await reopened.Store.GetPendingCountAsync());
        }
        finally { await recovered.StopAsync(timeout.Token); }
    }
}
