using System.Diagnostics;

namespace LanChat.Infrastructure;

internal sealed class PeerPresenceState
{
    internal readonly record struct Sample(long Timestamp, long UtcTicks, bool ReportedOnline);
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Sample> _known = new();
    // Injectable independently for deterministic expiry/clock-correction tests.
    internal Func<long> Timestamp { get; set; } = Stopwatch.GetTimestamp;
    internal Func<long> UtcTicks { get; set; } = () => DateTime.UtcNow.Ticks;

    internal static TimeSpan Age(long timestamp, long now) =>
        TimeSpan.FromSeconds(Math.Max(0, now - timestamp) / (double)Stopwatch.Frequency);

    internal Sample? Read(Guid node)
    {
        lock (_gate) return _known.TryGetValue(node, out var sample) ? sample : null;
    }

    internal bool Record(Guid node) => Record(node, out _);

    internal bool Record(Guid node, out bool known)
    {
        lock (_gate)
        {
            var now = Timestamp();
            known = _known.TryGetValue(node, out var previous);
            var changed = !known || !previous.ReportedOnline ||
                Age(previous.Timestamp, now) > ChatStore.PeerPresenceWindow;
            _known[node] = new(now, UtcTicks(), true);
            return changed;
        }
    }

    internal Guid[] Active()
    {
        lock (_gate)
        {
            var now = Timestamp();
            return _known.Where(x => Age(x.Value.Timestamp, now) <= ChatStore.PeerPresenceWindow).Select(x => x.Key).ToArray();
        }
    }

    internal bool ReportExpired()
    {
        lock (_gate)
        {
            var now = Timestamp();
            var expired = _known.Where(x => x.Value.ReportedOnline && Age(x.Value.Timestamp, now) > ChatStore.PeerPresenceWindow)
                .Select(x => x.Key).ToArray();
            foreach (var node in expired) _known[node] = _known[node] with { ReportedOnline = false };
            return expired.Length != 0;
        }
    }
}
