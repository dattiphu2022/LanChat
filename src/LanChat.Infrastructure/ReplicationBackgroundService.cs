using System.Text.Json;
using System.Diagnostics;
using System.Collections.Concurrent;
using LanChat.Application;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LanChat.Infrastructure;

public sealed partial class ReplicationBackgroundService(IDistributedStore store, ChatStore chat, IClusterTransport transport, IConsensusService consensus,
    NodeOptions options, FaultInjection faults, NodeRuntimeState runtime, ILogger<ReplicationBackgroundService> logger) : BackgroundService
{
    private static readonly TimeSpan ActiveReconciliationInterval = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan QuietReconciliationInterval = TimeSpan.FromSeconds(12);
    private const int HistoryReplayPageSize = 32;
    private static readonly TimeSpan DurableDispatchGrace = TimeSpan.FromMilliseconds(1250);
    private static readonly TimeSpan DueDispatchSpacing = TimeSpan.FromMilliseconds(200);
    private long _outboxGraceStart;
    private readonly SemaphoreSlim _sync = new(1, 1);
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly object _leaderGate = new();
    private Guid? _newLeader;
    private CancellationTokenSource? _normalRound;
    private long _lastPeerRevision;
    private readonly ConcurrentDictionary<Guid, (string? Local, string? Remote)> _groupHistoryRevisions = new();
    private void OnLeaderReady(Guid node, long term)
    {
        lock (_leaderGate)
        {
            _newLeader = node;
            _normalRound?.Cancel();
        }
        WakeScheduler();
    }
    private void WakeScheduler()
    {
        try { _wake.Release(); } catch (SemaphoreFullException) { }
    }
    public Task SynchronizeAsync(CancellationToken ct) => SynchronizeAsync(null, ct);
    internal async Task<bool> SynchronizeAsync(Guid? preferred, CancellationToken ct, bool activeOnly = false, bool reconcile = true)
    {
        if (faults.PauseReplication) return false;
        await _sync.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var peers = activeOnly ? chat.GetActivePeerEndpoints(ct) : await store.GetPeerEndpointsAsync(ct);
            if (activeOnly && peers.Length == 0 && reconcile) return false;
            var pending = await store.GetOutboxAsync(ct);
            if (!reconcile && pending.Length == 0) return true;
            if (peers.Length == 0)
            {
                if (pending.Length > 0)
                    await store.RecordOutboxResultAsync(pending.Select(x => x.Id).ToArray(), false, ct);
                return false;
            }

            var self = reconcile ? await chat.GetNodeInfoAsync(ct) : null;
            var leader = preferred;
            if (reconcile && leader is null && peers.Length > 1)
            {
                var state = await consensus.GetStatusAsync(ct);
                leader = state.PairCoordinatorNodeId ?? state.LeaderNodeId;
            }

            var pendingIds = new HashSet<Guid>(pending.Select(x => x.Id));
            var acknowledged = new HashSet<Guid>();
            var synced = 0;
            var changed = 0;
            async Task SyncPeer(PeerEndpoint peer, CancellationToken token)
            {
                var sent = new HashSet<Guid>();
                async Task PushAsync(EventDto[] events, CancellationToken cancellation)
                {
                    var ack = await transport.CallAsync<EventAck>(peer, "EventPush", new EventBatch(events), cancellation);
                    var accepted = events.Select(item => item.Id).Intersect(ack.EventIds).ToArray();
                    sent.UnionWith(accepted);
                    lock (acknowledged) acknowledged.UnionWith(accepted);
                }

                async Task FlushUserActivityAsync(CancellationToken cancellation)
                {
                    var current = await chat.GetOutboxAsync(includeReceipts: false, cancellation);
                    var unsent = current.Where(item => !sent.Contains(item.Id)).ToArray();
                    if (unsent.Length > 0) await PushAsync(unsent, cancellation);
                }

                try
                {
                    if (pending.Length > 0) await PushAsync(pending, token);
                    if (self is not null && await ReconcilePeerAsync(peer, self, token, FlushUserActivityAsync)) Interlocked.Increment(ref changed);
                    Interlocked.Increment(ref synced);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception ex) when (NetworkFailure(ex))
                { logger.LogDebug("Replication peer unavailable {Node}: {Type}", peer.NodeId, ex.GetType().Name); }
            }

            var first = preferred.HasValue ? peers.FirstOrDefault(peer => peer.NodeId == preferred) : null;
            if (first is not null)
            {
                logger.LogInformation("Immediate sync started with leader {Node}", first.NodeId);
                await SyncPeer(first, ct);
            }

            var live = reconcile ? null : new HashSet<Guid>(chat.PeerPresence.Active());
            await FrameworkIO.ForEachAsync(peers.Where(peer => peer.NodeId != first?.NodeId)
                .OrderByDescending(peer => peer.NodeId == leader || live?.Contains(peer.NodeId) == true), options.ResourceSaving.Enabled ? 1 : 4, ct, SyncPeer);
            if (acknowledged.Count > 0) await store.RecordOutboxResultAsync(acknowledged.ToArray(), true, ct);
            var failed = pendingIds.Except(acknowledged).ToArray();
            if (failed.Length > 0) await store.RecordOutboxResultAsync(failed, false, ct);
            if (synced > 0) faults.LastSync = DateTimeOffset.UtcNow;
            return synced == peers.Length && pending.Length == 0 && changed == 0;
        }
        finally { _sync.Release(); }
    }
    private static bool NetworkFailure(Exception ex) => ex is ObjectDisposedException or IOException or InvalidDataException or System.Net.Sockets.SocketException or OperationCanceledException or JsonException or System.Security.Authentication.AuthenticationException;
    public async Task ReconcilePeerAsync(PeerEndpoint peer, CancellationToken ct) =>
        await ReconcilePeerAsync(peer, await chat.GetNodeInfoAsync(ct), ct);

    private async Task<bool> ReconcilePeerAsync(PeerEndpoint peer, NodeInfoDto self, CancellationToken ct,
        Func<CancellationToken, Task>? flushUserActivity = null)
    {
        var remote = await transport.CallAsync<ReplicationDigest>(peer, "Digest", self, ct);
        var localRevision = chat.Revision;
        var localDigest = await store.GetDigestAsync(ct);
        var transferred = false;
        var complete = true;
        var revision = (Local: localDigest.GroupHistoryRevision, Remote: remote.GroupHistoryRevision);
        var replayHistory = remote.SupportsGroupHistory &&
            (!_groupHistoryRevisions.TryGetValue(peer.NodeId, out var previous) || previous != revision);
        // Replaying history can decrypt, rewrap and project each event within a single RPC deadline.
        EventRangeRequest Page(Guid origin, long after) => new(origin, after, replayHistory ? HistoryReplayPageSize : 100);
        var local = localDigest.Cursors.ToDictionary(x => x.OriginNodeId, x => x.LastOriginSequence);
        IEnumerable<CursorDto> remoteOrigins = remote.Cursors;
        if (replayHistory)
        {
            // Restore missing messages before replaying receipt-heavy origins.
            var missingMessages = chat.MissingGroupMessageOrigins(ct);
            remoteOrigins = remoteOrigins.OrderByDescending(origin => missingMessages.Contains(origin.OriginNodeId));
        }
        foreach (var origin in remoteOrigins)
        {
            var cursor = replayHistory ? 0 : local.GetValueOrDefault(origin.OriginNodeId);
            while (cursor < origin.LastOriginSequence)
            {
                transferred = true;
                var batch = await transport.CallAsync<EventBatch>(peer, "EventRange",
                    Page(origin.OriginNodeId, cursor) with { IncludeGroupHistory = remote.SupportsGroupHistory }, ct);
                batch = WithinWatermark(batch, origin.OriginNodeId, cursor, origin.LastOriginSequence, Page(origin.OriginNodeId, cursor).Limit);
                if (batch.Events.Length == 0) { complete = false; break; }
                if (batch.Events.Any(item => item.OriginNodeId != origin.OriginNodeId || item.OriginSequence <= cursor))
                    throw new InvalidDataException("Trang lịch sử không khớp vị trí đồng bộ.");
                await store.ImportEventsAsync(batch, ct);
                var next = batch.Events.Last().OriginSequence;
                if (next <= cursor) break; cursor = next;
                // A long replay must leave room for edits, reactions and new messages.
                if (replayHistory && flushUserActivity is not null) await flushUserActivity(ct);
            }
        }
        var ours = localRevision == chat.Revision ? localDigest.Cursors : (await store.GetDigestAsync(ct)).Cursors;
        foreach (var origin in ours)
        {
            var after = replayHistory ? 0 : remote.Cursors.FirstOrDefault(x => x.OriginNodeId == origin.OriginNodeId)?.LastOriginSequence ?? 0;
            while (after < origin.LastOriginSequence)
            {
                transferred = true;
                var request = Page(origin.OriginNodeId, after);
                var batch = WithinWatermark(await store.GetEventRangeAsync(request, ct), origin.OriginNodeId, after, origin.LastOriginSequence, request.Limit);
                if (batch.Events.Length == 0) { complete = false; break; }
                if (remote.SupportsGroupHistory) batch = await chat.AddGroupHistoryAsync(batch, peer.NodeId, ct);
                var ack = await transport.CallAsync<EventAck>(peer, "EventPush", batch, ct);
                if (!await RecordPageAckAsync(batch, ack, ct).ConfigureAwait(false)) { complete = false; break; }
                after = batch.Events[batch.Events.Length - 1].OriginSequence;
                if (replayHistory && flushUserActivity is not null) await flushUserActivity(ct);
            }
        }
        if (complete && remote.SupportsGroupHistory) _groupHistoryRevisions[peer.NodeId] = revision;
        return transferred;
    }
    private void OnOutboxScheduleChanged(bool added)
    {
        if (added)
            Interlocked.CompareExchange(ref _outboxGraceStart, Stopwatch.GetTimestamp(), 0);
        WakeScheduler();
    }

    private static TimeSpan Remaining(TimeSpan deadline, long since) =>
        since == 0 ? TimeSpan.Zero : deadline - FrameworkIO.Elapsed(since);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        long lastReconcile = 0, lastActiveReconcile = 0, lastDispatch = 0, outboxRevision = -1;
        var activeInterval = ActiveReconciliationInterval;
        var nextOutboxRetry = long.MaxValue;
        runtime.LeaderReady += OnLeaderReady;
        using var liveLifetime = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        chat.InteractiveEventCommitted += QueueLiveMessage;
        chat.OutboxScheduleChanged += OnOutboxScheduleChanged;
        chat.PeerDirectoryChanged += WakeScheduler;
        chat.VerifiedPeerReturned += QueueReturnedPeer;
        var liveDelivery = DeliverLiveMessagesAsync(liveLifetime.Token);
        var resumedDelivery = ResumeReturnedPeersAsync(liveLifetime.Token);
        try
        {
            await chat.RepairGroupHistoryAsync(stoppingToken).ConfigureAwait(false);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    if (faults.PauseReplication)
                    {
                        await _wake.WaitAsync(ActiveReconciliationInterval, stoppingToken).ConfigureAwait(false);
                        continue;
                    }

                    var peerRevision = chat.PresenceRevision;
                    var queueRevision = chat.OutboxRevision;
                    if (outboxRevision != queueRevision)
                    {
                        nextOutboxRetry = chat.NextOutboxRetryTicks(stoppingToken);
                        outboxRevision = queueRevision;
                    }

                    var fullWait = Remaining(options.ReconciliationInterval, lastReconcile);
                    var activeWait = Remaining(activeInterval, lastActiveReconcile);
                    var grace = Interlocked.Read(ref _outboxGraceStart);
                    var graceWait = Remaining(DurableDispatchGrace, grace);
                    var retryWait = TimeSpan.FromTicks(Math.Max(
                        Math.Min(nextOutboxRetry, DateTime.MaxValue.Ticks) - DateTime.UtcNow.Ticks, 0));
                    if (nextOutboxRetry == long.MaxValue && grace != 0)
                        Interlocked.CompareExchange(ref _outboxGraceStart, 0, grace);
                    if (graceWait > retryWait) retryWait = graceWait;
                    var dispatchWait = Remaining(DueDispatchSpacing, lastDispatch);
                    if (dispatchWait > retryWait) retryWait = dispatchWait;

                    Guid? preferred;
                    using var round = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    lock (_leaderGate)
                    {
                        preferred = _newLeader; _newLeader = null;
                        _normalRound = round;
                    }
                    var fullRound = preferred.HasValue || peerRevision != _lastPeerRevision || fullWait <= TimeSpan.Zero;
                    var reconcile = fullRound || activeWait <= TimeSpan.Zero;
                    try
                    {
                        if (reconcile || retryWait <= TimeSpan.Zero)
                        {
                            if (grace != 0)
                                Interlocked.CompareExchange(ref _outboxGraceStart, 0, grace);
                            // Fast events get a short head start. A retry deadline sends pending
                            // events only; periodic Digest/EventRange stays as anti-entropy for
                            // one-way links, interrupted history and peers that still use v4 polling.
                            var quiet = await SynchronizeAsync(preferred, round.Token, activeOnly: reconcile && !fullRound, reconcile: reconcile).ConfigureAwait(false);
                            lastDispatch = Stopwatch.GetTimestamp();
                            if (reconcile)
                            {
                                activeInterval = quiet ? QuietReconciliationInterval : ActiveReconciliationInterval;
                                lastActiveReconcile = Stopwatch.GetTimestamp();
                                if (fullRound)
                                {
                                    _lastPeerRevision = peerRevision;
                                    lastReconcile = lastActiveReconcile;
                                }
                            }
                            continue;
                        }
                    }
                    catch (OperationCanceledException) when (round.IsCancellationRequested && !stoppingToken.IsCancellationRequested) { continue; }
                    finally { lock (_leaderGate) _normalRound = null; }

                    // Queue/peer/leader changes signal the semaphore. Idle replication no
                    // longer wakes every 750 ms just to recheck unchanged state.
                    var due = fullWait < activeWait ? fullWait : activeWait;
                    if (retryWait < due) due = retryWait;
                    await _wake.WaitAsync(TimeSpan.FromMilliseconds(Math.Min(Math.Max(due.TotalMilliseconds, 1), int.MaxValue)),
                        stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Replication cycle failed");
                    await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally
        {
            runtime.LeaderReady -= OnLeaderReady;
            chat.InteractiveEventCommitted -= QueueLiveMessage;
            chat.OutboxScheduleChanged -= OnOutboxScheduleChanged;
            chat.PeerDirectoryChanged -= WakeScheduler;
            chat.VerifiedPeerReturned -= QueueReturnedPeer;
            liveLifetime.Cancel();
            await Task.WhenAll(liveDelivery, resumedDelivery).ConfigureAwait(false);
        }
    }
}
