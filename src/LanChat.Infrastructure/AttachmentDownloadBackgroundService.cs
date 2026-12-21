
using LanChat.Application;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LanChat.Infrastructure;

public sealed class AttachmentDownloadBackgroundService(IDistributedStore store, ChatStore chat,
    PeerFileTransferService files, NodeOptions options, ILogger<AttachmentDownloadBackgroundService> logger) : BackgroundService
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PreparedFileRecheck = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var queue = new AutomaticAttachmentQueue();
        var active = new Dictionary<Guid, Task<bool>>();
        long revision = -1;
        long presenceRevision = -1;
        var nextScan = DateTimeOffset.MinValue;

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                foreach (var download in active.Where(item => item.Value.IsCompleted).ToArray())
                {
                    if (await download.Value.ConfigureAwait(false)) queue.Remove(download.Key);
                    else queue.Defer(download.Key, DateTimeOffset.UtcNow + RetryDelay);
                    active.Remove(download.Key);
                }

                var currentRevision = chat.Revision;
                var currentPresence = chat.PresenceRevision;
                if (presenceRevision != currentPresence)
                {
                    queue.ResetRetryDelays();
                    presenceRevision = currentPresence;
                }

                if (revision != currentRevision || DateTimeOffset.UtcNow >= nextScan)
                {
                    try
                    {
                        // Only re-query when content changes or the scheduled scan is due.
                        var attachments = await store.GetAttachmentsAsync(ct: stoppingToken).ConfigureAwait(false);
                        queue.Refresh(attachments.Where(file => !files.IsPrepared(file)));

                        revision = currentRevision;
                        nextScan = DateTimeOffset.UtcNow + PreparedFileRecheck;
                    }
                    catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                    {
                        logger.LogWarning(ex, "Could not refresh automatic attachment downloads");
                        await Task.Delay(RetryDelay, stoppingToken).ConfigureAwait(false);
                        continue;
                    }
                }

                while (active.Count < (options.ResourceSaving.Enabled ? 1 : 2) &&
                    queue.Next(DateTimeOffset.UtcNow, active.ContainsKey) is { } file)
                    active.Add(file.Id, PrepareAsync(file, stoppingToken));

                // This loop only checks in-memory state between scheduled scans.
                await Task.Delay(options.ResourceSaving.Enabled ? 1000 : 250, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally { await Task.WhenAll(active.Values).ConfigureAwait(false); }
    }

    private async Task<bool> PrepareAsync(AttachmentDto file, CancellationToken ct)
    {
        try
        {
            // PrepareOpenAsync cũng download mọi folder entry và công bố bản sao đặt tên đầy đủ nguyên tử.
            await files.PrepareOpenAsync(file, ct: ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return false; }
        catch (Exception ex)
        {
            logger.LogDebug("Automatic attachment download deferred for {Attachment}: {Type}", file.Id, ex.GetType().Name);
            return false;
        }
    }
}

internal sealed class AutomaticAttachmentQueue
{
    private sealed class Entry(AttachmentDto file, long turn, bool fresh)
    {
        public AttachmentDto File = file;
        public long Turn = turn;
        public bool Fresh = fresh;
        public DateTimeOffset NotBefore;
    }

    private readonly Dictionary<Guid, Entry> _pending = new();
    private bool _initialized, _preferFresh = true;
    private long _turn;
    private DateTimeOffset _idleUntil;

    internal void Refresh(IEnumerable<AttachmentDto> visibleUnprepared)
    {
        _idleUntil = default;
        var seen = new HashSet<Guid>();
        foreach (var file in visibleUnprepared)
        {
            seen.Add(file.Id);
            if (_pending.TryGetValue(file.Id, out var current)) current.File = file;
            else _pending.Add(file.Id, new Entry(file, ++_turn, _initialized));
        }
        foreach (var id in _pending.Keys.Where(id => !seen.Contains(id)).ToArray()) _pending.Remove(id);
        _initialized = true;
    }

    internal void Remove(Guid id)
    {
        _pending.Remove(id);
        _idleUntil = default;
    }
    internal void Defer(Guid id, DateTimeOffset until)
    {
        if (_pending.TryGetValue(id, out var entry)) entry.NotBefore = until;
        _idleUntil = default;
    }
    internal void ResetRetryDelays()
    {
        foreach (var entry in _pending.Values) entry.NotBefore = default;
        _idleUntil = default;
    }

    // Only choose at slot boundaries: preserve in-flight downloads and their joined open/save callers.
    // Alternate newly observed and older work. Within each lane, every attempt moves to the tail.
    internal AttachmentDto? Next(DateTimeOffset now, Func<Guid, bool> isActive)
    {
        // Completions, arrivals and presence changes invalidate this hint. A queue full of
        // delayed retries must not be scanned on every 250 ms poll.
        if (now < _idleUntil) return null;
        var earliest = DateTimeOffset.MaxValue;
        Entry? fresh = null, backlog = null;
        foreach (var entry in _pending.Values)
        {
            if (entry.NotBefore > now)
            {
                if (entry.NotBefore < earliest) earliest = entry.NotBefore;
                continue;
            }
            if (isActive(entry.File.Id)) continue;
            if (entry.Fresh) { if (fresh is null || entry.Turn < fresh.Turn) fresh = entry; }
            else if (backlog is null || entry.Turn < backlog.Turn) backlog = entry;
        }
        var choice = _preferFresh ? fresh ?? backlog : backlog ?? fresh;
        if (choice is null) { _idleUntil = earliest; return null; }
        if (fresh is not null && backlog is not null) _preferFresh = !_preferFresh;
        choice.Turn = ++_turn;
        choice.Fresh = false;
        return choice.File;
    }
}
