using System.Diagnostics;
using LanChat.Application;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LanChat.Infrastructure;

public sealed class AttachmentDownloadBackgroundService(IDistributedStore store, ChatStore chat,
    PeerFileTransferService files, NodeOptions options, ILogger<AttachmentDownloadBackgroundService> logger) : BackgroundService
{
    private static readonly TimeSpan ScanFailureDelay = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PreparedFileRecheck = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var queue = new AutomaticAttachmentQueue();
        var active = new Dictionary<Guid, AutomaticAttachmentAttempt>();
        long revision = -1;
        // Use elapsed time for scheduling: correcting the Windows clock must not stall a queue.
        var clock = Stopwatch.StartNew();
        var epoch = DateTimeOffset.UtcNow;
        DateTimeOffset Now() => epoch + clock.Elapsed;
        int returned = 0;
        void OnPeerReturned(Guid _) => Interlocked.Exchange(ref returned, 1);
        var nextScan = DateTimeOffset.MinValue;

        chat.VerifiedPeerReturned += OnPeerReturned;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                foreach (var download in active.Where(item => item.Value.Task.IsCompleted).ToArray())
                {
                    var attempt = download.Value;
                    try
                    {
                        var succeeded = await attempt.Task.ConfigureAwait(false);
                        if (!attempt.IsCancellationRequested)
                        {
                            if (succeeded) queue.Remove(download.Key);
                            else queue.DeferAfterFailure(download.Key, Now());
                        }
                    }
                    finally
                    {
                        active.Remove(download.Key);
                        attempt.Dispose();
                        queue.SlotReleased();
                    }
                }

                var currentRevision = chat.Revision;
                if (Interlocked.Exchange(ref returned, 0) != 0)
                    queue.OnVerifiedPeerReturned(Now());

                if (revision != currentRevision || Now() >= nextScan)
                {
                    try
                    {
                        // Only re-query when content changes or the scheduled scan is due.
                        var attachments = await store.GetAttachmentsAsync(ct: stoppingToken).ConfigureAwait(false);
                        // Recall/delete can remove a file while its automatic download
                        // is in flight. Stop only this background subscription, not a
                        // user's joined Open/Save, and wait for it to drain before reuse.
                        AutomaticAttachmentAttempt.CancelMissing(active, attachments);
                        queue.Refresh(attachments.Where(NeedsPreparation));

                        revision = currentRevision;
                        nextScan = Now() + PreparedFileRecheck;
                    }
                    catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                    {
                        logger.LogWarning(ex, "Could not refresh automatic attachment downloads");
                        await Task.Delay(ScanFailureDelay, stoppingToken).ConfigureAwait(false);
                        continue;
                    }
                }

                while (active.Count < (options.ResourceSaving.Enabled ? 1 : 2) &&
                    queue.Next(Now(), active.ContainsKey) is { } file)
                    active.Add(file.Id, new AutomaticAttachmentAttempt(stoppingToken, token => PrepareAsync(file, token)));

                // This loop only checks in-memory state between scheduled scans.
                await Task.Delay(options.ResourceSaving.Enabled ? 1000 : 250, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally
        {
            chat.VerifiedPeerReturned -= OnPeerReturned;
            try { await Task.WhenAll(active.Values.Select(item => item.Task)).ConfigureAwait(false); }
            finally { foreach (var item in active.Values) item.Dispose(); }
        }
    }

    // The store validates published records. A legacy/damaged row or an unsupported
    // folder manifest must not take a worker slot forever. Re-evaluate the metadata
    // on the next catalog refresh, so a corrected row is immediately eligible again.
    internal static bool SupportsAutomaticPreparation(AttachmentDto file)
    {
        if (file.Id == Guid.Empty || file.FileSize is < 0 or > PeerFileTransferService.MaxFileSize ||
            file.Sha256 is not { Length: 64 } || !file.Sha256.All(Uri.IsHexDigit) || file.FileName is null)
            return false;
        if (file.MimeType != FolderAttachment.MimeType) return true;
        if (file.FileSize is < 1 or > PeerFileTransferService.MaxManifestBytes) return false;
        try { PeerFileTransferService.ValidateFolderSegment(file.FileName); return true; }
        catch (InvalidDataException) { return false; }
    }

    private bool NeedsPreparation(AttachmentDto file)
    {
        if (!SupportsAutomaticPreparation(file)) return false;
        try { return !files.IsPrepared(file); }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or NotSupportedException)
        {
            // IsPrepared already isolates I/O errors. A malformed local location is
            // repairable: skip this row for this scan only, and keep processing others.
            logger.LogDebug("Local attachment metadata unavailable for {Attachment}: {Type}", file.Id, ex.GetType().Name);
            return false;
        }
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

internal sealed class AutomaticAttachmentAttempt : IDisposable
{
    private readonly CancellationTokenSource _lifetime;

    internal AutomaticAttachmentAttempt(CancellationToken stoppingToken, Func<CancellationToken, Task<bool>> start)
    {
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        try { Task = start(_lifetime.Token); }
        catch { _lifetime.Dispose(); throw; }
    }

    internal Task<bool> Task { get; }
    internal bool IsCancellationRequested => _lifetime.IsCancellationRequested;

    internal static void CancelMissing(IReadOnlyDictionary<Guid, AutomaticAttachmentAttempt> active, IEnumerable<AttachmentDto> visible)
    {
        if (active.Count == 0) return;
        // Scan membership against only the active slots, not the whole history size.
        var absent = new HashSet<Guid>(active.Keys);
        foreach (var file in visible)
            if (absent.Remove(file.Id) && absent.Count == 0) break;
        foreach (var id in absent)
        {
            var attempt = active[id];
            if (!attempt.IsCancellationRequested && !attempt.Task.IsCompleted) attempt._lifetime.Cancel();
        }
    }

    public void Dispose() => _lifetime.Dispose();
}

internal sealed class AutomaticAttachmentQueue
{
    private sealed class Entry
    {
        internal AttachmentDto File;
        internal bool Fresh;
        internal readonly LinkedListNode<Entry> ReadyNode;
        internal DateTimeOffset NotBefore;
        internal long Turn;
        internal int FailureStep;

        internal Entry(AttachmentDto file, bool fresh, long turn)
        {
            File = file; Fresh = fresh; Turn = turn;
            ReadyNode = new(this);
        }
    }

    private readonly Dictionary<Guid, Entry> _pending = new();
    private readonly LinkedList<Entry> _fresh = new(), _backlog = new();
    // Keys are changed only while the entry is outside this index.
    private readonly SortedSet<Entry> _delayed = new(Comparer<Entry>.Create((a, b) =>
    {
        int byTime = a.NotBefore.CompareTo(b.NotBefore);
        return byTime != 0 ? byTime : a.Turn.CompareTo(b.Turn);
    }));
    private bool _initialized, _preferFresh = true;
    private long _turn;
    private DateTimeOffset _idleUntil, _nextEarlyProbe;

    internal void Refresh(IEnumerable<AttachmentDto> visibleUnprepared)
    {
        var seen = new HashSet<Guid>();
        foreach (var file in visibleUnprepared)
        {
            seen.Add(file.Id);
            if (_pending.TryGetValue(file.Id, out var current)) current.File = file;
            else
            {
                var entry = new Entry(file, _initialized, ++_turn);
                _pending.Add(file.Id, entry);
                MakeReady(entry);
            }
        }
        foreach (var id in _pending.Keys.Where(id => !seen.Contains(id)).ToArray()) Remove(id);
        _initialized = true;
    }

    private void Detach(Entry entry)
    {
        if (entry.ReadyNode.List is { } lane) lane.Remove(entry.ReadyNode);
        else _delayed.Remove(entry);
    }
    private void MakeReady(Entry entry)
    {
        (entry.Fresh ? _fresh : _backlog).AddLast(entry.ReadyNode);
        _idleUntil = default;
    }
    // A canceled operation can belong to an old visibility generation. Free the
    // scheduling hint without removing or penalizing a newly reappeared row.
    internal void SlotReleased() => _idleUntil = default;

    internal void Remove(Guid id)
    {
        if (!_pending.TryGetValue(id, out var entry)) return;
        Detach(entry);
        _pending.Remove(id);
        _idleUntil = default;
    }

    internal void DeferAfterFailure(Guid id, DateTimeOffset now)
    {
        if (!_pending.TryGetValue(id, out var entry)) return;
        // Per file, not per peer: all healthy replicas are still tried by a real download.
        // 10, 20, 40, 80, then 120 seconds while failing. No terminal failure state.
        int seconds = Math.Min(120, 10 << entry.FailureStep);
        entry.FailureStep = Math.Min(4, entry.FailureStep + 1);
        Defer(id, now.AddSeconds(seconds));
    }
    internal void Defer(Guid id, DateTimeOffset until)
    {
        if (!_pending.TryGetValue(id, out var entry)) return;
        Detach(entry);
        entry.NotBefore = until;
        _delayed.Add(entry);
        _idleUntil = default;
    }
    internal void OnVerifiedPeerReturned(DateTimeOffset now)
    {
        // A peer may hold any replicated blob, but a presence signal proves no particular
        // file is available. Release at most one early probe per 30 s across all peers.
        if (now < _nextEarlyProbe || _delayed.Count == 0) return;
        var probe = _delayed.Min!;
        if (probe.NotBefore <= now) return;
        _nextEarlyProbe = now.AddSeconds(30);
        _delayed.Remove(probe);
        MakeReady(probe);
    }

    // Compatibility with the original internal scheduler entry point. A wake is now bounded.
    internal void ResetRetryDelays() => OnVerifiedPeerReturned(DateTimeOffset.UtcNow);

    private static Entry? FirstAvailable(LinkedList<Entry> lane, Func<Guid, bool> isActive)
    {
        for (var node = lane.First; node is not null; node = node.Next)
            if (!isActive(node.Value.File.Id)) return node.Value;
        return null;
    }

    // Choose only at slot boundaries. Ready work is kept in two FIFO lanes; a selection
    // inspects at most the active entries (1/2) and the heads, not the entire history.
    internal AttachmentDto? Next(DateTimeOffset now, Func<Guid, bool> isActive)
    {
        if (now < _idleUntil) return null;
        while (_delayed.Count != 0 && _delayed.Min is { } due && due.NotBefore <= now)
        {
            _delayed.Remove(due);
            MakeReady(due);
        }
        var fresh = FirstAvailable(_fresh, isActive);
        var backlog = FirstAvailable(_backlog, isActive);
        var choice = _preferFresh ? fresh ?? backlog : backlog ?? fresh;
        if (choice is null)
        {
            _idleUntil = _delayed.Count == 0 ? DateTimeOffset.MaxValue : _delayed.Min!.NotBefore;
            return null;
        }
        if (fresh is not null && backlog is not null) _preferFresh = !_preferFresh;
        Detach(choice);
        choice.Turn = ++_turn;
        choice.Fresh = false;
        MakeReady(choice);
        return choice.File;
    }
}
