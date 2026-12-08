using System.Net;
using System.Net.Sockets;
using System.Diagnostics;
using System.Runtime.InteropServices;
using LanChat.Application;
using LanChat.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace LanChat.Tests;

public sealed class SharedFolderTests
{
    private static ISharedFolderService Folders(TestNode node) => node.Host.Services.GetRequiredService<ISharedFolderService>();
    private static IDistributedStore Events(TestNode node) => node.Host.Services.GetRequiredService<IDistributedStore>();
    private static string Source(TestNode owner) => Path.Combine(Path.GetDirectoryName(owner.Options.DataDirectory)!, Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task RefreshPublishesEntireTreeAndKeepsLastGenerationOnCancellationAndOffline()
    {
        var cluster = Guid.NewGuid(); var secret = FrameworkIO.RandomBytes(32);
        await using var a = new TestNode(cluster, secret, "Owner");
        await using var b = new TestNode(cluster, secret, "Recipient");
        await a.InitializeAsync(); await b.InitializeAsync();
        var peerA = await a.Store.GetNodeInfoAsync();
        var peerB = await b.Store.GetNodeInfoAsync();
        await a.Store.RememberPeerAsync(peerB, "127.0.0.1");
        await b.Store.RememberPeerAsync(peerA, "127.0.0.1");
        var conversation = await a.Store.OpenDirectAsync(peerB.User.Id);
        var source = Source(a);
        Directory.CreateDirectory(Path.Combine(source, "Rỗng"));
        File.WriteAllText(Path.Combine(source, "sửa.txt"), "trước");
        File.WriteAllText(Path.Combine(source, "đổi tên.txt"), "giữ nội dung");
        File.WriteAllText(Path.Combine(source, "xóa.txt"), "bỏ");
        await Folders(a).ShareAsync(conversation, source);
        var notices = await Events(a).GetEventRangeAsync(new(peerA.NodeId, 0));
        Assert.All(notices.Events, item => Assert.DoesNotContain(source, item.PayloadJson));
        await Events(b).ImportEventsAsync(notices);
        var share = Assert.Single(await Folders(b).ListAsync(conversation));
        Assert.Null(share.UpdatedAt);
        Assert.Equal(SharedFolderOpenStatus.NotDownloaded, (await Folders(b).OpenAsync(conversation, share.Id)).Status);
        await Folders(b).SetPinnedAsync(conversation, share.Id, true);
        Assert.False(Assert.Single(await Folders(a).ListAsync(conversation)).IsPinned);
        await a.Host.StartAsync();

        var first = await Folders(b).OpenAsync(conversation, share.Id);
        Assert.Equal(SharedFolderOpenStatus.Updated, first.Status);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(first.Path!, "Rỗng")));
        Assert.True(File.GetAttributes(first.Path!).HasFlag(FileAttributes.ReadOnly));
        Assert.True(File.GetAttributes(Path.Combine(first.Path!, "Rỗng")).HasFlag(FileAttributes.ReadOnly));
        Assert.True(File.GetAttributes(Path.Combine(first.Path!, "sửa.txt")).HasFlag(FileAttributes.ReadOnly));
        Assert.Throws<UnauthorizedAccessException>(() => { using var write = File.OpenWrite(Path.Combine(first.Path!, "sửa.txt")); });
        Assert.False(File.GetAttributes(Path.Combine(source, "sửa.txt")).HasFlag(FileAttributes.ReadOnly));
        File.WriteAllText(Path.Combine(source, "sửa.txt"), "sau");
        File.Move(Path.Combine(source, "đổi tên.txt"), Path.Combine(source, "tên mới.txt"));
        File.Delete(Path.Combine(source, "xóa.txt"));
        var bytes = FrameworkIO.RandomBytes(2 * 1024 * 1024);
        File.WriteAllBytes(Path.Combine(source, "thêm.bin"), bytes);

