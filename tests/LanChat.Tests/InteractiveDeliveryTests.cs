using System.Diagnostics;
using LanChat.Application;
using LanChat.Domain;
using LanChat.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Xunit.Abstractions;

namespace LanChat.Tests;

public class InteractiveDeliveryTests(ITestOutputHelper output)
{
    // No discovery, broadcasts or external endpoints. Gate only the historical Digest;
    // EventPush still uses the receiver's real validation, transaction and projections.
    private sealed class GatedTransport(IDistributedStore receiver) : IClusterTransport
    {
        internal readonly TaskCompletionSource<bool> InsideDigest = Signal();
        internal readonly TaskCompletionSource<bool> Release = Signal();
        internal volatile bool DropAck;
        public async Task<T> CallAsync<T>(PeerEndpoint peer, string type, object payload, CancellationToken ct)
        {
            object result;
            if (type == "Digest")
            {
                InsideDigest.TrySetResult(true);
                using var cancel = ct.Register(() => Release.TrySetCanceled());
                await Release.Task.ConfigureAwait(false);
                result = await receiver.GetDigestAsync(ct);
            }
            else if (type == "EventPush")
            {
                var ack = await receiver.ImportEventsAsync((EventBatch)payload, ct);
                result = DropAck ? new EventAck([Guid.Empty]) : ack;
            }
            else if (type == "EventRange") result = await receiver.GetEventRangeAsync((EventRangeRequest)payload, ct);
            else throw new InvalidOperationException(type);
            return (T)result;
        }
    }

    private static TaskCompletionSource<bool> Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class SlowRouteTransport(Guid stalled, IDistributedStore slow, IDistributedStore fast) : IClusterTransport
    {
        internal readonly TaskCompletionSource<bool> InHistory = Signal(), InSlowSend = Signal(), Release = Signal();

        private async Task WaitForRelease(CancellationToken ct)
        {
            var canceled = Signal();
            using var registration = ct.Register(() => canceled.TrySetCanceled());
            await await Task.WhenAny(Release.Task, canceled.Task);
        }

        public async Task<T> CallAsync<T>(PeerEndpoint peer, string type, object payload, CancellationToken ct)
        {
            var receiver = peer.NodeId == stalled ? slow : fast;
            object result;
            if (type == "Digest")
            {
                InHistory.TrySetResult(true);
                await WaitForRelease(ct);
                result = await receiver.GetDigestAsync(ct);
            }
            else if (type == "EventPush")
            {
                var batch = (EventBatch)payload;
                if (peer.NodeId == stalled && batch.Events.Any(e => e.Type == ReplicationEventType.MessageCreated))
                {
                    InSlowSend.TrySetResult(true);
                    await WaitForRelease(ct);
                }
                result = await receiver.ImportEventsAsync(batch, ct);
            }
            else if (type == "EventRange") result = await receiver.GetEventRangeAsync((EventRangeRequest)payload, ct);
            else throw new InvalidOperationException(type);
            return (T)result;
        }
    }

