using LanChat.Application;
using LanChat.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LanChat.Tests;

public sealed class AttachmentWorkflowCoverageTests
{
    [Fact]
    public async Task RestoreWithLockedEditedFolderPreservesAllWorkingFilesAcrossRestart()
    {
        await using var node = new TestNode(Guid.NewGuid(), FrameworkIO.RandomBytes(32));
        await node.InitializeAsync();
        var service = node.Host.Services.GetRequiredService<PeerFileTransferService>();
        var source = Path.Combine(Path.GetDirectoryName(node.Options.DataDirectory)!, Guid.NewGuid().ToString("N"), "Case Folder");
        Directory.CreateDirectory(Path.Combine(source, "Empty"));
        File.WriteAllText(Path.Combine(source, "a.txt"), "original a");
        File.WriteAllText(Path.Combine(source, "b.txt"), "original b");
        var file = await service.ImportFolderAsync(source);
        var working = await service.PrepareOpenAsync(file);
        var a = Path.Combine(working, "a.txt"); var b = Path.Combine(working, "b.txt");
        File.WriteAllText(a, "edits a"); File.WriteAllText(b, "edits b");
        using (var locked = new FileStream(a, FileMode.Open, FileAccess.Read, FileShare.Read))
            await Assert.ThrowsAnyAsync<IOException>(() => service.RestoreLocalAsync(file));
        Assert.Equal("edits a", File.ReadAllText(a));
        Assert.Equal("edits b", File.ReadAllText(b));
        Assert.True(Directory.Exists(Path.Combine(working, "Empty")));
        await using var restarted = new TestNode(node.Options.ClusterId, node.Options.ClusterSecret, directory: node.Options.DataDirectory);
        await restarted.InitializeAsync();
        var reopened = restarted.Host.Services.GetRequiredService<PeerFileTransferService>();
        Assert.Equal(working, await reopened.PrepareOpenAsync(file));
        Assert.Equal(working, await reopened.RestoreLocalAsync(file));
        Assert.Equal("original a", File.ReadAllText(a));
        Assert.Equal("original b", File.ReadAllText(b));
        Assert.True(Directory.Exists(Path.Combine(working, "Empty")));
        Assert.Single(Directory.EnumerateDirectories(Path.GetDirectoryName(working)!));
    }

    [Fact]
    public async Task SequentialWorkingCopiesDoNotAccumulateIdleGatePerAttachment()
    {
        await using var node = new TestNode(Guid.NewGuid(), FrameworkIO.RandomBytes(32));
        await node.InitializeAsync();
        var service = node.Host.Services.GetRequiredService<PeerFileTransferService>();
        var source = Path.Combine(node.Options.DataDirectory, "payload.txt");
        File.WriteAllText(source, "same bytes in distinct message attachments");
        var initial = await service.ImportLocalAsync(source);
        for (var i = 0; i < 48; i++)
        {
            var attachment = initial with { Id = Guid.NewGuid() };
            var path = await service.PrepareOpenAsync(attachment);
            Assert.Equal("same bytes in distinct message attachments", File.ReadAllText(path));
        }
        Assert.Equal(0, service.ActiveLocalAttachmentGates);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EditedFolderSurvivesInterruptedDirectorySwap(bool simulateProcessExit)
    {
        await using var node = new TestNode(Guid.NewGuid(), FrameworkIO.RandomBytes(32));
        await node.InitializeAsync();
        var service = node.Host.Services.GetRequiredService<PeerFileTransferService>();
        var source = Path.Combine(Path.GetDirectoryName(node.Options.DataDirectory)!, Guid.NewGuid().ToString("N"), "Restore Case");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "original.txt"), "immutable");
        var file = await service.ImportFolderAsync(source);
        var working = await service.PrepareOpenAsync(file);
        File.WriteAllText(Path.Combine(working, "original.txt"), "user edited");
        File.WriteAllText(Path.Combine(working, "extra.txt"), "unsaved local file");
        var backup = Path.Combine(node.Options.DataDirectory, "Attachments", "RestoreRollback", file.Id.ToString("N"));

