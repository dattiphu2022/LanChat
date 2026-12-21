using LanChat.Application;
using LanChat.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LanChat.Tests;

public sealed class AttachmentLatencyTests
{
    private static AttachmentDto FileItem(string name) => new(Guid.NewGuid(), Guid.NewGuid(), name, "text/plain", 1, "", "");

    [Fact]
    public void NewlyObservedFilesShareFreedSlotsWithOldAndOfflineFiles()
    {
        var queue = new AutomaticAttachmentQueue();
        var now = DateTimeOffset.UtcNow;
        var old = Enumerable.Range(0, 6).Select(i => FileItem("old-" + i)).ToArray();
        var fresh = Enumerable.Range(0, 3).Select(i => FileItem("new-" + i)).ToArray();
        var active = new HashSet<Guid>();

        queue.Refresh(old);
        Assert.Equal(old[0], queue.Next(now, active.Contains));
        active.Add(old[0].Id); // Still in progress; never interrupt it.
        queue.Defer(old[1].Id, now.AddSeconds(10));
        queue.Refresh(old.Concat(fresh));
        var expected = new[] { fresh[0], old[2], fresh[1], old[3], fresh[2], old[4] };
        foreach (var item in expected)
        {
            var selected = queue.Next(now, active.Contains);
            Assert.Equal(item, selected);
            queue.Remove(selected!.Id);
        }
        Assert.Equal(old[5], queue.Next(now, active.Contains));
        queue.Remove(old[5].Id);
        Assert.Null(queue.Next(now, active.Contains));
        Assert.Equal(old[1], queue.Next(now.AddSeconds(10), active.Contains));
    }

    [Fact]
    public void FreshFilesRemovedFromViewAreNotStartedAndReturnedPeersCanRetry()
    {
        var queue = new AutomaticAttachmentQueue();
        var due = DateTimeOffset.UtcNow;
        var retry = FileItem("retry"); var recalled = FileItem("recalled");
        queue.Refresh(new[] { retry });
        Assert.Equal(retry, queue.Next(due, _ => false));
        queue.Defer(retry.Id, due.AddHours(1));
        queue.Refresh(new[] { retry, recalled });
        queue.Refresh(new[] { retry });
        Assert.Null(queue.Next(due, _ => false));
        queue.ResetRetryDelays();
        Assert.Equal(retry, queue.Next(due, _ => false));
    }

    [Fact]
    public void BlockedQueueSleepsUntilEarliestRetryOrNewVisibleFile()
    {
        var queue = new AutomaticAttachmentQueue();
        var now = DateTimeOffset.UtcNow;
        var active = FileItem("active"); var retry = FileItem("delayed");
        queue.Refresh(new[] { active, retry });
        queue.Defer(retry.Id, now.AddSeconds(10));
        Assert.Null(queue.Next(now, id => id == active.Id));
        // No re-scan of the active row while nothing could be selected.
        Assert.Null(queue.Next(now.AddSeconds(5), _ => throw new InvalidOperationException()));
        Assert.Equal(retry, queue.Next(now.AddSeconds(10), id => id == active.Id));
        queue.Defer(retry.Id, now.AddMinutes(1));
        Assert.Null(queue.Next(now.AddSeconds(11), id => id == active.Id));
        var fresh = FileItem("fresh");
        queue.Refresh(new[] { active, retry, fresh });
        Assert.Equal(fresh, queue.Next(now.AddSeconds(12), id => id == active.Id));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(131089)]
    public async Task SenderSnapshotKeepsBytesAndHashEvenIfOriginalSubsequentlyChanges(int bytes)
    {
        await using var node = new TestNode(Guid.NewGuid(), FrameworkIO.RandomBytes(32), "A");
        await node.InitializeAsync();
        var service = node.Host.Services.GetRequiredService<PeerFileTransferService>();
        var path = Path.Combine(node.Options.DataDirectory, "sender-payload.bin");
        var original = new byte[bytes];
        new Random(817).NextBytes(original);
        await FrameworkIO.WriteBytesAsync(path, original);
        var meta = await service.ImportLocalAsync(path);
        Assert.Equal(FrameworkIO.Hex(FrameworkIO.Hash(original)).ToLowerInvariant(), meta.Sha256);
        Assert.Equal(bytes, meta.FileSize);
        await FrameworkIO.WriteBytesAsync(path, new byte[] { 4, 2 });
        Assert.Equal(original, await FrameworkIO.ReadBytesAsync(await service.DownloadAsync(meta)));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(node.Options.DataDirectory, "Attachments", ".temp")));
    }
}