        using var cancel = new CancellationTokenSource();
        var report = new InlineProgress(p => { if (p.Phase == AttachmentPhase.Downloading && p.Completed > 0) cancel.Cancel(); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Folders(b).OpenAsync(conversation, share.Id, report, cancel.Token));
        Assert.Equal("trước", File.ReadAllText(Path.Combine(first.Path!, "sửa.txt")));
        Assert.Equal(first.UpdatedAt, Assert.Single(await Folders(b).ListAsync(conversation)).UpdatedAt);

        var next = await Folders(b).OpenAsync(conversation, share.Id);
        Assert.Equal(SharedFolderOpenStatus.Updated, next.Status);
        Assert.Equal("sau", File.ReadAllText(Path.Combine(next.Path!, "sửa.txt")));
        Assert.Equal("giữ nội dung", File.ReadAllText(Path.Combine(next.Path!, "tên mới.txt")));
        Assert.False(File.Exists(Path.Combine(next.Path!, "đổi tên.txt")));
        Assert.False(File.Exists(Path.Combine(next.Path!, "xóa.txt")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(next.Path!, "Rỗng")));
        Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(next.Path!, "thêm.bin")));
        Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(source, "thêm.bin")));

        await a.Host.StopAsync();
        await using var restarted = new TestNode(cluster, secret, "Recipient", b.Options.DataDirectory);
        await restarted.InitializeAsync(true);
        var saved = Assert.Single(await Folders(restarted).ListAsync(conversation));
        Assert.True(saved.IsPinned);
        Assert.Equal(next.UpdatedAt, saved.UpdatedAt);
        var offline = await Folders(restarted).OpenAsync(conversation, share.Id);
        Assert.Equal(SharedFolderOpenStatus.Cached, offline.Status);
        Assert.Equal(next.Path, offline.Path);
        Assert.Empty(await Folders(restarted).ListAsync(Guid.NewGuid()));

        var edited = Path.Combine(next.Path!, "sửa.txt");
        File.SetAttributes(edited, File.GetAttributes(edited) & ~FileAttributes.ReadOnly);
        File.WriteAllText(edited, "sai"); // Same length, different SHA-256.
        File.SetAttributes(edited, File.GetAttributes(edited) | FileAttributes.ReadOnly);
        var changed = await Folders(restarted).OpenAsync(conversation, share.Id);
        Assert.Equal(SharedFolderOpenStatus.CachedChanged, changed.Status);
        Assert.Equal(next.Path, changed.Path);
        Assert.Equal(next.UpdatedAt, changed.UpdatedAt);
        var database = restarted.Host.Services.GetRequiredService<ChatDatabase>();
        using (var db = database.Open())
            db.Execute("UPDATE SharedFolderGenerations SET Fingerprint=NULL WHERE Id=$0", Guid.Parse(Path.GetFileName(next.Path)));
        var older = await Folders(restarted).OpenAsync(conversation, share.Id);
        Assert.Equal(SharedFolderOpenStatus.CachedUnverified, older.Status);
        Assert.Equal(next.Path, older.Path);
        Assert.Equal("sai", File.ReadAllText(edited));
        Assert.Equal("sau", File.ReadAllText(Path.Combine(source, "sửa.txt")));
    }

    [Fact]
    public async Task RevokedCopyIsRetriedAfterTheLocalReadHandleCloses()
    {
        var cluster = Guid.NewGuid(); var secret = FrameworkIO.RandomBytes(32);
        await using var a = new TestNode(cluster, secret, "Owner");
        await using var b = new TestNode(cluster, secret, "Recipient");
        await a.InitializeAsync(true); await b.InitializeAsync();
        var peerA = await a.Store.GetNodeInfoAsync();
        var peerB = await b.Store.GetNodeInfoAsync();
        await a.Store.RememberPeerAsync(peerB, "127.0.0.1"); await b.Store.RememberPeerAsync(peerA, "127.0.0.1");
        var conversation = await a.Store.OpenDirectAsync(peerB.User.Id);
        var source = Source(a); Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "note.txt"), "original");
        await Folders(a).ShareAsync(conversation, source);
        await Events(b).ImportEventsAsync(await Events(a).GetEventRangeAsync(new(peerA.NodeId, 0)));
        var share = Assert.Single(await Folders(b).ListAsync(conversation));
        var opened = await Folders(b).OpenAsync(conversation, share.Id);
        Assert.Equal(SharedFolderOpenStatus.Updated, opened.Status);
        var local = Path.Combine(opened.Path!, "note.txt");
        Assert.True(Folders(b).CanLaunch(conversation, share.Id, opened.Path!));
        using (var blocking = new FileStream(local, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await Folders(a).RevokeAsync(conversation, share.Id);
            await Events(b).ImportEventsAsync(await Events(a).GetEventRangeAsync(new(peerA.NodeId, 0)));
            var service = b.Host.Services.GetRequiredService<SharedFolderService>();
            Assert.True(await service.CleanupAsync(default));
            await b.Host.StartAsync();
            Assert.Empty(await Folders(b).ListAsync(conversation));
            await Task.Delay(1300);
            Assert.True(File.Exists(local));
            Assert.False(Folders(b).CanLaunch(conversation, share.Id, opened.Path!));
            Assert.True(File.GetAttributes(local).HasFlag(FileAttributes.ReadOnly));
        }
        await TestNode.WaitUntilAsync(() => Task.FromResult(!Directory.Exists(opened.Path)), 10);
        Assert.Equal("original", File.ReadAllText(Path.Combine(source, "note.txt")));
    }

    [Fact]
    public async Task SignedRevocationWinsOverReplayAndDeletesOnlyManagedCopy()
    {
        var cluster = Guid.NewGuid(); var secret = FrameworkIO.RandomBytes(32);
        await using var a = new TestNode(cluster, secret, "Owner");
        await using var b = new TestNode(cluster, secret, "Recipient");
        await a.InitializeAsync(true); await b.InitializeAsync();
        var peerA = await a.Store.GetNodeInfoAsync();
        var peerB = await b.Store.GetNodeInfoAsync();
        await a.Store.RememberPeerAsync(peerB, "127.0.0.1"); await b.Store.RememberPeerAsync(peerA, "127.0.0.1");
        var conversation = await a.Store.OpenDirectAsync(peerB.User.Id);
        var source = Source(a);
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "note.txt"), "original");
        await Folders(a).ShareAsync(conversation, source);
        var grant = await Events(a).GetEventRangeAsync(new(peerA.NodeId, 0));
        await Events(b).ImportEventsAsync(grant);
        var share = Assert.Single(await Folders(b).ListAsync(conversation));
        var opened = await Folders(b).OpenAsync(conversation, share.Id);
        Assert.Equal(SharedFolderOpenStatus.Updated, opened.Status);

        File.WriteAllText(Path.Combine(source, "new.txt"), "new");
        using var release = new ManualResetEventSlim();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var prepared = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var inFlight = Folders(b).OpenAsync(conversation, share.Id, new InlineProgress(progress =>
        {
            if (progress is { Phase: AttachmentPhase.Downloading, Completed: > 0 })
            {
                prepared.TrySetResult(true);
                release.Wait(deadline.Token);
            }
        }), deadline.Token);
        try
        {
            using var signal = deadline.Token.Register(() => prepared.TrySetCanceled());
            await prepared.Task;
            await Folders(a).RevokeAsync(conversation, share.Id, deadline.Token);
        }
        finally { release.Set(); }
        var interrupted = await inFlight;
        Assert.Equal(SharedFolderOpenStatus.Cached, interrupted.Status);
        Assert.Equal(opened.Path, interrupted.Path);
        Assert.False(File.Exists(Path.Combine(opened.Path!, "new.txt")));
        // The owner denies a fresh authenticated request even before the notice arrives.
        Assert.Equal(SharedFolderOpenStatus.Revoked, (await Folders(b).OpenAsync(conversation, share.Id)).Status);
        Assert.False(Directory.Exists(opened.Path));
        Assert.Equal("original", File.ReadAllText(Path.Combine(source, "note.txt")));
        var all = await Events(a).GetEventRangeAsync(new(peerA.NodeId, 0));
        var revoke = all.Events.Except(grant.Events).Single(item => item.ConversationId == conversation);
        await Events(b).ImportEventsAsync(new([revoke]));
        await Events(b).ImportEventsAsync(grant);
        Assert.Empty(await Folders(b).ListAsync(conversation));
    }

    [Fact]
    public async Task SourceRejectsWrongChatThirdDeviceAndProofFromAnotherSession()
    {
        var cluster = Guid.NewGuid(); var secret = FrameworkIO.RandomBytes(32);
        await using var a = new TestNode(cluster, secret, "Owner");
        await using var b = new TestNode(cluster, secret, "Recipient");
        await using var c = new TestNode(cluster, secret, "Other");
        await a.InitializeAsync(true); await b.InitializeAsync(); await c.InitializeAsync();
        var owner = await a.Store.GetNodeInfoAsync();
        var intended = await b.Store.GetNodeInfoAsync();
        var outsider = await c.Store.GetNodeInfoAsync();
        await a.Store.RememberPeerAsync(intended, "127.0.0.1"); await a.Store.RememberPeerAsync(outsider, "127.0.0.1");
        var conversation = await a.Store.OpenDirectAsync(intended.User.Id);
        var source = Source(a); Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "private.txt"), "private");
        await Folders(a).ShareAsync(conversation, source);
        var share = Assert.Single(await Folders(a).ListAsync(conversation));
        var events = await Events(a).GetEventRangeAsync(new(owner.NodeId, 0));
        await Events(c).ImportEventsAsync(events);
        Assert.Empty(await Folders(c).ListAsync(conversation));
        var wrong = await RejectAsync(b, intended, Guid.NewGuid(), null);
        await RejectAsync(b, intended, conversation, wrong);
        await RejectAsync(c, outsider, conversation, null);

        async Task<SharedFolderService.Signed<SharedFolderService.Transcript>> RejectAsync(TestNode caller, NodeInfoDto identity, Guid chat,
            SharedFolderService.Signed<SharedFolderService.Transcript>? replay)
        {
            using var timed = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var client = new TcpClient();
            using var abort = timed.Token.Register(client.Close);
            await client.ConnectAsync(IPAddress.Loopback, owner.ServicePort, timed.Token);
            var wire = caller.Host.Services.GetRequiredService<WireProtocol>();
            var signer = caller.Host.Services.GetRequiredService<ChatStore>();
            using var stream = await caller.Host.Services.GetRequiredService<ClusterTls>().ConnectAsync(client.GetStream(), timed.Token);
            var request = Guid.NewGuid();
            await WireProtocol.WriteAsync(stream, wire.Encode(identity.NodeId, SharedFolderService.ReadRequest,
                new SharedFolderService.Hello(chat, share.Id.ShareId, owner.NodeId, identity.NodeId, identity.User.Id), request), timed.Token);
            var frame = await wire.ReadTcpResponseAsync(stream, identity.NodeId, request, "SharedFolderChallenge", timed.Token, owner.NodeId);
            var challenge = WireProtocol.Payload<SharedFolderService.Signed<SharedFolderService.Transcript>>(frame).Body;
            var proof = new SharedFolderService.Signed<SharedFolderService.Transcript>(challenge, signer.SignSharedFolder("proof", challenge));
            var proofId = Guid.NewGuid();
            await WireProtocol.WriteAsync(stream, wire.Encode(identity.NodeId, "SharedFolderProof", replay ?? proof, proofId), timed.Token);
            await Assert.ThrowsAnyAsync<IOException>(() => wire.ReadTcpResponseAsync(stream, identity.NodeId,
                proofId, "SharedFolderReady", timed.Token, owner.NodeId));
            return proof;
        }
    }

    [Fact]
    public void CheckedFolderPathsRejectEscapeAndHardLinks()
    {
        var root = Path.Combine(Path.GetTempPath(), "LanChat.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var outside = Path.Combine(root, "external.txt");
        File.WriteAllText(outside, "external");
        var share = Path.Combine(root, "shared"); Directory.CreateDirectory(share);
        var link = Path.Combine(share, "link.txt");
        Assert.True(CreateHardLink(link, outside, IntPtr.Zero));
        Assert.Throws<IOException>(() => SharedFolderPaths.Read(link));
        Assert.Throws<InvalidDataException>(() => SharedFolderPaths.Child(share, "../external.txt"));
        Assert.Throws<InvalidDataException>(() => SharedFolderPaths.Child(share, "ADS.txt:secret"));
        Assert.Equal("external", File.ReadAllText(outside));
    }

    [Fact]
    public void CheckedFolderPathsRejectJunctionsWithoutDeletingTheirTargets()
    {
        var root = Path.Combine(Path.GetTempPath(), "LanChat.Tests", Guid.NewGuid().ToString("N"));
        var outside = Path.Combine(root, "outside");
        var cache = Path.Combine(root, "cache");
        Directory.CreateDirectory(outside); Directory.CreateDirectory(cache);
        var secret = Path.Combine(outside, "note.txt");
        File.WriteAllText(secret, "outside");
        var junction = Path.Combine(cache, "junction");
        var executable = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        using var create = Process.Start(new ProcessStartInfo(executable, $"/d /c mklink /J \"{junction}\" \"{outside}\"")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
        Assert.True(create.WaitForExit(5000) && create.ExitCode == 0);
        try
        {
            Assert.Throws<IOException>(() => SharedFolderPaths.OpenDirectory(junction));
            Assert.False(SharedFolderPaths.TryDeleteTree(cache));
            Assert.Equal("outside", File.ReadAllText(secret));
        }
        finally { Directory.Delete(junction, recursive: false); }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLink(string name, string existing, IntPtr reserved);

    private sealed class InlineProgress(Action<FileProgress> report) : IProgress<FileProgress>
    {
        public void Report(FileProgress value) => report(value);
    }
}
