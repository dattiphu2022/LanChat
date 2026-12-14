using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json;
using LanChat.Application;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LanChat.Infrastructure;

// Presence is not replication or leader election. Probe only stored peer endpoints;
// never sweep the subnet here, and never accept a UDP sighting as proof of liveness.
internal sealed class PeerPresenceBackgroundService(ChatStore store, PeerTransport transport,
    NodeOptions options, ILogger<PeerPresenceBackgroundService> logger) : BackgroundService
{
    private static readonly TimeSpan RefreshWhenQuiet = TimeSpan.FromSeconds(7);
    private static readonly TimeSpan RetryOnline = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RefreshDirectory = TimeSpan.FromSeconds(15);

    private sealed class PeerPoll
    {
        public long LastAttempt;
        public int Failures;
        public bool Started;
        public Task<bool>? Pending;
        public bool WasOffline;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var polls = new Dictionary<Guid, PeerPoll>();
        var endpoints = Array.Empty<PeerEndpoint>();
        var lastDirectory = Stopwatch.GetTimestamp();
        var revision = -1L;
        NodeInfoDto? self = null;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    store.ReportExpiredPresence();
                    foreach (var poll in polls.Values)
                    {
                        if (poll.Pending is not { IsCompleted: true } completed) continue;
                        poll.Pending = null;
                        poll.Failures = await completed.ConfigureAwait(false) ? 0 : Math.Min(3, poll.Failures + 1);
                    }

                    var currentRevision = store.PresenceRevision;
                    var refreshDue = FrameworkIO.Elapsed(lastDirectory) >= RefreshDirectory;
                    if (self is null || refreshDue) self = await store.GetNodeInfoAsync(stoppingToken).ConfigureAwait(false);
                    if (revision != currentRevision || refreshDue)
                    {
                        endpoints = await store.GetPeerEndpointsAsync(stoppingToken).ConfigureAwait(false);
                        foreach (var endpoint in endpoints)
                            if (!polls.ContainsKey(endpoint.NodeId)) polls.Add(endpoint.NodeId, new());
                        var keys = new HashSet<Guid>(endpoints.Select(p => p.NodeId));
                        foreach (var removed in polls.Where(x => !keys.Contains(x.Key) && x.Value.Pending is null).Select(x => x.Key).ToArray())
                            polls.Remove(removed);
                        revision = currentRevision;
                        lastDirectory = Stopwatch.GetTimestamp();
                    }

                    var limit = options.ResourceSaving.Enabled ? 4 : 8;
                    var slots = limit - polls.Values.Count(p => p.Pending is not null);
                    // Historical peers can be slow or absent. Reserve capacity for peers that are still online.
                    var offlineSlots = limit / 2 - polls.Values.Count(p => p.WasOffline && p.Pending is not null);
                    if (slots > 0)
                    {
                        var candidates = endpoints.Select(endpoint => (Endpoint: endpoint, Poll: polls[endpoint.NodeId], Age: store.PeerContactAge(endpoint.NodeId)))
                            .Where(x => x.Poll.Pending is null && x.Age >= RefreshWhenQuiet)
                            .OrderBy(x => x.Age > ChatStore.PeerPresenceWindow).ThenBy(x => x.Poll.LastAttempt);
                        foreach (var candidate in candidates)
                        {
                            var offline = candidate.Age > ChatStore.PeerPresenceWindow;
                            var poll = candidate.Poll;
                            var interval = offline ? TimeSpan.FromSeconds(3 * (1 << poll.Failures)) : RetryOnline;
                            if ((offline && offlineSlots <= 0) || (poll.Started && FrameworkIO.Elapsed(poll.LastAttempt) < interval)) continue;
                            poll.LastAttempt = Stopwatch.GetTimestamp();
                            poll.Started = true;
                            poll.WasOffline = offline;
                            poll.Pending = ProbeAsync(candidate.Endpoint, self, stoppingToken);
                            if (offline) offlineSlots--;
                            if (--slots == 0) break;
                        }
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception ex) { logger.LogWarning("Peer presence sweep failed: {ErrorType}", ex.GetType().Name); }
                await Task.Delay(750, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally { await Task.WhenAll(polls.Values.Select(p => p.Pending).OfType<Task<bool>>()).ConfigureAwait(false); }
    }

    private async Task<bool> ProbeAsync(PeerEndpoint endpoint, NodeInfoDto self, CancellationToken ct)
    {
        try { return await transport.ProbeKnownPeerAsync(endpoint, self, ct).ConfigureAwait(false); }
        catch (Exception) when (ct.IsCancellationRequested) { return false; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or SocketException or AuthenticationException or
            OperationCanceledException or ObjectDisposedException or JsonException or FormatException or ArgumentException)
        { return false; }
        catch (Exception ex) { logger.LogWarning("Peer presence check failed: {ErrorType}", ex.GetType().Name); return false; }
    }
}
