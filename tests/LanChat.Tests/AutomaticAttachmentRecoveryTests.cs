using LanChat.Application;
using LanChat.Infrastructure;
using Xunit;

namespace LanChat.Tests;

public sealed class AutomaticAttachmentRecoveryTests
{
    private static readonly DateTimeOffset Epoch = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static AttachmentDto Item(int number)
    {
        var id = new Guid(number + 1, 0, 0, new byte[8]);
        return new(id, Guid.Empty, "file-" + number, "application/octet-stream", 1, "", "");
    }

    [Fact]
    public void OnlyStructurallyUnusableMetadataIsFilteredAndCorrectionIsReevaluated()
    {
        var valid = Item(0) with { FileSize = 0, Sha256 = new string('A', 64) };
        var folder = valid with { MimeType = FolderAttachment.MimeType, FileSize = 1 };
        var rejects = new[]
        {
            valid with { Id = Guid.Empty }, valid with { FileSize = -1 },
            valid with { FileSize = PeerFileTransferService.MaxFileSize + 1 },
            valid with { Sha256 = "bad" }, valid with { Sha256 = new string('x', 64) },
            folder with { FileSize = 0 }, folder with { FileSize = PeerFileTransferService.MaxManifestBytes + 1 },
            folder with { FileName = "CON" }, folder with { FileName = "../a" }
        };
        foreach (var row in rejects) Assert.False(AttachmentDownloadBackgroundService.SupportsAutomaticPreparation(row));
        // The same ID is eligible immediately after correction; no persistent failure flag.
        Assert.True(AttachmentDownloadBackgroundService.SupportsAutomaticPreparation(valid));
        Assert.True(AttachmentDownloadBackgroundService.SupportsAutomaticPreparation(valid with { FileSize = PeerFileTransferService.MaxFileSize }));
        Assert.True(AttachmentDownloadBackgroundService.SupportsAutomaticPreparation(folder));
        Assert.True(AttachmentDownloadBackgroundService.SupportsAutomaticPreparation(folder with { FileSize = PeerFileTransferService.MaxManifestBytes }));
    }

    [Fact]
    public void RepeatedFailureBacksOffPerFileCapsAndRecoversWithoutPeerEvents()
    {
        var q = new AutomaticAttachmentQueue();
        var a = Item(0); var b = Item(1);
        var now = Epoch;
        q.Refresh([a]);
        foreach (int seconds in new[] { 10, 20, 40, 80, 120, 120, 120, 120 })
        {
            Assert.Equal(a, q.Next(now, _ => false));
            q.DeferAfterFailure(a.Id, now);
            // Refresh, even with duplicate rows, cannot reset that file's timer.
            q.Refresh([a, a, b]);
            Assert.Equal(b, q.Next(now, _ => false));
            q.Remove(b.Id);
            now = now.AddSeconds(seconds);
            Assert.Null(q.Next(now.AddTicks(-1), _ => false));
        }
        Assert.Equal(a, q.Next(now, _ => false));
        q.Remove(a.Id);
        Assert.Null(q.Next(now.AddDays(100), _ => false));
    }

    [Fact]
    public void VerifiedReconnectsReleaseAtMostOneDelayedFilePerThirtySeconds()
    {
        var q = new AutomaticAttachmentQueue();
        var batch = Enumerable.Range(0, 1024).Select(Item).ToArray();
        q.Refresh(batch);
        foreach (var item in batch) q.Defer(item.Id, Epoch.AddMinutes(2));
        var early = new HashSet<Guid>();
        for (int sec = 0; sec < 120; sec++)
        {
            var t = Epoch.AddSeconds(sec);
            // Arbitrarily many verified peer returns in one worker tick are just one hint.
            for (int peer = 0; peer < 20; peer++) q.OnVerifiedPeerReturned(t);
            var file = q.Next(t, _ => false);
            if (sec % 30 == 0)
            {
                Assert.NotNull(file);
                Assert.True(early.Add(file!.Id));
                q.Remove(file.Id);
            }
            else Assert.Null(file);
            Assert.Null(q.Next(t, _ => false));
        }
        Assert.Equal(4, early.Count);
        while (q.Next(Epoch.AddMinutes(2), _ => false) is { } due)
        {
            Assert.True(early.Add(due.Id)); q.Remove(due.Id);
        }
        Assert.Equal(batch.Length, early.Count);
    }

