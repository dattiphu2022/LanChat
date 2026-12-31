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

    [Fact]
    public async Task ConcurrentRecoveryOfMissingBlobUsesOneWriterAndHonorsCancelledWaiter()
    {
        await using var node = new TestNode(Guid.NewGuid(), FrameworkIO.RandomBytes(32));
        await node.InitializeAsync();
        var files = (PeerFileTransferService)node.Host.Services.GetRequiredService<IFileTransferService>();
        var original = FrameworkIO.RandomBytes(2_097_153);
        var name = Path.Combine(node.Options.DataDirectory, "recovery-synthetic.bin");
        File.WriteAllBytes(name, original);
        var item = await files.ImportLocalAsync(name);
        var target = Assert.IsType<string>(await files.GetLocalPathAsync(item.Sha256));
        File.Delete(target);
        var attemptCount = 0;
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        files.BlobRecoveryCheckpoint = async ct =>
        {
            Interlocked.Increment(ref attemptCount);
            entered.TrySetResult(true);
            var stopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = ct.Register(() => stopped.TrySetResult(true));
            if (await Task.WhenAny(release.Task, stopped.Task) != release.Task) throw new OperationCanceledException(ct);
            ct.ThrowIfCancellationRequested();
        };
        var leader = files.GetLocalPathAsync(item.Sha256, deadline.Token);
        try
        {
            Assert.Same(entered.Task, await Task.WhenAny(entered.Task, leader, Task.Delay(5000, deadline.Token)));
            using var cancelled = new CancellationTokenSource();
            var cancelledReader = files.GetLocalPathAsync(item.Sha256, cancelled.Token);
            var readers = Enumerable.Range(0, 6).Select(_ => files.GetLocalPathAsync(item.Sha256, deadline.Token)).ToArray();
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledReader);
            Assert.All(readers, reader => Assert.False(reader.IsCompleted));
            Assert.Equal(1, Volatile.Read(ref attemptCount));
            release.TrySetResult(true);
            Assert.Equal(target, await leader);
            Assert.All(await Task.WhenAll(readers), path => Assert.Equal(target, path));
            Assert.Equal(1, Volatile.Read(ref attemptCount));
            Assert.Equal(original, File.ReadAllBytes(target));
            Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(target)!, "*.part"));
        }
        finally { release.TrySetResult(true); files.BlobRecoveryCheckpoint = null; }
    }

    [Fact]
    public async Task OversizedLocalMetadataIsRejectedWithoutOverwritingIt()
    {
        await using var node = new TestNode(Guid.NewGuid(), FrameworkIO.RandomBytes(32));
        await node.InitializeAsync();
        var files = (PeerFileTransferService)node.Host.Services.GetRequiredService<IFileTransferService>();
        var source = Path.Combine(node.Options.DataDirectory, "large-metadata-test.bin");
        File.WriteAllBytes(source, [1, 2, 3]);
        var item = await files.ImportLocalAsync(source);
        var locationPath = Path.Combine(node.Options.DataDirectory, "Attachments", "Locations", item.Id.ToString("N") + ".json");
        Directory.CreateDirectory(Path.GetDirectoryName(locationPath)!);
        var valid = System.Text.Json.JsonSerializer.Serialize(new { Path = source, UserSelected = true, Hash = item.Sha256 });
        var oversized = valid + new string(' ', 1024 * 1024);
        File.WriteAllText(locationPath, oversized);
        await Assert.ThrowsAsync<IOException>(() => files.GetLocalLocationAsync(item));
        Assert.Equal(oversized, File.ReadAllText(locationPath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FolderRestoreRejectsChangedManifestOrChildAfterDownload(bool changeManifest)
    {
        await using var node = new TestNode(Guid.NewGuid(), FrameworkIO.RandomBytes(32));
        await node.InitializeAsync();
        var files = (PeerFileTransferService)node.Host.Services.GetRequiredService<IFileTransferService>();
        var source = Path.Combine(Path.GetDirectoryName(node.Options.DataDirectory)!, Guid.NewGuid().ToString("N"), "SyntheticFolder");
        Directory.CreateDirectory(source);
        try
        {
            var childPath = Path.Combine(source, "inside.txt");
            File.WriteAllText(childPath, "abc");
            var child = await files.ImportLocalAsync(childPath);
            var folder = await files.ImportFolderAsync(source);
            var manifestBlob = Assert.IsType<string>(await files.GetLocalPathAsync(folder.Sha256));
            var childBlob = Assert.IsType<string>(await files.GetLocalPathAsync(child.Sha256));
            var changed = false;
            files.FolderReadCheckpoint = path =>
            {
                if (changeManifest && path == manifestBlob)
                {
                    var before = File.ReadAllText(path);
                    var replacement = before.Replace("inside.txt", "forged.txt");
                    Assert.NotEqual(before, replacement);
                    File.WriteAllText(path, replacement, new System.Text.UTF8Encoding(false));
                    changed = true;
                }
                else if (!changeManifest && path == childBlob)
                {
                    File.WriteAllText(path, "xyz", new System.Text.UTF8Encoding(false));
                    changed = true;
                }
            };
            await Assert.ThrowsAsync<IOException>(() => files.PrepareOpenAsync(folder));
            Assert.True(changed);
            var parent = Path.Combine(node.Options.DataDirectory, "Attachments", "Open", folder.Id.ToString("N"));
            Assert.False(Directory.Exists(Path.Combine(parent, folder.FileName)));
            if (Directory.Exists(parent)) Assert.Empty(Directory.EnumerateFileSystemEntries(parent));
        }
        finally { files.FolderReadCheckpoint = null; Directory.Delete(source, true); }
    }
    [Fact]
    public async Task OversizedReadableCanonicalIsRejectedBeforeHashing()
    {
        // Emulate a giant locked canonical file without allocating 20 GiB on disk.
        using var giant = new OversizedStream();
        Assert.False(await PeerFileTransferService.ExistingBlobMatchesAsync(giant, new string('a', 64), default));
        var bytes = new byte[] { 1, 4, 9 };
        using var valid = new MemoryStream(bytes);
        Assert.True(await PeerFileTransferService.ExistingBlobMatchesAsync(valid,
            FrameworkIO.Hex(FrameworkIO.Hash(bytes)), default));
        valid.Position = 0;
        Assert.False(await PeerFileTransferService.ExistingBlobMatchesAsync(valid, new string('a', 64), default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            PeerFileTransferService.ExistingBlobMatchesAsync(giant, new string('a', 64), new CancellationToken(true)));
    }

    private sealed class OversizedStream : MemoryStream
    {
        public override long Length => PeerFileTransferService.MaxFileSize + 1;
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => throw new InvalidOperationException("An oversized file must not be hashed.");
    }

    private sealed class InlineProgress(Action<FileProgress> report) : IProgress<FileProgress>
    {
        public void Report(FileProgress value) => report(value);
    }
}
