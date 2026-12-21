using System.Diagnostics;
using LanChat.Application;
using LanChat.Domain;
using LanChat.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace LanChat.Tests;

public sealed class PeerPresenceTests
{
    [Fact]
    public async Task ReachableQuietPeerStaysOnlineWithoutUdpReplicationOrConsensusAndStoppedPeerExpires()
    {
        var cluster = Guid.NewGuid();
        var secret = FrameworkIO.RandomBytes(32);
        await using var local = new TestNode(cluster, secret);
        await using var remote = new TestNode(cluster, secret);
        await local.InitializeAsync();
        await remote.InitializeAsync();
        local.Options.ResourceSaving.Enabled = true;
        var service = local.Host.Services.GetServices<IHostedService>().OfType<PeerPresenceBackgroundService>().Single();
        var listener = remote.Host.Services.GetServices<IHostedService>().OfType<PeerConnectionManager>().Single();
        var store = local.Host.Services.GetRequiredService<ChatStore>();
        var remoteStore = remote.Host.Services.GetRequiredService<ChatStore>();
        var writing = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWrite = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var outstandingWrite = Task.CompletedTask;
        long stamp = Stopwatch.GetTimestamp();
        long nowUtc = DateTime.UtcNow.Ticks;
        store.PeerPresence.Timestamp = remoteStore.PeerPresence.Timestamp = () => Interlocked.Read(ref stamp);
        store.PeerPresence.UtcTicks = remoteStore.PeerPresence.UtcTicks = () => Interlocked.Read(ref nowUtc);
        await listener.StartAsync(default);
        try
        {
            var peer = await remote.Store.GetNodeInfoAsync();
            var caller = await local.Store.GetNodeInfoAsync();
            await local.Store.RememberPeerAsync(peer, "127.0.0.1");
            await remote.Store.RememberPeerAsync(caller, "127.0.0.1");
            var conversation = await local.Store.OpenDirectAsync(peer.User.Id);
            var first = Assert.Single(await local.Store.GetUsersAsync());
            outstandingWrite = remoteStore.WriteAsync(async _ =>
            {
                writing.TrySetResult(true);
                await releaseWrite.Task;
                return true;
            }, default);
            await TestNode.WaitUntilAsync(() => Task.FromResult(writing.Task.IsCompleted), 5);
            await service.StartAsync(default);
            // Advance two quiet windows and await observable, authenticated probes in both
            // directions. The total exceeds the expiry age with no real 16-second sleep.
            for (var i = 0; i < 2; i++)
            {
                Interlocked.Add(ref nowUtc, TimeSpan.FromSeconds(8).Ticks);
                var expected = Interlocked.Add(ref stamp, Stopwatch.Frequency * 8);
                try
                {
                    await TestNode.WaitUntilAsync(() => Task.FromResult(
                        store.PeerPresence.Read(peer.NodeId)?.Timestamp == expected &&
                        remoteStore.PeerPresence.Read(caller.NodeId)?.Timestamp == expected), 12);
                }
                catch (TaskCanceledException)
                {
                    Assert.Fail($"Heartbeat {i + 1} did not refresh both peers: local age {store.PeerContactAge(peer.NodeId)}, " +
                        $"remote age {remoteStore.PeerContactAge(caller.NodeId)} with the receiver SQLite writer still held.");
                }
            }
            var rest = Assert.Single(await local.Store.GetUsersAsync());
            Assert.Equal(PresenceStatus.Online, rest.Presence);
            Assert.True(rest.LastSeenTicks > first.LastSeenTicks);
            Assert.Equal(PresenceStatus.Online, Assert.Single(await local.Store.GetConversationsAsync()).Presence);
            var remoteView = Assert.Single(await remote.Store.GetUsersAsync());
            Assert.Equal(PresenceStatus.Online, remoteView.Presence);
            Assert.Equal((await local.Store.GetIdentityAsync()).NodeId, remoteView.NodeId); // One live connection updates both sides.

            releaseWrite.TrySetResult(true);
            await outstandingWrite;
            await listener.StopAsync(default);
            var revision = store.PresenceRevision;
            // Moving wall time is not how we create expiration; advance solely the independent monotonic clock.
            Interlocked.Add(ref stamp, Stopwatch.Frequency * 16);
            await TestNode.WaitUntilAsync(() => Task.FromResult(store.PresenceRevision > revision));
            Assert.Equal(PresenceStatus.Offline, Assert.Single(await local.Store.GetUsersAsync()).Presence);
            Assert.Equal(conversation, Assert.Single(await local.Store.GetConversationsAsync()).Id);
            Assert.Equal(PresenceStatus.Offline, Assert.Single(await local.Store.GetConversationsAsync()).Presence);
        }
        finally
        {
            releaseWrite.TrySetResult(true);
            await outstandingWrite;
            await service.StopAsync(default);
            await listener.StopAsync(default);
        }
    }

