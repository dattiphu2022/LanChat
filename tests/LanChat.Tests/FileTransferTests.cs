using System.Security.Cryptography;
using LanChat.Application;
using LanChat.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LanChat.Tests;

public sealed class FileTransferTests
{
    private static IFileTransferService Files(TestNode n) => n.Host.Services.GetRequiredService<IFileTransferService>();
    private static string PreparedPath(TestNode node, AttachmentDto file) =>
        Path.Combine(node.Options.DataDirectory, "Attachments", "Open", file.Id.ToString("N"), file.FileName);

    [Fact]
    public async Task SuggestedGifTransfersWithAllFramesAndLoadsForGalleryPlayback()
    {
        var cluster = Guid.NewGuid(); var secret = FrameworkIO.RandomBytes(32);
        await using var sender = new TestNode(cluster, secret, "A");
        await using var recipient = new TestNode(cluster, secret, "B");
        await sender.InitializeAsync(true); await recipient.InitializeAsync(true);
        await sender.Store.RememberPeerAsync(await recipient.Store.GetNodeInfoAsync(), "127.0.0.1");
        await recipient.Store.RememberPeerAsync(await sender.Store.GetNodeInfoAsync(), "127.0.0.1");

        var suggestion = LanChat.WinForms.Controls.ComposerSuggestion.Match("yêu", 3, [])!.Value.Item;
        using var draft = new LanChat.WinForms.Controls.DraftImageStore(sender.Options.DataDirectory);
        var staged = await draft.StageGifAsync(suggestion, CancellationToken.None);
        draft.Keep(staged.Path, staged.Thumbnail);
        var original = File.ReadAllBytes(staged.Path);
        var imported = await Files(sender).ImportLocalAsync(staged.Path);
        var conversation = await sender.Store.OpenDirectAsync((await recipient.Store.GetIdentityAsync()).UserId);
        var storeA = sender.Host.Services.GetRequiredService<IDistributedStore>();
        var storeB = recipient.Host.Services.GetRequiredService<IDistributedStore>();
        await storeA.SendToConversationAsync(conversation, "yêu", attachments: [imported]);
        await storeB.ImportEventsAsync(await storeA.GetEventRangeAsync(new((await sender.Store.GetIdentityAsync()).NodeId, 0)));

        var received = Assert.Single(await storeB.GetAttachmentsAsync(conversation));
        Assert.Equal("image/gif", received.MimeType);
        Assert.Equal(original, File.ReadAllBytes(await Files(recipient).DownloadAsync(received)));
        var images = new LanChat.WinForms.Controls.ChatImageService(Files(recipient));
        using var thumbnail = await images.LoadAsync(received, thumbnail: true, CancellationToken.None);
        Assert.False(System.Drawing.ImageAnimator.CanAnimate(thumbnail));
        var (bitmap, source) = await images.LoadGalleryAsync(received, CancellationToken.None, null);
        using (source)
        using (bitmap)
            Assert.Equal(16, bitmap.GetFrameCount(System.Drawing.Imaging.FrameDimension.Time));
    }

