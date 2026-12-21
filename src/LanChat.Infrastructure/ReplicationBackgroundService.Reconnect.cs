using LanChat.Application;
using Microsoft.Extensions.Logging;

namespace LanChat.Infrastructure;

public sealed partial class ReplicationBackgroundService
{
    private const int ResumePageSize = 20;
    private readonly Queue<Guid> _returned = new();
    private readonly HashSet<Guid> _scheduledReturns = new();
    private readonly Dictionary<Guid, long> _recentReturns = new();
    private readonly SemaphoreSlim _resumeWake = new(0, 1);

    private void QueueReturnedPeer(Guid node)
    {
        if (faults.PauseReplication) return;
        lock (_returned)
        {
            if (_scheduledReturns.Count >= 32 || _scheduledReturns.Contains(node)) return;
            if (_recentReturns.TryGetValue(node, out var last) && FrameworkIO.Elapsed(last) < TimeSpan.FromSeconds(5)) return;
            if (_recentReturns.Count >= 64 && !_recentReturns.ContainsKey(node))
                _recentReturns.Remove(_recentReturns.OrderBy(pair => pair.Value).First().Key);
            _recentReturns[node] = System.Diagnostics.Stopwatch.GetTimestamp();
            _scheduledReturns.Add(node);
            _returned.Enqueue(node);
            if (_resumeWake.CurrentCount == 0) _resumeWake.Release();
        }
    }

    // No polling, extra listener, or persistent session. Ordinary reconciliation can be
    // replaying another peer for a long time. Bridge only a small prefix of the two
    // endpoint origins on verified return; existing reconciliation remains authoritative.
    private async Task ResumeReturnedPeersAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                await _resumeWake.WaitAsync(ct).ConfigureAwait(false);
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    Guid node;
                    lock (_returned) { if (_returned.Count == 0) break; node = _returned.Dequeue(); }
                    try
                    {
                        if (faults.PauseReplication || chat.PeerContactAge(node) > ChatStore.PeerPresenceWindow) continue;
                        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        budget.CancelAfter(TimeSpan.FromSeconds(3));
                        await BridgeReturnedPeerAsync(node, budget.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    { logger.LogDebug("Reconnect catch-up deferred for {Node}: {Type}", node, ex.GetType().Name); }
                    finally { lock (_returned) _scheduledReturns.Remove(node); }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async Task BridgeReturnedPeerAsync(Guid node, CancellationToken ct)
    {
        var route = chat.GetPreferredPeerEndpoint(new(node, "", 0), ct);
        if (route.Port == 0) return;
        var self = await chat.GetNodeInfoAsync(ct).ConfigureAwait(false);
        var remote = await transport.CallAsync<ReplicationDigest>(route, "Digest", self, ct).ConfigureAwait(false);
        var local = await store.GetDigestAsync(ct).ConfigureAwait(false);
        static long Cursor(ReplicationDigest digest, Guid origin) =>
            digest.Cursors.FirstOrDefault(item => item.OriginNodeId == origin)?.LastOriginSequence ?? 0;
        var from = Cursor(remote, self.NodeId);
        var to = Cursor(local, self.NodeId);
        if (from < to && !faults.PauseReplication)
        {
            var batch = WithinWatermark(await store.GetEventRangeAsync(new(self.NodeId, from, ResumePageSize), ct)
                .ConfigureAwait(false), self.NodeId, from, to, ResumePageSize);
            if (batch.Events.Length > 0)
            {
                if (remote.SupportsGroupHistory)
                    batch = await chat.AddGroupHistoryAsync(batch, node, ct).ConfigureAwait(false);
                var ack = await transport.CallAsync<EventAck>(route, "EventPush", batch, ct).ConfigureAwait(false);
                await RecordPageAckAsync(batch, ack, ct).ConfigureAwait(false);
            }
        }
        from = Cursor(local, node);
        to = Cursor(remote, node);
        if (from < to && !faults.PauseReplication)
        {
            var request = new EventRangeRequest(node, from, ResumePageSize) { IncludeGroupHistory = remote.SupportsGroupHistory };
            var batch = WithinWatermark(await transport.CallAsync<EventBatch>(route, "EventRange", request, ct)
                .ConfigureAwait(false), node, from, to, ResumePageSize);
            if (batch.Events.Length > 0) await store.ImportEventsAsync(batch, ct).ConfigureAwait(false);
        }
    }

    // A valid peer may have appended more since it sent the digest, including a sparse
    // future tail. Only work up to the advertised contiguous cursor in this sweep.
    private static EventBatch WithinWatermark(EventBatch batch, Guid origin, long after, long watermark, int limit)
    {
        if (batch.Events.Length > limit) throw new InvalidDataException("History page exceeds requested size.");
        var expected = after;
        var count = 0;
        foreach (var item in batch.Events)
        {
            if (item.OriginNodeId != origin) throw new InvalidDataException("History origin does not match.");
            if (item.OriginSequence > watermark) break;
            if (item.OriginSequence != ++expected) throw new InvalidDataException("History sequence does not match.");
            count++;
        }
        if (count == batch.Events.Length) return batch;
        var events = batch.Events.Take(count).ToArray();
        var ids = new HashSet<Guid>(events.Select(e => e.Id));
        return new(events) { GroupHistoryKeys = batch.GroupHistoryKeys.Where(key => ids.Contains(key.EventId)).ToArray() };
    }

    private async Task<bool> RecordPageAckAsync(EventBatch page, EventAck ack, CancellationToken ct)
    {
        var ids = new HashSet<Guid>(page.Events.Select(e => e.Id));
        var accepted = ack.EventIds.Where(ids.Contains).Distinct().ToArray();
        if (accepted.Length > 0) await store.RecordOutboxResultAsync(accepted, true, ct).ConfigureAwait(false);
        return accepted.Length == ids.Count && ack.EventIds.Length == ids.Count;
    }
}