    [Fact]
    public async Task PresenceProbeRejectsOtherNodeAndUsesVerifiedAlternateAfterPortChange()
    {
        var cluster = Guid.NewGuid();
        var secret = FrameworkIO.RandomBytes(32);
        await using var local = new TestNode(cluster, secret);
        await using var remote = new TestNode(cluster, secret);
        await using var wrong = new TestNode(cluster, secret);
        await local.InitializeAsync();
        await remote.InitializeAsync();
        await wrong.InitializeAsync();
        var newListener = remote.Host.Services.GetServices<IHostedService>().OfType<PeerConnectionManager>().Single();
        var wrongListener = wrong.Host.Services.GetServices<IHostedService>().OfType<PeerConnectionManager>().Single();
        await wrongListener.StartAsync(default);
        await newListener.StartAsync(default);
        try
        {
            var store = local.Host.Services.GetRequiredService<ChatStore>();
            var transport = local.Host.Services.GetRequiredService<PeerTransport>();
            var self = await local.Store.GetNodeInfoAsync();
            var live = await remote.Store.GetNodeInfoAsync();
            // The same cryptographic peer used to have a different service port; another node now answers there.
            remote.Options.ServicePort = wrong.Options.ServicePort;
            var old = await remote.Store.GetNodeInfoAsync();
            remote.Options.ServicePort = live.ServicePort;
            await store.ObservePeerAsync(old, "127.0.0.1", ChatStore.PeerObservation.Discovery, default);
            Assert.False(await transport.ProbeKnownPeerAsync(new(live.NodeId, "127.0.0.1", old.ServicePort), self, default));
            Assert.Equal(PresenceStatus.Offline, Assert.Single(await store.GetUsersAsync()).Presence);
            await store.ObservePeerAsync(live, "127.0.0.1", ChatStore.PeerObservation.Discovery, default);
            Assert.Equal(old.ServicePort, Assert.Single(await store.GetUsersAsync()).ServicePort);
            Assert.True(await transport.ProbeKnownPeerAsync(new(live.NodeId, "127.0.0.1", old.ServicePort), self, default));
            var current = Assert.Single(await store.GetUsersAsync());
            Assert.Equal(PresenceStatus.Online, current.Presence);
            Assert.Equal(live.ServicePort, current.ServicePort);
            Assert.Equal(live.NodeId, current.NodeId);
        }
        finally { await newListener.StopAsync(default); await wrongListener.StopAsync(default); }
    }

    [Fact]
    public async Task VerifiedIncomingRouteRemainsOnlyAHintUntilItAnswersOutbound()
    {
        var cluster = Guid.NewGuid();
        var secret = FrameworkIO.RandomBytes(32);
        await using var local = new TestNode(cluster, secret);
        await using var remote = new TestNode(cluster, secret);
        await local.InitializeAsync();
        await remote.InitializeAsync();
        var store = local.Host.Services.GetRequiredService<ChatStore>();
        var known = await remote.Store.GetNodeInfoAsync();
        await store.RememberPeerAsync(known, "127.0.0.1");
        var preferred = new PeerEndpoint(known.NodeId, "127.0.0.1", known.ServicePort);
        do { remote.Options.ServicePort = TestNode.FreeTcpPort(); } while (remote.Options.ServicePort == known.ServicePort);
        var moved = await remote.Store.GetNodeInfoAsync();
        await store.ObservePresenceCallerAsync(moved, "127.0.0.2", default);
        Assert.Equal(preferred, store.GetPreferredPeerEndpoint(preferred, default));
        Assert.Contains(new PeerEndpoint(moved.NodeId, "127.0.0.2", moved.ServicePort), store.GetAlternatePeerEndpoints(preferred, default));
        var lastSeen = Assert.Single(await store.GetUsersAsync()).LastSeenTicks;
        var invalid = moved with { KeyProof = known.KeyProof };
        await Assert.ThrowsAsync<InvalidDataException>(() => store.ObservePresenceCallerAsync(invalid, "127.0.0.3", default));
        Assert.Equal(lastSeen, Assert.Single(await store.GetUsersAsync()).LastSeenTicks);
        Assert.DoesNotContain(store.GetAlternatePeerEndpoints(preferred, default), candidate => candidate.Address == "127.0.0.3");
    }

    [Fact]
    public async Task ClockChangesAndDiscoveryDoNotInventLivenessOrPrematurelyExpireIt()
    {
        var cluster = Guid.NewGuid();
        var secret = FrameworkIO.RandomBytes(32);
        await using var local = new TestNode(cluster, secret);
        await using var remote = new TestNode(cluster, secret);
        await local.InitializeAsync();
        await remote.InitializeAsync();
        var store = local.Host.Services.GetRequiredService<ChatStore>();
        var elapsed = Stopwatch.GetTimestamp();
        var utc = DateTime.UtcNow.Ticks;
        store.PeerPresence.Timestamp = () => elapsed;
        store.PeerPresence.UtcTicks = () => utc;
        var peer = await remote.Store.GetNodeInfoAsync();
        await store.ObservePeerAsync(peer, "127.0.0.1", ChatStore.PeerObservation.Discovery, default);
        Assert.Equal(PresenceStatus.Offline, Assert.Single(await store.GetUsersAsync()).Presence);
        await store.RememberPeerAsync(peer, "127.0.0.1");
        var first = Assert.Single(await store.GetUsersAsync());
        var revision = store.PresenceRevision;
        utc += TimeSpan.FromHours(12).Ticks;
        elapsed += Stopwatch.Frequency * 10;
        store.ReportExpiredPresence();
        Assert.Equal(revision, store.PresenceRevision);
        Assert.Equal(first, Assert.Single(await store.GetUsersAsync()));
        Assert.Single(store.GetActivePeerEndpoints(default));
        utc -= TimeSpan.FromDays(1).Ticks;
        elapsed += Stopwatch.Frequency * 6;
        store.ReportExpiredPresence();
        Assert.Equal(revision + 1, store.PresenceRevision);
        Assert.Equal(PresenceStatus.Offline, Assert.Single(await store.GetUsersAsync()).Presence);
        store.ReportExpiredPresence();
        Assert.Equal(revision + 1, store.PresenceRevision);
        await store.NotePeerConnectionAsync(peer.NodeId, default);
        Assert.Equal(revision + 2, store.PresenceRevision);
        Assert.Equal(utc, Assert.Single(await store.GetUsersAsync()).LastSeenTicks);
        Assert.Equal(PresenceStatus.Online, Assert.Single(await store.GetUsersAsync()).Presence);
    }
}