    [Fact]
    public async Task FolderTransfersOverTlsAndRestoresNestedFilesAndEmptyDirectories()
    {
        var cluster = Guid.NewGuid(); var secret = FrameworkIO.RandomBytes(32);
        await using var a = new TestNode(cluster, secret, "A");
        await using var b = new TestNode(cluster, secret, "B");
        await a.InitializeAsync(true); await b.InitializeAsync(true);
        await b.Store.RememberPeerAsync(await a.Store.GetNodeInfoAsync(), "127.0.0.1");
        var source = Path.Combine(Path.GetDirectoryName(a.Options.DataDirectory)!, Guid.NewGuid().ToString("N"), "Hồ sơ");
        Directory.CreateDirectory(Path.Combine(source, "Phụ lục", "Rỗng"));
        var bytes = FrameworkIO.RandomBytes(32_000);
        var file = Path.Combine(source, "Phụ lục", "Kết quả.bin");
        await FrameworkIO.WriteBytesAsync(file, bytes);
        await FrameworkIO.WriteTextAsync(Path.Combine(source, "Báo cáo.txt"), "Bản gốc");
        var folder = await Files(a).ImportFolderAsync(source);
        Assert.Equal(FolderAttachment.MimeType, folder.MimeType);
        await FrameworkIO.WriteBytesAsync(file, [1, 2, 3]);
        Assert.Null(await Files(b).GetLocalPathAsync(folder.Sha256));

        await a.Store.RememberPeerAsync(await b.Store.GetNodeInfoAsync(), "127.0.0.1");
        var conversation = await a.Store.OpenDirectAsync((await b.Store.GetIdentityAsync()).UserId);
        var storeA = a.Host.Services.GetRequiredService<IDistributedStore>();
        var storeB = b.Host.Services.GetRequiredService<IDistributedStore>();
        await storeA.SendToConversationAsync(conversation, "", attachments: [folder]);
        await storeB.ImportEventsAsync(await storeA.GetEventRangeAsync(new((await a.Store.GetIdentityAsync()).NodeId, 0)));
        var received = Assert.Single(await storeB.GetAttachmentsAsync(conversation));
        Assert.Equal("Hồ sơ", received.FileName);
        var opened = PreparedPath(b, received);
        await TestNode.WaitUntilAsync(() => Task.FromResult(Directory.Exists(opened) && Directory.Exists(PreparedPath(a, folder))));
        Assert.Equal("Hồ sơ", Path.GetFileName(opened));
        Assert.Equal(bytes, await FrameworkIO.ReadBytesAsync(Path.Combine(opened, "Phụ lục", "Kết quả.bin")));
        Assert.Equal("Bản gốc", await FrameworkIO.ReadTextAsync(Path.Combine(opened, "Báo cáo.txt")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(opened, "Phụ lục", "Rỗng")));
        await a.Host.StopAsync();
        Assert.Equal(opened, await Files(b).PrepareOpenAsync(received));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    public async Task FolderSummaryOnlyReadsVerifiedLocalManifest(int count)
    {
        var cluster = Guid.NewGuid(); var secret = FrameworkIO.RandomBytes(32);
        await using var sender = new TestNode(cluster, secret, "A");
        await using var receiver = new TestNode(cluster, secret, "B");
        await sender.InitializeAsync(); await receiver.InitializeAsync();
        var children = Enumerable.Range(1, count).Select(i => new FolderFile(i + ".bin", i, new string('a', 64))).ToArray();
        var manifest = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new FolderManifest("Summary", [], children));
        using var sha = SHA256.Create();
        var hash = FrameworkIO.Hex(sha.ComputeHash(manifest)).ToLowerInvariant();
        var path = Path.Combine(sender.Options.DataDirectory, "Attachments", hash.Substring(0, 2), hash + ".bin");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await FrameworkIO.WriteBytesAsync(path, manifest);
        var file = new AttachmentDto(Guid.NewGuid(), Guid.NewGuid(), "Summary", FolderAttachment.MimeType, manifest.Length, hash);
        var local = (PeerFileTransferService)Files(sender);
        var remote = (PeerFileTransferService)Files(receiver);
        var summary = await local.ReadLocalFolderSummaryAsync(file, CancellationToken.None);
        Assert.Equal(((long)count * (count + 1) / 2, count), summary!.Value);
        Assert.Null(await remote.ReadLocalFolderSummaryAsync(file, CancellationToken.None));

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => local.ReadLocalFolderSummaryAsync(file, cancelled.Token));
        await FrameworkIO.WriteBytesAsync(path, new byte[manifest.Length]);
        Assert.Null(await local.ReadLocalFolderSummaryAsync(file, CancellationToken.None));
    }

    [Theory]
    [InlineData("../escape.txt")]
    [InlineData("C:/escape.txt")]
    [InlineData("x:stream")]
    [InlineData("AUX.txt")]
    [InlineData("missing/child.txt")]
    public void FolderManifestRejectsInvalidWindowsPaths(string path)
    {
        var manifest = new FolderManifest("Folder", [], [new(path, 0, new string('a', 64))]);
        Assert.Throws<InvalidDataException>(() => PeerFileTransferService.ValidateManifest(manifest, "Folder"));
    }
    [Fact]
    public async Task OpenLocalFilePreservesNameAndUserEditsWithoutChangingSharedBlob()
    {
        await using var node = new TestNode(Guid.NewGuid(), FrameworkIO.RandomBytes(32), "A"); await node.InitializeAsync();
        var source = Path.Combine(node.Options.DataDirectory, "Báo cáo tháng 9.txt"); await FrameworkIO.WriteTextAsync(source, "Nội dung gốc");
        var file = await Files(node).ImportLocalAsync(source); var path = await Files(node).PrepareOpenAsync(file);
        Assert.Equal(file.FileName, Path.GetFileName(path)); Assert.Equal(".txt", Path.GetExtension(path));
        Assert.StartsWith(Path.Combine(node.Options.DataDirectory, "Attachments", "Open"), path);
        Assert.Equal("Nội dung gốc", await FrameworkIO.ReadTextAsync(path));
        await FrameworkIO.WriteTextAsync(path, "Đã chỉnh sửa trên máy này");
        Assert.Equal(path, await Files(node).PrepareOpenAsync(file)); Assert.Equal("Đã chỉnh sửa trên máy này", await FrameworkIO.ReadTextAsync(path));
        Assert.Equal("Nội dung gốc", await FrameworkIO.ReadTextAsync((await Files(node).GetLocalPathAsync(file.Sha256))!));
    }
    [Fact]
    public async Task OpenRemoteFileAutomaticallyDownloadsAndCanReopenWithoutSource()
    {
        var cluster = Guid.NewGuid(); var secret = FrameworkIO.RandomBytes(32);
        await using var a = new TestNode(cluster, secret, "A"); await using var b = new TestNode(cluster, secret, "B");
        await a.InitializeAsync(true); await b.InitializeAsync(); await b.Store.RememberPeerAsync(await a.Store.GetNodeInfoAsync(), "127.0.0.1");
        var source = Path.Combine(a.Options.DataDirectory, "Tài liệu từ xa.txt"); await FrameworkIO.WriteTextAsync(source, "Tải rồi mở một lần bấm");
        var file = await Files(a).ImportLocalAsync(source); Assert.Null(await Files(b).GetLocalPathAsync(file.Sha256));
        var path = await Files(b).PrepareOpenAsync(file); Assert.Equal(file.FileName, Path.GetFileName(path));
        Assert.Equal("Tải rồi mở một lần bấm", await FrameworkIO.ReadTextAsync(path)); Assert.NotNull(await Files(b).GetLocalPathAsync(file.Sha256));
        await a.Host.StopAsync(); Assert.Equal(path, await Files(b).PrepareOpenAsync(file));
    }
    [Fact]
    public async Task OpenCopiesSeparateIdenticallyNamedAttachmentsAndFlattenUnsafeNames()
    {
        await using var node = new TestNode(Guid.NewGuid(), FrameworkIO.RandomBytes(32), "A"); await node.InitializeAsync();
        var source = Path.Combine(node.Options.DataDirectory, "report.txt"); await FrameworkIO.WriteTextAsync(source, "First"); var first = await Files(node).ImportLocalAsync(source);
        await FrameworkIO.WriteTextAsync(source, "Second"); var second = await Files(node).ImportLocalAsync(source);
        var firstPath = await Files(node).PrepareOpenAsync(first); var secondPath = await Files(node).PrepareOpenAsync(second);
        Assert.NotEqual(firstPath, secondPath); Assert.Equal("First", await FrameworkIO.ReadTextAsync(firstPath)); Assert.Equal("Second", await FrameworkIO.ReadTextAsync(secondPath));
        var unsafeName = first with { Id = Guid.NewGuid(), FileName = "../../report.txt" };
        var safePath = await Files(node).PrepareOpenAsync(unsafeName);
        Assert.Equal(Path.Combine(node.Options.DataDirectory, "Attachments", "Open", unsafeName.Id.ToString("N")), Path.GetDirectoryName(Path.GetFullPath(safePath)));
        Assert.Equal(".txt", Path.GetExtension(safePath));
    }
    [Fact]
    public async Task AttachmentsPrepareAutomaticallyOnSendAndReceiveAndCachedPeerCanServeThem()
    {
        var cluster = Guid.NewGuid(); var secret = FrameworkIO.RandomBytes(32);
        await using var a = new TestNode(cluster, secret, "A"); await using var b = new TestNode(cluster, secret, "B"); await using var c = new TestNode(cluster, secret, "C");
        await a.InitializeAsync(true); await b.InitializeAsync(true); await c.InitializeAsync();
        await a.Store.RememberPeerAsync(await b.Store.GetNodeInfoAsync(), "127.0.0.1"); await b.Store.RememberPeerAsync(await a.Store.GetNodeInfoAsync(), "127.0.0.1");
        var source = Path.Combine(a.Options.DataDirectory, "tài liệu.txt"); var bytes = FrameworkIO.RandomBytes(2 * 1024 * 1024 + 17); await FrameworkIO.WriteBytesAsync(source, bytes);
        var file = await Files(a).ImportLocalAsync(source); var conversation = await a.Store.OpenDirectAsync((await b.Store.GetIdentityAsync()).UserId);
        var storeA = a.Host.Services.GetRequiredService<IDistributedStore>(); var storeB = b.Host.Services.GetRequiredService<IDistributedStore>();
        await storeA.SendToConversationAsync(conversation, "Tệp kiểm thử", attachments: [file]);
        await TestNode.WaitUntilAsync(async () => (await storeB.GetAttachmentsAsync()).Length == 1);
        var received = Assert.Single(await storeB.GetAttachmentsAsync()); Assert.Equal(file.Sha256, received.Sha256);
        await TestNode.WaitUntilAsync(() => Task.FromResult(File.Exists(PreparedPath(b, received)) && File.Exists(PreparedPath(a, file))));
        Assert.Equal(bytes, await FrameworkIO.ReadBytesAsync(PreparedPath(b, received)));
        var progress = new CaptureProgress(); var path = await Files(b).DownloadAsync(received, progress);
        Assert.Equal(bytes, await FrameworkIO.ReadBytesAsync(path)); Assert.Equal(bytes.Length, progress.Last!.Completed);
        // A sender with no intact copy must not prevent another cached peer from serving the original.
        await FrameworkIO.WriteTextAsync(source, "changed source");
        await FrameworkIO.WriteTextAsync(PreparedPath(a, file), "Sender's working copy changed");
        await FrameworkIO.WriteTextAsync((await Files(a).GetLocalPathAsync(file.Sha256))!, "damaged cache");
        Assert.False((await a.Host.Services.GetRequiredService<PeerFileTransferService>().HasFileAsync(file.Sha256, default)).Available);
        await FrameworkIO.WriteTextAsync(await Files(b).PrepareOpenAsync(received), "Receiver's local edits");
        // B can forward the file key to C in a new encrypted conversation.
        await c.Store.RememberPeerAsync(await b.Store.GetNodeInfoAsync(), "127.0.0.1");
        var recipient = await c.Store.GetNodeInfoAsync();
        await b.Store.RememberPeerAsync(recipient, "127.0.0.1");
        var forwarded = await b.Store.OpenDirectAsync(recipient.User.Id);
        await storeB.SendToConversationAsync(forwarded, "Chuyển tiếp tệp", attachments: [received with { Id = Guid.NewGuid() }]);
        var storeC = c.Host.Services.GetRequiredService<IDistributedStore>();
        await storeC.ImportEventsAsync(await storeB.GetEventRangeAsync(new((await b.Store.GetIdentityAsync()).NodeId, 0)));
        var copy = await Files(c).DownloadAsync(Assert.Single(await storeC.GetAttachmentsAsync(forwarded)));
        Assert.Equal(bytes, await FrameworkIO.ReadBytesAsync(copy));
    }

    [Fact]
    public async Task ForwardedFileUsesCachedOriginalAfterSenderGoesOffline()
    {
        await AssertForwardedAttachmentAvailableAsync(folder: false, prepared: true);
    }

    [Fact]
    public async Task ForwardedFolderUsesCachedOriginalAfterSenderGoesOffline()
    {
        await AssertForwardedAttachmentAvailableAsync(folder: true, prepared: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ForwardedAttachmentDownloadsThroughRelayWithoutGivingItTheFileKey(bool folder)
    {
        var cluster = Guid.NewGuid(); var secret = FrameworkIO.RandomBytes(32);
        await using var original = new TestNode(cluster, secret, "Original");
        await using var forwarder = new TestNode(cluster, secret, "Forwarder");
        await using var relay = new TestNode(cluster, secret, "Relay");
        await using var recipient = new TestNode(cluster, secret, "Recipient");
        await original.InitializeAsync(true); await forwarder.InitializeAsync();
        await relay.InitializeAsync(); await recipient.InitializeAsync();

        var originalInfo = await original.Store.GetNodeInfoAsync();
        var forwarderInfo = await forwarder.Store.GetNodeInfoAsync();
        var relayInfo = await relay.Store.GetNodeInfoAsync();
        var recipientInfo = await recipient.Store.GetNodeInfoAsync();
        await original.Store.RememberPeerAsync(forwarderInfo, "127.0.0.1");
        await forwarder.Store.RememberPeerAsync(originalInfo, "127.0.0.1");
        await forwarder.Store.RememberPeerAsync(recipientInfo, "127.0.0.1");
        await relay.Store.RememberPeerAsync(forwarderInfo, "127.0.0.1");
        await recipient.Store.RememberPeerAsync(relayInfo, "127.0.0.1");
        await recipient.Store.RememberPeerAsync(originalInfo, "127.0.0.1");
        await recipient.Store.RememberPeerAsync(forwarderInfo, "127.0.0.1");
        var recipientFaults = recipient.Host.Services.GetRequiredService<FaultInjection>();
        lock (recipientFaults.BlockedNodes) recipientFaults.BlockedNodes.UnionWith([originalInfo.NodeId, forwarderInfo.NodeId]);

        var sourceDirectory = Path.Combine(Path.GetDirectoryName(original.Options.DataDirectory)!, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(sourceDirectory, "Rỗng"));
        var data = FrameworkIO.RandomBytes(192 * 1024 + 17);
        var source = Path.Combine(sourceDirectory, "Báo cáo.txt");
        await FrameworkIO.WriteBytesAsync(source, data);
        await FrameworkIO.WriteBytesAsync(Path.Combine(sourceDirectory, "Trống.txt"), []);
        var attachment = folder ? await Files(original).ImportFolderAsync(sourceDirectory) : await Files(original).ImportLocalAsync(source);
        var originalStore = original.Host.Services.GetRequiredService<IDistributedStore>();
        var forwarderStore = forwarder.Host.Services.GetRequiredService<IDistributedStore>();
        var originalConversation = await original.Store.OpenDirectAsync(forwarderInfo.User.Id);
        var message = await originalStore.SendToConversationAsync(originalConversation, "", attachments: [attachment]);
        await forwarderStore.ImportEventsAsync(await originalStore.GetEventRangeAsync(new(originalInfo.NodeId, 0)));
        var destination = await forwarder.Store.OpenDirectAsync(recipientInfo.User.Id);
        var forwarded = await forwarder.Host.Services.GetRequiredService<IChatService>().ForwardAsync(message.Id, destination);
        await original.Host.StopAsync();

        var relayStore = relay.Host.Services.GetRequiredService<ChatStore>();
        await relayStore.ImportEventsAsync(await forwarderStore.GetEventRangeAsync(new(forwarderInfo.NodeId, 0)));
        await relay.Host.StartAsync();
        var recipientStore = recipient.Host.Services.GetRequiredService<IDistributedStore>();
        var events = await recipient.Host.Services.GetRequiredService<IClusterTransport>().CallAsync<EventBatch>(
            new(relayInfo.NodeId, "127.0.0.1", relayInfo.ServicePort), "EventRange", new EventRangeRequest(forwarderInfo.NodeId, 0), default);
        await recipientStore.ImportEventsAsync(events);
        var copy = Assert.Single((await recipientStore.GetMessageDetailsAsync(forwarded.Id)).Attachments);
        await Assert.ThrowsAsync<IOException>(() => Files(recipient).PrepareOpenAsync(copy));

        await forwarder.Host.StartAsync();
        using var cancel = new CancellationTokenSource();
        var progress = new CaptureProgress(p => { if (p.Phase == AttachmentPhase.Downloading && p.Completed > 0) cancel.Cancel(); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Files(recipient).PrepareOpenAsync(copy, progress, cancel.Token));
        Assert.Empty(Directory.GetFiles(Path.Combine(recipient.Options.DataDirectory, "Attachments"), "*.part", SearchOption.AllDirectories));

        var opened = await Files(recipient).PrepareOpenAsync(copy);
        Assert.Equal(data, await FrameworkIO.ReadBytesAsync(folder ? Path.Combine(opened, "Báo cáo.txt") : opened));
        if (folder)
        {
            Assert.Empty(await FrameworkIO.ReadBytesAsync(Path.Combine(opened, "Trống.txt")));
            Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(opened, "Rỗng")));
        }
        Assert.Empty(await relayStore.GetAttachmentsAsync());
        Assert.Null(relayStore.FindFileKey(FileTransferCrypto.TransferId(Convert.FromBase64String(copy.FileKey!)), default));
        Assert.False(Directory.Exists(Path.Combine(relay.Options.DataDirectory, "Attachments")));
    }

    [Fact]
    public async Task DownloadUsesKnownAlternateAddressWhenPreferredRouteIsUnavailable()
    {
        var cluster = Guid.NewGuid(); var secret = FrameworkIO.RandomBytes(32);
        await using var sender = new TestNode(cluster, secret, "Sender");
        await using var recipient = new TestNode(cluster, secret, "Recipient");
        await sender.InitializeAsync(true); await recipient.InitializeAsync();
        var peer = await sender.Store.GetNodeInfoAsync();
        await recipient.Store.RememberPeerAsync(peer, "127.0.0.1");
        using (var db = recipient.Host.Services.GetRequiredService<ChatDatabase>().Open())
            db.Execute("UPDATE PeerNodes SET ServicePort=$0 WHERE NodeId=$1", TestNode.FreeTcpPort(), peer.NodeId);
        var source = Path.Combine(sender.Options.DataDirectory, "report.txt");
        await FrameworkIO.WriteTextAsync(source, "original");
        var file = await Files(sender).ImportLocalAsync(source);

        Assert.Equal("original", await FrameworkIO.ReadTextAsync(await Files(recipient).DownloadAsync(file)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ForwardingWaitsForFileAndFolderDataAndDoesNotSendWhenUnavailable(bool folder)
    {
        await AssertForwardedAttachmentAvailableAsync(folder, prepared: false);
    }

    private static async Task AssertForwardedAttachmentAvailableAsync(bool folder, bool prepared)
    {
        var cluster = Guid.NewGuid(); var secret = FrameworkIO.RandomBytes(32);
        await using var a = new TestNode(cluster, secret, "Original");
        await using var b = new TestNode(cluster, secret, "Forwarder");
        await using var c = new TestNode(cluster, secret, "Recipient");
        await a.InitializeAsync(true); await b.InitializeAsync(); await c.InitializeAsync();
        await a.Store.RememberPeerAsync(await b.Store.GetNodeInfoAsync(), "127.0.0.1");
        await b.Store.RememberPeerAsync(await a.Store.GetNodeInfoAsync(), "127.0.0.1");
        await b.Store.RememberPeerAsync(await c.Store.GetNodeInfoAsync(), "127.0.0.1");
        await c.Store.RememberPeerAsync(await b.Store.GetNodeInfoAsync(), "127.0.0.1");

        var cached = Path.Combine(b.Options.DataDirectory, "cached.txt");
        await FrameworkIO.WriteTextAsync(cached, "Bản gốc cần chuyển tiếp");
        if (prepared) await Files(b).ImportLocalAsync(cached);
        var source = Path.Combine(Path.GetDirectoryName(a.Options.DataDirectory)!, Guid.NewGuid().ToString("N"), "Hồ sơ chuyển tiếp");
        Directory.CreateDirectory(Path.Combine(source, "Tài liệu", "Rỗng"));
        var sourceFile = Path.Combine(source, "Tài liệu", "Báo cáo.txt");
        await FrameworkIO.WriteTextAsync(sourceFile, "Bản gốc cần chuyển tiếp");
        await FrameworkIO.WriteTextAsync(Path.Combine(source, "Bản sao.txt"), "Bản gốc cần chuyển tiếp");
        var file = folder ? await Files(a).ImportFolderAsync(source) : await Files(a).ImportLocalAsync(sourceFile);
        var originalConversation = await a.Store.OpenDirectAsync((await b.Store.GetIdentityAsync()).UserId);
        var storeA = a.Host.Services.GetRequiredService<IDistributedStore>();
        var storeB = b.Host.Services.GetRequiredService<IDistributedStore>();
        var original = await storeA.SendToConversationAsync(originalConversation, "", attachments: [file]);
        await storeB.ImportEventsAsync(await storeA.GetEventRangeAsync(new((await a.Store.GetIdentityAsync()).NodeId, 0)));
        var received = Assert.Single(await storeB.GetAttachmentsAsync(originalConversation));
        if (prepared)
        {
            var originalCopy = await Files(b).PrepareOpenAsync(received);
            var originalDocument = folder ? Path.Combine(originalCopy, "Tài liệu", "Báo cáo.txt") : originalCopy;
            await FrameworkIO.WriteTextAsync(originalDocument, "Chỉnh sửa cục bộ của người chuyển tiếp");
            await a.Host.StopAsync();
        }
        var destination = await b.Store.OpenDirectAsync((await c.Store.GetIdentityAsync()).UserId);
        var chat = b.Host.Services.GetRequiredService<IChatService>();
        if (!prepared)
        {
            var sourceNode = (await a.Store.GetIdentityAsync()).NodeId;
            var faults = b.Host.Services.GetRequiredService<FaultInjection>();
            lock (faults.BlockedNodes) faults.BlockedNodes.Add(sourceNode);
            await Assert.ThrowsAsync<IOException>(() => chat.ForwardAsync(original.Id, destination));
            Assert.Empty(await b.Store.GetMessagesAsync(destination));
            lock (faults.BlockedNodes) faults.BlockedNodes.Clear();
            using var cancel = new CancellationTokenSource();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => chat.ForwardAsync(original.Id, destination,
                new CaptureProgress(p => { if (p.Phase == AttachmentPhase.Downloading && p.Completed > 0) cancel.Cancel(); }), cancel.Token));
            Assert.Empty(await b.Store.GetMessagesAsync(destination));
        }
        var forwarded = await chat.ForwardAsync(original.Id, destination);
        await b.Host.StartAsync();
        if (!prepared) await a.Host.StopAsync();

        var storeC = c.Host.Services.GetRequiredService<IDistributedStore>();
        await storeC.ImportEventsAsync(await storeB.GetEventRangeAsync(new((await b.Store.GetIdentityAsync()).NodeId, 0)));
        var copy = Assert.Single(await storeC.GetAttachmentsAsync(destination));
        Assert.NotEqual(received.Id, copy.Id);
        Assert.NotEqual(received.FileKey, copy.FileKey);
        Assert.Equal(original.Id, (await storeC.GetMessageDetailsAsync(forwarded.Id)).Message.ForwardedFromMessageId);
        var opened = await Files(c).PrepareOpenAsync(copy);
        var document = folder ? Path.Combine(opened, "Tài liệu", "Báo cáo.txt") : opened;
        Assert.Equal("Bản gốc cần chuyển tiếp", await FrameworkIO.ReadTextAsync(document));
        if (folder)
        {
            Assert.Equal("Bản gốc cần chuyển tiếp", await FrameworkIO.ReadTextAsync(Path.Combine(opened, "Bản sao.txt")));
            Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(opened, "Tài liệu", "Rỗng")));
        }
    }

    [Fact]
    public async Task MissingAttachmentsRetryAfterRestartAndPrepareWholeFolderAndLargeImage()
    {
        var cluster = Guid.NewGuid(); var secret = FrameworkIO.RandomBytes(32);
        await using var a = new TestNode(cluster, secret, "A");
        await using var b = new TestNode(cluster, secret, "B");
        await a.InitializeAsync(); await b.InitializeAsync();
        await a.Store.RememberPeerAsync(await b.Store.GetNodeInfoAsync(), "127.0.0.1");
        await b.Store.RememberPeerAsync(await a.Store.GetNodeInfoAsync(), "127.0.0.1");

        var source = Path.Combine(Path.GetDirectoryName(a.Options.DataDirectory)!, Guid.NewGuid().ToString("N"), "Hồ sơ tự tải");
        Directory.CreateDirectory(Path.Combine(source, "Phụ lục", "Rỗng"));
        await FrameworkIO.WriteTextAsync(Path.Combine(source, "Phụ lục", "Báo cáo.txt"), "Bản gốc trong thư mục");
        var folder = await Files(a).ImportFolderAsync(source);
        var imagePath = Path.Combine(a.Options.DataDirectory, "Ảnh lớn.bmp");
        using (var bitmap = new System.Drawing.Bitmap(3200, 2400)) bitmap.Save(imagePath, System.Drawing.Imaging.ImageFormat.Bmp);
        var image = await Files(a).ImportLocalAsync(imagePath);
        Assert.True(image.FileSize > 20L * 1024 * 1024);

        var conversation = await a.Store.OpenDirectAsync((await b.Store.GetIdentityAsync()).UserId);
        var storeA = a.Host.Services.GetRequiredService<IDistributedStore>();
        var storeB = b.Host.Services.GetRequiredService<IDistributedStore>();
        await storeA.SendToConversationAsync(conversation, "Tự tải cả thư mục và ảnh ngoài vùng xem", attachments: [folder, image]);
        await storeB.ImportEventsAsync(await storeA.GetEventRangeAsync(new((await a.Store.GetIdentityAsync()).NodeId, 0)));
        await b.Host.StartAsync();
        await TestNode.WaitUntilAsync(() => Task.FromResult(Directory.Exists(Path.Combine(b.Options.DataDirectory, "Attachments"))));
        await b.Host.StopAsync();
        Assert.False(Directory.Exists(PreparedPath(b, folder)));
        Assert.False(File.Exists(PreparedPath(b, image)));
        Assert.Empty(Directory.GetFiles(Path.Combine(b.Options.DataDirectory, "Attachments"), "*.part", SearchOption.AllDirectories));

        await using var restarted = new TestNode(cluster, secret, "B", b.Options.DataDirectory);
        await restarted.InitializeAsync(true);
        await a.Store.RememberPeerAsync(await restarted.Store.GetNodeInfoAsync(), "127.0.0.1");
        await a.Host.StartAsync();
        var openedFolder = PreparedPath(restarted, folder);
        var openedImage = PreparedPath(restarted, image);
        await TestNode.WaitUntilAsync(() => Task.FromResult(Directory.Exists(openedFolder) && File.Exists(openedImage)), 25);
        await a.Host.StopAsync();
        Assert.Equal("Bản gốc trong thư mục", await FrameworkIO.ReadTextAsync(Path.Combine(openedFolder, "Phụ lục", "Báo cáo.txt")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(openedFolder, "Phụ lục", "Rỗng")));
        Assert.Equal(image.FileSize, new FileInfo(openedImage).Length);
        Assert.NotNull(await Files(restarted).GetLocalPathAsync(image.Sha256));
        Assert.Equal(openedFolder, await Files(restarted).PrepareOpenAsync(folder));
        Assert.Equal(openedImage, await Files(restarted).PrepareOpenAsync(image));
    }

    [Fact]
    public async Task AutomaticDownloadsSkipRecalledFilesAndPrivateCiphertextOnRelay()
    {
        var cluster = Guid.NewGuid(); var secret = FrameworkIO.RandomBytes(32);
        await using var a = new TestNode(cluster, secret, "A");
        await using var b = new TestNode(cluster, secret, "B");
        await using var relay = new TestNode(cluster, secret, "Relay");
        await a.InitializeAsync(); await b.InitializeAsync(); await relay.InitializeAsync();
        await a.Store.RememberPeerAsync(await b.Store.GetNodeInfoAsync(), "127.0.0.1");
        await b.Store.RememberPeerAsync(await a.Store.GetNodeInfoAsync(), "127.0.0.1");
        await relay.Store.RememberPeerAsync(await a.Store.GetNodeInfoAsync(), "127.0.0.1");

        var source = Path.Combine(a.Options.DataDirectory, "Document.txt");
        await FrameworkIO.WriteTextAsync(source, "Giữ lại");
        var kept = await Files(a).ImportLocalAsync(source);
        await FrameworkIO.WriteTextAsync(source, "Đã thu hồi");
        var recalled = await Files(a).ImportLocalAsync(source);
        var storeA = a.Host.Services.GetRequiredService<IDistributedStore>();
        var conversation = await a.Store.OpenDirectAsync((await b.Store.GetIdentityAsync()).UserId);
        await storeA.SendToConversationAsync(conversation, "Tệp được phép nhận", attachments: [kept]);
        var message = await storeA.SendToConversationAsync(conversation, "Thu hồi trước khi tải", attachments: [recalled]);
        await storeA.RecallMessageAsync(message.Id);
        var events = await storeA.GetEventRangeAsync(new((await a.Store.GetIdentityAsync()).NodeId, 0));
        foreach (var node in new[] { b, relay })
            await node.Host.Services.GetRequiredService<IDistributedStore>().ImportEventsAsync(events);
        foreach (var node in new[] { a, b, relay }) await node.Host.StartAsync();

        await TestNode.WaitUntilAsync(() => Task.FromResult(File.Exists(PreparedPath(b, kept))));
        Assert.Equal("Giữ lại", await FrameworkIO.ReadTextAsync(PreparedPath(b, kept)));
        Assert.False(File.Exists(PreparedPath(b, recalled)));
        Assert.Null(await Files(b).GetLocalPathAsync(recalled.Sha256));
        Assert.Empty(await relay.Host.Services.GetRequiredService<IDistributedStore>().GetAttachmentsAsync());
        Assert.False(Directory.Exists(Path.Combine(relay.Options.DataDirectory, "Attachments")));
    }
    [Fact]
    public async Task CorruptSourceIsRejectedAndTemporaryFileIsRemoved()
    {
        var cluster = Guid.NewGuid(); var secret = FrameworkIO.RandomBytes(32);
        await using var a = new TestNode(cluster, secret, "A"); await using var b = new TestNode(cluster, secret, "B");
        await a.InitializeAsync(true); await b.InitializeAsync(); await b.Store.RememberPeerAsync(await a.Store.GetNodeInfoAsync(), "127.0.0.1");
        var source = Path.Combine(a.Options.DataDirectory, "source.txt"); await FrameworkIO.WriteTextAsync(source, "original"); var metadata = await Files(a).ImportLocalAsync(source);
        await FrameworkIO.WriteTextAsync((await Files(a).GetLocalPathAsync(metadata.Sha256))!, "tampered");
        await FrameworkIO.WriteTextAsync(source, "modified");
        Assert.False((await a.Host.Services.GetRequiredService<PeerFileTransferService>().HasFileAsync(metadata.Sha256, default)).Available);
        var error = await Assert.ThrowsAsync<IOException>(() => Files(b).PrepareOpenAsync(metadata));
        Assert.Contains("gửi lại tệp", error.Message);
        Assert.Null(await Files(b).GetLocalPathAsync(metadata.Sha256)); Assert.Empty(Directory.GetFiles(Path.Combine(b.Options.DataDirectory, "Attachments"), "*.part", SearchOption.AllDirectories));
        // Reimport repairs a damaged content-addressed local copy.
        await FrameworkIO.WriteTextAsync(source, "original");
        await Files(a).ImportLocalAsync(source); Assert.Equal("original", await FrameworkIO.ReadTextAsync(await Files(b).DownloadAsync(metadata)));
    }
    [Theory]
    [InlineData("modified")]
    [InlineData("Nội dung mới dài hơn sau khi gửi")]
    [InlineData(null)]
    public async Task ChangingOrDeletingOriginalAfterSendDoesNotAffectDelayedRecipient(string? replacement)
    {
        var cluster = Guid.NewGuid(); var secret = FrameworkIO.RandomBytes(32);
        await using var a = new TestNode(cluster, secret, "A"); await using var b = new TestNode(cluster, secret, "B");
        await a.InitializeAsync(true); await b.InitializeAsync(); await b.Store.RememberPeerAsync(await a.Store.GetNodeInfoAsync(), "127.0.0.1");
        var source = Path.Combine(a.Options.DataDirectory, "report.txt"); await FrameworkIO.WriteTextAsync(source, "original");
        var file = await Files(a).ImportLocalAsync(source);
        if (replacement is null) File.Delete(source); else await FrameworkIO.WriteTextAsync(source, replacement);
        var senderCopy = await Files(a).PrepareOpenAsync(file); await FrameworkIO.WriteTextAsync(senderCopy, "Sender edited in Word/Excel");
        var received = await Files(b).PrepareOpenAsync(file);
        Assert.Equal("original", await FrameworkIO.ReadTextAsync(received));
        await FrameworkIO.WriteTextAsync(received, "Receiver edits");
        Assert.Equal("original", await FrameworkIO.ReadTextAsync(await Files(b).DownloadAsync(file)));
        Assert.Equal("Receiver edits", await FrameworkIO.ReadTextAsync(await Files(b).PrepareOpenAsync(file)));
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DamagedOrMissingBlobAutomaticallyRecoversFromUnchangedSource(bool delete)
    {
        var cluster = Guid.NewGuid(); var secret = FrameworkIO.RandomBytes(32);
        await using var a = new TestNode(cluster, secret, "A"); await using var b = new TestNode(cluster, secret, "B");
        await a.InitializeAsync(); await b.InitializeAsync();
        var source = Path.Combine(a.Options.DataDirectory, "report.txt"); await FrameworkIO.WriteTextAsync(source, "original");
        var file = await Files(a).ImportLocalAsync(source); var blob = (await Files(a).GetLocalPathAsync(file.Sha256))!;
        if (delete) File.Delete(blob); else await FrameworkIO.WriteTextAsync(blob, "tampered");
        // A fresh host must recover using persisted source information, without reimporting.
        await using var restarted = new TestNode(cluster, secret, "A", a.Options.DataDirectory);
        await restarted.InitializeAsync(true); await b.Store.RememberPeerAsync(await restarted.Store.GetNodeInfoAsync(), "127.0.0.1");
        Assert.Equal("original", await FrameworkIO.ReadTextAsync(await Files(b).PrepareOpenAsync(file)));
        Assert.Equal("original", await FrameworkIO.ReadTextAsync(blob));
        Assert.Empty(Directory.GetFiles(Path.Combine(a.Options.DataDirectory, "Attachments"), "*.part", SearchOption.AllDirectories));
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacyAttachmentRecoversOnlyFromUnchangedOpenCopy(bool edited)
    {
        await using var node = new TestNode(Guid.NewGuid(), FrameworkIO.RandomBytes(32), "A"); await node.InitializeAsync();
        var source = Path.Combine(node.Options.DataDirectory, "report.txt"); await FrameworkIO.WriteTextAsync(source, "original");
        var file = await Files(node).ImportLocalAsync(source);
        await using var other = new TestNode(node.Options.ClusterId, node.Options.ClusterSecret, "B"); await other.InitializeAsync();
        await node.Store.RememberPeerAsync(await other.Store.GetNodeInfoAsync(), "127.0.0.1");
        var conversation = await node.Store.OpenDirectAsync((await other.Store.GetIdentityAsync()).UserId);
        await node.Host.Services.GetRequiredService<IDistributedStore>().SendToConversationAsync(conversation, "File", attachments: [file]);
        var open = await Files(node).PrepareOpenAsync(file); var blob = (await Files(node).GetLocalPathAsync(file.Sha256))!;
        File.Delete(blob + ".source.json"); File.Delete(source);
        await FrameworkIO.WriteTextAsync(blob, "tampered");
        if (edited) await FrameworkIO.WriteTextAsync(open, "modified");
        var availability = await node.Host.Services.GetRequiredService<PeerFileTransferService>().HasFileAsync(file.Sha256, default);
        Assert.Equal(!edited, availability.Available);
        if (!edited) Assert.Equal("original", await FrameworkIO.ReadTextAsync(await Files(node).DownloadAsync(file)));
        else Assert.Null(await Files(node).GetLocalPathAsync(file.Sha256));
        Assert.Equal(edited ? "modified" : "original", await FrameworkIO.ReadTextAsync(open));
    }
    [Fact]
    public async Task VerifiedSourceCannotBeEditedUntilTransferHandleIsClosed()
    {
        await using var node = new TestNode(Guid.NewGuid(), FrameworkIO.RandomBytes(32), "A"); await node.InitializeAsync();
        var source = Path.Combine(node.Options.DataDirectory, "report.txt"); await FrameworkIO.WriteTextAsync(source, "original");
        var file = await Files(node).ImportLocalAsync(source); var blob = (await Files(node).GetLocalPathAsync(file.Sha256))!;
        using (var stream = await node.Host.Services.GetRequiredService<PeerFileTransferService>().OpenVerifiedLocalAsync(file.Sha256, default))
        {
            Assert.NotNull(stream); Assert.Equal(0, stream.Position);
            Assert.Throws<IOException>(() => { using var writer = new FileStream(blob, FileMode.Open, FileAccess.Write, FileShare.ReadWrite); });
            Assert.Equal(file.Sha256, (await Files(node).ImportLocalAsync(source)).Sha256);
        }
        await FrameworkIO.WriteTextAsync(blob, "tampered");
    }
    [Fact]
    public async Task CancellationDuringStreamingRemovesPartialDownload()
    {
        var cluster = Guid.NewGuid(); var secret = FrameworkIO.RandomBytes(32);
        await using var a = new TestNode(cluster, secret, "A"); await using var b = new TestNode(cluster, secret, "B");
        await a.InitializeAsync(true); await b.InitializeAsync(); await b.Store.RememberPeerAsync(await a.Store.GetNodeInfoAsync(), "127.0.0.1");
        var source = Path.Combine(a.Options.DataDirectory, "large.bin"); await FrameworkIO.WriteBytesAsync(source, FrameworkIO.RandomBytes(4 * 1024 * 1024)); var metadata = await Files(a).ImportLocalAsync(source);
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Files(b).PrepareOpenAsync(metadata, new CaptureProgress(p => { if (p.Phase == AttachmentPhase.Downloading && p.Completed > 0) cancel.Cancel(); }), cancel.Token));
        Assert.Null(await Files(b).GetLocalPathAsync(metadata.Sha256)); Assert.Empty(Directory.GetFiles(Path.Combine(b.Options.DataDirectory, "Attachments"), "*.part", SearchOption.AllDirectories));
    }
    [Fact]
    public async Task HashPathTraversalAndMissingSourceAreRejected()
    {
        await using var node = new TestNode(Guid.NewGuid(), FrameworkIO.RandomBytes(32), "A"); await node.InitializeAsync();
        await Assert.ThrowsAsync<ArgumentException>(() => Files(node).GetLocalPathAsync("../../cluster.json"));
        var metadata = new AttachmentDto(Guid.NewGuid(), Guid.NewGuid(), "missing.txt", "text/plain", 10, new string('a', 64));
        await Assert.ThrowsAsync<InvalidDataException>(() => Files(node).DownloadAsync(metadata));
        await Assert.ThrowsAsync<IOException>(() => Files(node).DownloadAsync(metadata with { FileKey = Convert.ToBase64String(FrameworkIO.RandomBytes(32)) }));
    }
    private sealed class CaptureProgress(Action<FileProgress>? action = null) : IProgress<FileProgress>
    {
        public FileProgress? Last { get; private set; }
        public void Report(FileProgress value) { Last = value; action?.Invoke(value); }
    }
}