        if (simulateProcessExit)
        {
            // Materialize exactly the durable on-disk state between the two renames.
            Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
            Directory.Move(working, backup);
        }
        else
        {
            service.BeforeRestoredFolderPublish = () =>
            {
                Assert.False(Directory.Exists(working));
                Assert.Equal("user edited", File.ReadAllText(Path.Combine(backup, "original.txt")));
                throw new IOException("benign test interruption before staged rename");
            };
            try
            {
                var failure = await Assert.ThrowsAsync<IOException>(() => service.RestoreLocalAsync(file));
                Assert.Contains("benign test interruption", failure.Message);
                Assert.True(Directory.Exists(working));
            }
            finally { service.BeforeRestoredFolderPublish = null; }
        }

        await using var newNode = new TestNode(node.Options.ClusterId, node.Options.ClusterSecret, directory: node.Options.DataDirectory);
        await newNode.InitializeAsync();
        var restarted = newNode.Host.Services.GetRequiredService<PeerFileTransferService>();
        Assert.Equal(working, await restarted.PrepareOpenAsync(file));
        Assert.Equal("user edited", File.ReadAllText(Path.Combine(working, "original.txt")));
        Assert.Equal("unsaved local file", File.ReadAllText(Path.Combine(working, "extra.txt")));
        Assert.False(Directory.Exists(backup));
        Assert.Single(Directory.EnumerateDirectories(Path.GetDirectoryName(working)!));
    }

    [Theory]
    [InlineData("legacy")]
    [InlineData("uncommitted")]
    [InlineData("committed")]
    public async Task RestartResolvesBothRestoreTreesWithoutLosingEitherCopy(string state)
    {
        await using var node = new TestNode(Guid.NewGuid(), FrameworkIO.RandomBytes(32));
        await node.InitializeAsync();
        var service = node.Host.Services.GetRequiredService<PeerFileTransferService>();
        var source = Path.Combine(Path.GetDirectoryName(node.Options.DataDirectory)!, Guid.NewGuid().ToString("N"), "Crash Case");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "original.txt"), "immutable");
        var item = await service.ImportFolderAsync(source);
        var working = await service.RestoreLocalAsync(item); // Preexisting valid location record.
        File.WriteAllText(Path.Combine(working, "original.txt"), "old edit");
        File.WriteAllText(Path.Combine(working, "extra.txt"), "old-only file");

        // Persist the shape left by a process exit after both renames.
        var id = item.Id.ToString("N");
        var attachments = Path.Combine(node.Options.DataDirectory, "Attachments");
        var rollback = Path.Combine(attachments, "RestoreRollback", id);
        Directory.CreateDirectory(Path.GetDirectoryName(rollback)!);
        Directory.Move(working, rollback);
        Directory.CreateDirectory(working);
        File.Copy(Path.Combine(source, "original.txt"), Path.Combine(working, "original.txt"));
        File.WriteAllText(Path.Combine(working, "new.txt"), "do not discard even an uncertain new edit");
        var intent = Guid.NewGuid();
        if (state != "legacy") File.WriteAllText(rollback + ".json", System.Text.Json.JsonSerializer.Serialize(intent));
        if (state == "committed")
            File.WriteAllText(Path.Combine(attachments, "Locations", id + ".json"), System.Text.Json.JsonSerializer.Serialize(
                new { Path = working, UserSelected = false, Hash = item.Sha256, FolderRestoreId = intent }));

        await using var restart = new TestNode(node.Options.ClusterId, node.Options.ClusterSecret, directory: node.Options.DataDirectory);
        await restart.InitializeAsync();
        var reopened = restart.Host.Services.GetRequiredService<PeerFileTransferService>();
        Assert.Equal(working, await reopened.PrepareOpenAsync(item));
        var committed = state == "committed";
        Assert.Equal(committed ? "immutable" : "old edit", File.ReadAllText(Path.Combine(working, "original.txt")));
        Assert.False(Directory.Exists(rollback));
        var archive = Assert.Single(Directory.GetDirectories(Path.Combine(attachments, "RestoreArchive", id)));
        Assert.Equal(committed ? "old edit" : "immutable", File.ReadAllText(Path.Combine(archive, "original.txt")));
        Assert.Equal("old-only file", File.ReadAllText(Path.Combine(committed ? archive : working, "extra.txt")));
        Assert.Equal("do not discard even an uncertain new edit", File.ReadAllText(Path.Combine(committed ? working : archive, "new.txt")));
        Assert.Equal(working, await reopened.RestoreLocalAsync(item)); // No permanent stale-backup failure.
        Assert.Equal("immutable", File.ReadAllText(Path.Combine(working, "original.txt")));
        Assert.True(Directory.Exists(archive));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task RestartReconcilesRecoveredLocationOnlyWhenAnExternalSelectionIsMissing(bool externalExists, bool published)
    {
        await using var node = new TestNode(Guid.NewGuid(), FrameworkIO.RandomBytes(32));
        await node.InitializeAsync();
        var service = node.Host.Services.GetRequiredService<PeerFileTransferService>();
        var root = Path.Combine(Path.GetDirectoryName(node.Options.DataDirectory)!, Guid.NewGuid().ToString("N"));
        var source = Path.Combine(root, "Restore Source"); var selected = Path.Combine(root, "Saved selection");
        Directory.CreateDirectory(source); Directory.CreateDirectory(selected);
        File.WriteAllText(Path.Combine(source, "original.txt"), "immutable");
        File.WriteAllText(Path.Combine(selected, "external.txt"), "separate external edit");
        var item = await service.ImportFolderAsync(source);
        var working = await service.PrepareOpenAsync(item);
        File.WriteAllText(Path.Combine(working, "original.txt"), "old edit");
        await service.RelinkLocalAsync(item, selected);
        var retainedExternal = externalExists ? selected : Path.Combine(root, "External relocated");
        if (!externalExists) Directory.Move(selected, retainedExternal);

        var rollback = Path.Combine(node.Options.DataDirectory, "Attachments", "RestoreRollback", item.Id.ToString("N"));
        Directory.CreateDirectory(Path.GetDirectoryName(rollback)!);
        Directory.Move(working, rollback);
        if (published)
        {
            Directory.CreateDirectory(working);
            File.WriteAllText(Path.Combine(working, "original.txt"), "uncertain new copy");
        }

        await using var restarted = new TestNode(node.Options.ClusterId, node.Options.ClusterSecret, directory: node.Options.DataDirectory);
        await restarted.InitializeAsync();
        var fileService = restarted.Host.Services.GetRequiredService<PeerFileTransferService>();
        var expectedPath = externalExists ? selected : working;
        if (!externalExists && published)
        {
            var map = Path.Combine(node.Options.DataDirectory, "Attachments", "Locations", item.Id.ToString("N") + ".json");
            using (var locked = new FileStream(map, FileMode.Open, FileAccess.Read, FileShare.Read))
                await Assert.ThrowsAnyAsync<IOException>(() => fileService.PrepareOpenAsync(item));
            // Both complete trees remain reachable; once the metadata lock is gone the
            // same operation must be retryable and persist the recovered working copy.
            Assert.Equal("old edit", File.ReadAllText(Path.Combine(rollback, "original.txt")));
            Assert.Equal("uncertain new copy", File.ReadAllText(Path.Combine(working, "original.txt")));
        }
        Assert.Equal(expectedPath, await fileService.PrepareOpenAsync(item));
        Assert.Equal(expectedPath, await fileService.PrepareOpenAsync(item));
        Assert.Equal(new LocalAttachmentLocation(expectedPath, externalExists, true), await fileService.GetLocalLocationAsync(item));
        Assert.Equal("separate external edit", File.ReadAllText(Path.Combine(retainedExternal, "external.txt")));
        if (externalExists)
        {
            Assert.Equal("old edit", File.ReadAllText(Path.Combine(rollback, "original.txt")));
            Assert.Equal("uncertain new copy", File.ReadAllText(Path.Combine(working, "original.txt")));
        }
        else
        {
            Assert.Equal("old edit", File.ReadAllText(Path.Combine(working, "original.txt")));
            Assert.False(Directory.Exists(rollback));
            if (published)
            {
                var archiveRoot = Path.Combine(node.Options.DataDirectory, "Attachments", "RestoreArchive", item.Id.ToString("N"));
                var archive = Assert.Single(Directory.GetDirectories(archiveRoot));
                Assert.Equal("uncertain new copy", File.ReadAllText(Path.Combine(archive, "original.txt")));
            }
        }
    }

    [Fact]
    public async Task FolderRestoreRollsBackIfPublishedLocationCannotBeRecorded()
    {
        await using var node = new TestNode(Guid.NewGuid(), FrameworkIO.RandomBytes(32));
        await node.InitializeAsync();
        var service = node.Host.Services.GetRequiredService<PeerFileTransferService>();
        var source = Path.Combine(Path.GetDirectoryName(node.Options.DataDirectory)!, Guid.NewGuid().ToString("N"), "Restore Case");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "original.txt"), "immutable");
        var file = await service.ImportFolderAsync(source);
        var working = await service.PrepareOpenAsync(file);
        File.WriteAllText(Path.Combine(working, "original.txt"), "user edited");
        File.WriteAllText(Path.Combine(working, "extra.txt"), "unsaved local file");
        var metadata = Path.Combine(node.Options.DataDirectory, "Attachments", "Locations");
        service.BeforeRestoredFolderPublish = () => File.WriteAllText(metadata, "synthetic destination unavailable");
        try { await Assert.ThrowsAsync<IOException>(() => service.RestoreLocalAsync(file)); }
        finally { service.BeforeRestoredFolderPublish = null; if (File.Exists(metadata)) File.Delete(metadata); }

        Assert.Equal("user edited", File.ReadAllText(Path.Combine(working, "original.txt")));
        Assert.Equal("unsaved local file", File.ReadAllText(Path.Combine(working, "extra.txt")));
        Assert.Equal(working, await service.RestoreLocalAsync(file));
        Assert.Equal("immutable", File.ReadAllText(Path.Combine(working, "original.txt")));
        Assert.False(File.Exists(Path.Combine(working, "extra.txt")));
    }

    [Fact]
    public async Task CancelledWaiterDoesNotDropAnInUseLocalAttachmentGate()
    {
        await using var node = new TestNode(Guid.NewGuid(), FrameworkIO.RandomBytes(32));
        await node.InitializeAsync();
        var service = node.Host.Services.GetRequiredService<PeerFileTransferService>();
        var source = Path.Combine(node.Options.DataDirectory, "payload.txt");
        File.WriteAllText(source, "shared attachment");
        var item = await service.ImportLocalAsync(source);
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.PreparationCheckpoint = async ct => { entered.TrySetResult(true); await release.Task; ct.ThrowIfCancellationRequested(); };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var preparation = service.PrepareOpenAsync(item, ct: timeout.Token);
        try
        {
            Assert.Same(entered.Task, await Task.WhenAny(entered.Task, preparation, Task.Delay(Timeout.Infinite, timeout.Token)));
            Assert.Equal(1, service.ActiveLocalAttachmentGates);
            using var cancel = new CancellationTokenSource();
            var queuedRestore = service.RestoreLocalAsync(item, ct: cancel.Token);
            Assert.False(queuedRestore.IsCompleted);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queuedRestore);
            Assert.Equal(1, service.ActiveLocalAttachmentGates);
            Assert.False(preparation.IsCompleted);
        }
        finally { release.TrySetResult(true); service.PreparationCheckpoint = null; }
        Assert.Equal("shared attachment", File.ReadAllText(await preparation));
        Assert.Equal(0, service.ActiveLocalAttachmentGates);
    }
}
