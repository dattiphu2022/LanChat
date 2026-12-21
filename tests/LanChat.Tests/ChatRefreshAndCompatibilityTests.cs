using System.Collections.Concurrent;
using System.Text.Json;
using LanChat.Application;
using LanChat.Infrastructure;
using LanChat.WinForms.Forms;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LanChat.Tests;

public sealed class ChatRefreshAndCompatibilityTests
{
    [Fact]
    public void AuthenticatedOtherProtocolWarnsWithoutRejectingCompatibleOlderRelease()
    {
        const long now = 1_000_000;
        var options = new NodeOptions { ClusterId = Guid.NewGuid(), ClusterSecret = FrameworkIO.RandomBytes(32) };
        var wire = new WireProtocol(options, () => now);
        var health = new NetworkHealth();
        var peerId = Guid.NewGuid();
        var peer = new NodeInfoDto(peerId, "Older compatible node", NodeOptions.DefaultServicePort,
            new(Guid.NewGuid(), "Test user", null, null, null, null, null, null), ApplicationVersion: "1.2.18");

        void Observe(byte[] packet)
        {
            try
            {
                var found = wire.DecodeDiscovery(packet, out var skewed);
                Assert.False(skewed);
                Assert.Equal("1.2.18", WireProtocol.Payload<NodeInfoDto>(found).ApplicationVersion);
            }
            catch (NetworkRejection ex) { health.NoteRejection(ex, NullLogger.Instance); }
        }

        var compatible = wire.Encode(peerId, "DiscoveryResponse", peer);
        Observe(compatible);
        Assert.Null(health.DiscoveryIssue);
        Assert.Null(health.ProtocolCompatibilityNotice);
        var incompatible = wire.Decode(compatible, rejectReplay: false) with
        {
            RequestId = Guid.NewGuid(), ProtocolVersion = NodeInfoDto.CurrentProtocol - 1, Mac = ""
        };
        Observe(JsonSerializer.SerializeToUtf8Bytes(incompatible with { Mac = Convert.ToBase64String(new byte[32]) }));
        Assert.NotNull(health.DiscoveryIssue);
        Assert.Null(health.ProtocolCompatibilityNotice); // Different protocol without the network's MAC is not a version finding.

        var signed = incompatible with { Mac = Convert.ToBase64String(FrameworkIO.Hmac(options.ClusterSecret,
            JsonSerializer.SerializeToUtf8Bytes(incompatible))) };
        Observe(JsonSerializer.SerializeToUtf8Bytes(signed));
        var advisory = Assert.IsType<string>(health.ProtocolCompatibilityNotice);
        Assert.Contains($"v{NodeInfoDto.CurrentProtocol}", advisory);
        Assert.Equal(advisory, health.DiscoveryIssue);
        Assert.Null(health.Error);
        Observe(wire.Encode(peerId, "DiscoveryResponse", peer));
        Assert.Equal(advisory, health.ProtocolCompatibilityNotice);
    }

    [Fact]
    public void CommitRefreshCoalescesAndResumesAfterAnInProgressUiRefresh()
    {
        var callbacks = new ConcurrentQueue<Action>();
        var refreshes = 0;
        var busy = false;
        var signal = new ChatRefreshSignal(callbacks.Enqueue, () => !busy, () => refreshes++);
        Parallel.For(0, 100, _ => signal.Request());
        Assert.Single(callbacks);
        Assert.True(callbacks.TryDequeue(out var first));
        first!();
        Assert.Equal(1, refreshes);
        Assert.Empty(callbacks);

        busy = true;
        signal.Request();
        Assert.True(callbacks.TryDequeue(out var whileBusy));
        whileBusy!();
        Assert.Equal(1, refreshes);
        Assert.Empty(callbacks); // No scheduling spin while the UI is busy.
        busy = false;
        signal.PostIfPending();
        Assert.True(callbacks.TryDequeue(out var afterBusy));
        afterBusy!();
        Assert.Equal(2, refreshes);

        signal.Request();
        signal.Stop();
        Assert.True(callbacks.TryDequeue(out var afterDisposal));
        afterDisposal!();
        signal.Request();
        Assert.Empty(callbacks);
        Assert.Equal(2, refreshes);
    }