    [Fact]
    public void RemovedDeferredAndReadyRowsReleaseTheirHistoryOnReappearance()
    {
        var q = new AutomaticAttachmentQueue();
        var old = Item(0); var recalled = Item(1);
        q.Refresh([old, recalled]);
        for (int i = 0; i < 100; i++) q.DeferAfterFailure(old.Id, Epoch);
        q.Refresh([]);
        // A late failed completion for a recalled row must not revive its queue entry.
        q.DeferAfterFailure(old.Id, Epoch);
        q.OnVerifiedPeerReturned(Epoch);
        Assert.Null(q.Next(Epoch.AddDays(7), _ => false));
        q.Refresh([old]);
        Assert.Equal(old, q.Next(Epoch, _ => false));
        q.DeferAfterFailure(old.Id, Epoch);
        Assert.Null(q.Next(Epoch.AddSeconds(9), _ => false));
        Assert.Equal(old, q.Next(Epoch.AddSeconds(10), _ => false));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void LargeReadyBacklogIsVisitedOnceWithNoDuplicateStarts(int limit)
    {
        const int count = 10000;
        var q = new AutomaticAttachmentQueue();
        var batch = Enumerable.Range(0, count).Select(Item).ToArray();
        q.Refresh(batch.Concat(batch));
        var started = new HashSet<Guid>();
        var active = new Queue<Guid>();
        int checks = 0;
        bool IsActive(Guid id) { checks++; return active.Contains(id); }
        while (started.Count < count)
        {
            while (active.Count < limit && q.Next(Epoch, IsActive) is { } next)
            {
                Assert.True(started.Add(next.Id));
                active.Enqueue(next.Id);
            }
            Assert.InRange(active.Count, 1, limit);
            q.Remove(active.Dequeue());
        }
        foreach (var id in active) q.Remove(id);
        Assert.Null(q.Next(Epoch, IsActive));
        Assert.InRange(checks, count, count * (limit + 1));
    }

    [Fact]
    public void HourOfFailuresAndFlappingRemainsBoundedAndEveryFileBecomesReady()
    {
        var q = new AutomaticAttachmentQueue();
        var batch = Enumerable.Range(0, 64).Select(Item).ToArray();
        q.Refresh(batch);
        var attempts = batch.ToDictionary(f => f.Id, _ => 0);
        for (int sec = 0; sec < 3600; sec++)
        {
            var t = Epoch.AddSeconds(sec);
            q.OnVerifiedPeerReturned(t);
            if (sec % 3 == 0) q.Refresh(batch);
            while (q.Next(t, _ => false) is { } file)
            { attempts[file.Id]++; q.DeferAfterFailure(file.Id, t); }
        }
        Assert.All(attempts.Values, n => Assert.InRange(n, 32, 40));
        Assert.InRange(attempts.Values.Sum(), 2048, 2304);
        var successful = new HashSet<Guid>();
        while (q.Next(Epoch.AddSeconds(3720), _ => false) is { } recovered)
        { Assert.True(successful.Add(recovered.Id)); q.Remove(recovered.Id); }
        Assert.Equal(batch.Length, successful.Count);
    }

    [Fact]
    public async Task RecalledActiveAttachmentCancelsOnlyItsBackgroundAttemptAndAllowsReappearance()
    {
        using var shutdown = new CancellationTokenSource();
        using var manual = new CancellationTokenSource();
        var recalled = Item(0); var retained = Item(1);
        async Task<bool> Work(CancellationToken ct)
        {
            try { await Task.Delay(Timeout.Infinite, ct); return true; }
            catch (OperationCanceledException) { return false; }
        }
        using var first = new AutomaticAttachmentAttempt(shutdown.Token, Work);
        using var second = new AutomaticAttachmentAttempt(shutdown.Token, Work);
        var active = new Dictionary<Guid, AutomaticAttachmentAttempt> { [recalled.Id] = first, [retained.Id] = second };
        var q = new AutomaticAttachmentQueue();
        q.Refresh([recalled, retained]);

        AutomaticAttachmentAttempt.CancelMissing(active, [retained]);
        q.Refresh([retained]);
        Assert.True(first.IsCancellationRequested);
        Assert.False(second.IsCancellationRequested);
        Assert.False(manual.IsCancellationRequested);
        Assert.False(await first.Task);
        Assert.False(second.Task.IsCompleted);
        // The row returns while its earlier canceled attempt is draining; the
        // scheduler must retain it rather than applying old failure backoff.
        q.Refresh([recalled, retained]);
        Assert.Null(q.Next(Epoch, active.ContainsKey));
        active.Remove(recalled.Id);
        q.SlotReleased();
        Assert.Equal(recalled, q.Next(Epoch, active.ContainsKey));
        shutdown.Cancel();
        Assert.False(await second.Task);
    }
  }
