using System.Text.Json;
using LanChat.Application;
using LanChat.Domain;
using Microsoft.Extensions.Logging;

namespace LanChat.Infrastructure;

public sealed partial class ChatStore
{
    internal (PeerEndpoint Route, Guid User)[] GetLiveRecipients(Guid[] audience, CancellationToken ct)
    {
        var activeIds = PeerPresence.Active();
        if (activeIds.Length == 0 || audience.Length == 0) return [];
        var active = new HashSet<Guid>(activeIds);
        using var db = database.Open(ct);
        var users = new HashSet<Guid>(audience);
        var rows = activeIds.Length <= 500 ? db.Rows<PeerNode>(In("NodeId", activeIds), Args(activeIds)) : db.Rows<PeerNode>();
        return rows.Where(p => active.Contains(p.NodeId) && users.Contains(p.UserId))
            .Select(p => (new PeerEndpoint(p.NodeId, p.IPAddress, p.ServicePort), p.UserId)).ToArray();
    }

    internal EventDto[] ReadCommittedMessages(Guid[] ids, CancellationToken ct)
    {
        using var db = database.Open(ct);
        return db.Rows<ReplicationEvent>(In("Id", ids) + " ORDER BY OriginSequence", Args(ids)).Select(ToEvent).ToArray();
    }
}

public sealed partial class ReplicationBackgroundService
{
    // Best-effort latency hints, never another outbox. A full queue, missed signal,
    // lost ACK, offline recipient or restart falls back to normal durable replication.
    private readonly Queue<(Guid Id, Guid[] Audience)> _liveMessages = new();
    private readonly SemaphoreSlim _liveWake = new(0, 1);
    private static readonly TimeSpan LiveSendBudget = TimeSpan.FromSeconds(1);

    private void QueueLiveMessage(Guid id, Guid[] audience)
    {
        if (faults.PauseReplication) return;
        lock (_liveMessages)
        {
            if (_liveMessages.Count >= 256) return;
            _liveMessages.Enqueue((id, audience));
            if (_liveWake.CurrentCount == 0) _liveWake.Release();
        }
    }

    private async Task DeliverLiveMessagesAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                await _liveWake.WaitAsync(ct).ConfigureAwait(false);
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    var hints = new Dictionary<Guid, Guid[]>();
                    lock (_liveMessages)
                        while (hints.Count < 20 && _liveMessages.Count > 0)
                        {
                            var hint = _liveMessages.Dequeue();
                            hints[hint.Id] = hint.Audience;
                        }
                    if (hints.Count == 0) break;
                    if (faults.PauseReplication) continue;
                    try
                    {
                        var targets = chat.GetLiveRecipients(hints.Values.SelectMany(users => users).Distinct().ToArray(), ct);
                        if (targets.Length == 0) continue;
                        var events = chat.ReadCommittedMessages(hints.Keys.ToArray(), ct);
                        var sizes = events.ToDictionary(e => e.Id, e => JsonSerializer.SerializeToUtf8Bytes(e).Length);
                        // A recently live route can disappear. Bound the entire optional round,
                        // including alternate routes, so the next healthy chat is not queued behind it.
                        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        budget.CancelAfter(LiveSendBudget);
                        await FrameworkIO.ForEachAsync(targets, options.ResourceSaving.Enabled ? 2 : 4, budget.Token, async (target, token) =>
                        {
                            // Send exactly the signed envelopes persisted by the normal transaction,
                            // and only to authenticated live devices belonging to the original audience.
                            var batch = new List<EventDto>();
                            var bytes = 0;
                            async Task Flush()
                            {
                                if (batch.Count == 0 || faults.PauseReplication) return;
                                var ack = await transport.CallAsync<EventAck>(target.Route, "EventPush", new EventBatch(batch.ToArray()), token).ConfigureAwait(false);
                                var accepted = batch.Select(e => e.Id).Intersect(ack.EventIds).ToArray();
                                if (accepted.Length != batch.Count) chat.NoteMissedLiveSend(target.Route.NodeId);
                                if (accepted.Length > 0) await store.RecordOutboxResultAsync(accepted, true, token).ConfigureAwait(false);
                                batch.Clear();
                                bytes = 0;
                            }
                            try
                            {
                                foreach (var e in events.Where(e => hints[e.Id].Contains(target.User)))
                                {
                                    if (batch.Count != 0 && bytes + sizes[e.Id] > 500_000) await Flush();
                                    if (faults.PauseReplication) return;
                                    batch.Add(e);
                                    bytes += sizes[e.Id];
                                }
                                await Flush();
                            }
                            catch (Exception ex) when (!ct.IsCancellationRequested && NetworkFailure(ex))
                            {
                                if (!token.IsCancellationRequested) chat.NoteMissedLiveSend(target.Route.NodeId);
                                logger.LogDebug("Immediate delivery deferred for peer {Node}: {Type}", target.Route.NodeId, ex.GetType().Name);
                            }
                        }).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { /* Fast budget expired; outbox still owns retries. */ }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    { logger.LogWarning("Immediate delivery deferred to durable outbox: {Type}", ex.GetType().Name); }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }
}