    [Fact]
    public void UnavailableUiDispatcherAllowsTimerToRetryTheSamePendingRevision()
    {
        var callbacks = new ConcurrentQueue<Action>();
        var stopped = true;
        var refreshes = 0;
        var signal = new ChatRefreshSignal(callback =>
        {
            if (stopped) throw new InvalidOperationException("Dispatcher temporarily unavailable.");
            callbacks.Enqueue(callback);
        }, () => true, () => refreshes++);

        signal.Request();
        Assert.Empty(callbacks);
        Assert.Equal(0, refreshes);
        stopped = false;
        signal.PostIfPending();
        Assert.True(callbacks.TryDequeue(out var recovered));
        recovered!();
        Assert.Equal(1, refreshes);
        signal.PostIfPending();
        Assert.Empty(callbacks);
    }

    [Fact]
    public async Task RolledBackProfileChangeDoesNotSignalAndFaultyObserverDoesNotPreventSuccessfulCommit()
    {
        await using var node = new TestNode(Guid.NewGuid(), FrameworkIO.RandomBytes(32), "Original");
        await node.InitializeAsync();
        var chat = node.Host.Services.GetRequiredService<ChatStore>();
        var identity = await chat.GetIdentityAsync();
        var listeners = 0;
        var initialRevision = chat.Revision;
        void DisposedListener() => throw new ObjectDisposedException("Test view");
        void LiveListener() => listeners++;
        chat.ContentCommitted += DisposedListener;
        chat.ContentCommitted += LiveListener;
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => chat.WriteAsync<bool>(db =>
            {
                Assert.Equal(1, db.Execute("UPDATE Users SET DisplayName=$0 WHERE Id=$1", "Uncommitted", identity.UserId));
                db.NoteContentChange();
                throw new InvalidOperationException("Synthetic error before commit.");
            }, CancellationToken.None));
            Assert.Equal(initialRevision, chat.Revision);
            Assert.Equal(0, listeners);
            var profile = await chat.GetProfileAsync();
            Assert.Equal("Original", profile.DisplayName);
            profile.DisplayName = "Committed";
            await chat.SaveProfileAsync(profile);
            Assert.Equal(1, listeners);
            Assert.Equal("Committed", (await chat.GetProfileAsync()).DisplayName);
        }
        finally
        {
            chat.ContentCommitted -= DisposedListener;
            chat.ContentCommitted -= LiveListener;
        }
    }

    [Fact]
    public async Task ReceiverRefreshSignalReadsCommittedIncomingMessage()
    {
        var cluster = Guid.NewGuid();
        var secret = FrameworkIO.RandomBytes(32);
        await using var sender = new TestNode(cluster, secret, "Sender");
        await using var receiver = new TestNode(cluster, secret, "Receiver");
        await sender.InitializeAsync();
        await receiver.InitializeAsync();
        var me = await sender.Store.GetNodeInfoAsync();
        var target = await receiver.Store.GetNodeInfoAsync();
        await sender.Store.RememberPeerAsync(target, "127.0.0.1");
        await receiver.Store.RememberPeerAsync(me, "127.0.0.1");
        var conversation = await sender.Store.OpenDirectAsync(target.User.Id);
        var outgoing = sender.Host.Services.GetRequiredService<IDistributedStore>();
        var incoming = receiver.Host.Services.GetRequiredService<ChatStore>();
        var message = await outgoing.SendToConversationAsync(conversation, "Committed before refreshing");
        var events = await outgoing.GetOutboxAsync();
        var callbacks = new ConcurrentQueue<Action>();
        var rendered = false;
        var signal = new ChatRefreshSignal(callbacks.Enqueue, () => true, () =>
        {
            var items = incoming.GetMessagesAsync(conversation).GetAwaiter().GetResult();
            rendered = items.Any(item => item.Id == message.Id);
        });
        incoming.ContentCommitted += signal.Request;
        try
        {
            await incoming.ImportEventsAsync(new(events));
            Assert.False(rendered); // A listener only posts; it never touches UI on the writer.
            Assert.True(callbacks.TryDequeue(out var refresh));
            refresh!();
            Assert.True(rendered);
            Assert.Empty(callbacks);
        }
        finally
        {
            incoming.ContentCommitted -= signal.Request;
            signal.Stop();
        }
    }
}