    [Fact]
    public async Task StalledLiveRecipientDoesNotHoldNextHealthyConversation()
    {
        var cluster = Guid.NewGuid();
        var secret = FrameworkIO.RandomBytes(32);
        await using var a = new TestNode(cluster, secret, "Sender");
        await using var b = new TestNode(cluster, secret, "Slow");
        await using var c = new TestNode(cluster, secret, "Healthy");
        await a.InitializeAsync();
        await b.InitializeAsync();
        await c.InitializeAsync();
        var me = await a.Store.GetNodeInfoAsync();
        var slow = await b.Store.GetNodeInfoAsync();
        var fast = await c.Store.GetNodeInfoAsync();
        await a.Store.RememberPeerAsync(slow, "127.0.0.1");
        await a.Store.RememberPeerAsync(fast, "127.0.0.1");
        await b.Store.RememberPeerAsync(me, "127.0.0.1");
        await c.Store.RememberPeerAsync(me, "127.0.0.1");
        var slowChat = await a.Store.OpenDirectAsync(slow.User.Id);
        var fastChat = await a.Store.OpenDirectAsync(fast.User.Id);
        var services = a.Host.Services;
        var store = services.GetRequiredService<IDistributedStore>();
        var transport = new SlowRouteTransport(slow.NodeId, b.Host.Services.GetRequiredService<IDistributedStore>(),
            c.Host.Services.GetRequiredService<IDistributedStore>());
        a.Options.ResourceSaving.Enabled = true;
        using var worker = new ReplicationBackgroundService(store, services.GetRequiredService<ChatStore>(), transport,
            services.GetRequiredService<IConsensusService>(), a.Options, services.GetRequiredService<FaultInjection>(),
            services.GetRequiredService<NodeRuntimeState>(), NullLogger<ReplicationBackgroundService>.Instance);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await worker.StartAsync(deadline.Token);
        try
        {
            await TestNode.WaitUntilAsync(() => Task.FromResult(transport.InHistory.Task.IsCompleted), 8);
            var deferred = await store.SendToConversationAsync(slowChat, "Deferred", ct: deadline.Token);
            await TestNode.WaitUntilAsync(() => Task.FromResult(transport.InSlowSend.Task.IsCompleted), 5);
            var clock = Stopwatch.StartNew();
            var prompt = await store.SendToConversationAsync(fastChat, "Independent", ct: deadline.Token);
            await TestNode.WaitUntilAsync(async () => (await c.Store.GetMessagesAsync(fastChat)).Any(m => m.Id == prompt.Id), 3);
            output.WriteLine("Healthy chat while another recipient stalls: {0} ms", clock.ElapsedMilliseconds);
            Assert.False(transport.Release.Task.IsCompleted);
            Assert.Contains(await store.GetOutboxAsync(deadline.Token), e => e.EntityId == deferred.Id);
            transport.Release.TrySetResult(true);
            await TestNode.WaitUntilAsync(async () => (await b.Store.GetMessagesAsync(slowChat)).Any(m => m.Id == deferred.Id), 10);
            Assert.Single(await c.Store.GetMessagesAsync(fastChat), m => m.Id == prompt.Id);
        }
        finally
        {
            transport.Release.TrySetResult(true);
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlineChatAndAttachmentAppearBeforeBlockedHistoryCompletes(bool saving)
    {
        var cluster = Guid.NewGuid();
        var secret = FrameworkIO.RandomBytes(32);
        await using var sender = new TestNode(cluster, secret, "Sender");
        await using var receiver = new TestNode(cluster, secret, "Receiver");
        await sender.InitializeAsync();
        await receiver.InitializeAsync();
        var target = await receiver.Store.GetNodeInfoAsync();
        await sender.Store.RememberPeerAsync(target, "127.0.0.1");
        await receiver.Store.RememberPeerAsync(await sender.Store.GetNodeInfoAsync(), "127.0.0.1");
        var source = sender.Host.Services;
        var inbox = receiver.Host.Services.GetRequiredService<IDistributedStore>();
        var outbox = source.GetRequiredService<IDistributedStore>();
        var chat = source.GetRequiredService<ChatStore>();
        var transport = new GatedTransport(inbox);
        sender.Options.ResourceSaving.Enabled = saving;
        using var worker = new ReplicationBackgroundService(outbox, chat, transport,
            source.GetRequiredService<IConsensusService>(), sender.Options, source.GetRequiredService<FaultInjection>(),
            source.GetRequiredService<NodeRuntimeState>(), NullLogger<ReplicationBackgroundService>.Instance);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        await worker.StartAsync(deadline.Token);
        try
        {
            await TestNode.WaitUntilAsync(() => Task.FromResult(transport.InsideDigest.Task.IsCompleted), 6);
            var conversation = await sender.Store.OpenDirectAsync(target.User.Id);
            var clock = Stopwatch.StartNew();
            transport.DropAck = true;
            var message = await outbox.SendToConversationAsync(conversation, "Live hello", ct: deadline.Token);
            await TestNode.WaitUntilAsync(async () => (await receiver.Store.GetMessagesAsync(conversation)).Any(m => m.Id == message.Id), 3);
            output.WriteLine("Text commit-to-receiver check (incl. polling): {0} ms", clock.ElapsedMilliseconds);
            var testFile = Path.Combine(sender.Options.DataDirectory, "sample.txt");
            File.WriteAllText(testFile, "synthetic bytes only");
            var file = await source.GetRequiredService<IFileTransferService>().ImportLocalAsync(testFile, deadline.Token);
            clock.Restart();
            var attachment = await outbox.SendToConversationAsync(conversation, "", attachments: [file], ct: deadline.Token);
            await TestNode.WaitUntilAsync(async () => (await inbox.GetAttachmentsAsync(ct: deadline.Token)).Any(f => f.Id == file.Id), 3);
            output.WriteLine("Attachment commit-to-receiver check (incl. polling): {0} ms", clock.ElapsedMilliseconds);
            Assert.False(transport.Release.Task.IsCompleted);
            var received = Assert.Single(await inbox.GetAttachmentsAsync(ct: deadline.Token));
            Assert.Equal(attachment.Id, received.MessageId);
            Assert.Equal(file.Sha256, received.Sha256);
            Assert.Contains(await outbox.GetOutboxAsync(deadline.Token), e => e.EntityId == attachment.Id);
            Assert.Contains(await outbox.GetOutboxAsync(deadline.Token), e => e.EntityId == message.Id);
            transport.DropAck = false;
            transport.Release.TrySetResult(true);
            await TestNode.WaitUntilAsync(async () => !(await outbox.GetOutboxAsync(deadline.Token)).Any(e => e.EntityId == attachment.Id || e.EntityId == message.Id), 6);
            var messages = await receiver.Store.GetMessagesAsync(conversation);
            Assert.Single(messages, m => m.Id == message.Id);
            Assert.Single(messages, m => m.Id == attachment.Id);
        }
        finally
        {
            transport.Release.TrySetResult(true);
            await worker.StopAsync(CancellationToken.None);
        }
    }
}
