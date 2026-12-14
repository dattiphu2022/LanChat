using LanChat.Application;
using LanChat.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LanChat.Tests;

public sealed class BlobPublicationTests
{
    [Fact]
    public async Task IdenticalImportKeepsExistingImmutableBlobAndRepairsOnlyCorruptCopy()
    {
        await using var node = new TestNode(Guid.NewGuid(), FrameworkIO.RandomBytes(32));
        await node.InitializeAsync();
        var files = node.Host.Services.GetRequiredService<IFileTransferService>();
        var original = FrameworkIO.RandomBytes(35_943);
        var source = Path.Combine(node.Options.DataDirectory, "synthetic.gif");
        await FrameworkIO.WriteBytesAsync(source, original);
        var first = await files.ImportLocalAsync(source);
        var path = Assert.IsType<string>(await files.GetLocalPathAsync(first.Sha256));

        File.SetLastWriteTimeUtc(path, new DateTime(2004, 10, 1, 0, 0, 0, DateTimeKind.Utc));
        var stamp = File.GetLastWriteTimeUtc(path);
        var second = await files.ImportLocalAsync(source);
        Assert.Equal(first.Sha256, second.Sha256);
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(path));
        Assert.Equal(original, File.ReadAllBytes(path));

        await FrameworkIO.WriteBytesAsync(path, new byte[original.Length]);
        var repaired = await files.ImportLocalAsync(source);
        Assert.Equal(first.Sha256, repaired.Sha256);
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(node.Options.DataDirectory, "Attachments"), "*.part",
            SearchOption.AllDirectories));
    }

    [Fact]
    public async Task SameBlobDownloadsSerializeWithCancellableWaitersWhileOtherHashCanProceed()
    {
        await using var node = new TestNode(Guid.NewGuid(), FrameworkIO.RandomBytes(32));
        await node.InitializeAsync();
        var files = node.Host.Services.GetRequiredService<IFileTransferService>();
        var firstPath = Path.Combine(node.Options.DataDirectory, "first.bin");
        var secondPath = Path.Combine(node.Options.DataDirectory, "second.bin");
        await FrameworkIO.WriteBytesAsync(firstPath, [1, 2, 3]);
        await FrameworkIO.WriteBytesAsync(secondPath, [1, 2, 4]);
        var first = await files.ImportLocalAsync(firstPath);
        var second = await files.ImportLocalAsync(secondPath);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var winner = Task.Run(() => files.DownloadAsync(first, new InlineProgress(update =>
        {
            if (update.Phase != AttachmentPhase.Verifying) return;
            entered.TrySetResult(true);
            release.Wait(deadline.Token);
        }), deadline.Token), deadline.Token);
        try
        {
            Assert.Same(entered.Task, await Task.WhenAny(entered.Task, winner, Task.Delay(5000, deadline.Token)));
            using var cancelWaiter = new CancellationTokenSource();
            var progress = 0;
            var follower = files.DownloadAsync(first with { Id = Guid.NewGuid(), Sha256 = first.Sha256.ToUpperInvariant() },
                new InlineProgress(_ => Interlocked.Increment(ref progress)), cancelWaiter.Token);
            var independent = files.DownloadAsync(second, ct: deadline.Token);
            Assert.Same(independent, await Task.WhenAny(independent, Task.Delay(5000, deadline.Token)));
            Assert.Equal(new byte[] { 1, 2, 4 }, File.ReadAllBytes(await independent));
            Assert.False(follower.IsCompleted);
            cancelWaiter.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => follower);
            Assert.Equal(0, Volatile.Read(ref progress));
        }
        finally { release.Set(); }
        var path = await winner;
        Assert.Equal(path, await files.DownloadAsync(first, ct: deadline.Token));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(path));
    }

    private sealed class InlineProgress(Action<FileProgress> report) : IProgress<FileProgress>
    {
        public void Report(FileProgress value) => report(value);
    }
}
