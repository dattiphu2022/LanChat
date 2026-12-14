using System.Drawing;
using System.Reflection;
using System.Windows.Forms;
using LanChat.Application;
using LanChat.Infrastructure;
using LanChat.WinForms.Controls;
using LanChat.WinForms.Forms;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LanChat.Tests;

public sealed partial class WindowsUiTests
{
    [Fact]
    public Task RemoteEntryAndArmedControlsFitNarrowPrivateChatWithoutExposingGroupControl() => OnUi(host =>
    {
        using var chat = new ChatViewControl { Dock = DockStyle.None, Bounds = new Rectangle(0, 0, 315, 360) };
        host.Controls.Add(chat);
        chat.SetRemoteAvailable(false);
        var entry = Children(chat).OfType<IconButton>().Single(b => b.AccessibleName == "Điều khiển từ xa");
        var folders = Children(chat).OfType<IconButton>().Single(b => b.AccessibleName == "Các thư mục luôn được chia sẻ");
        Assert.False(entry.Visible);
        Assert.False(folders.Visible);
        var remoteRequests = 0; var folderRequests = 0;
        chat.RemoteActionsRequested += () => remoteRequests++;
        chat.SharedFolderActionsRequested += () => folderRequests++;
        chat.SetRemoteAvailable(true);
        chat.SetSharedFoldersAvailable(true, 2, 1);
        chat.PerformLayout();
        Assert.True(entry.Visible && folders.Visible);
        Assert.Same(entry.Parent, folders.Parent);
        Assert.True(entry.Parent!.ClientRectangle.Contains(entry.Bounds) && entry.Parent.ClientRectangle.Contains(folders.Bounds),
            $"Tools clipped: header {entry.Parent.ClientRectangle}, remote {entry.Bounds}, folders {folders.Bounds}; DPI {chat.LayoutDpi()}");
        Assert.False(entry.Bounds.IntersectsWith(folders.Bounds));
        Assert.Equal("", entry.Text);
        Assert.Equal("", folders.Text);
        var composer = Children(chat).OfType<ChatInputControl>().Single();
        var composerBounds = composer.Bounds;
        entry.PerformClick();
        folders.PerformClick();
        Assert.Equal(1, remoteRequests);
        Assert.Equal(1, folderRequests);
        Assert.Equal(composerBounds, composer.Bounds);
        Assert.DoesNotContain(Children(chat), control => control is SharedFoldersPanel or CheckBox ||
            control.Text == "Điều khiển máy khác" || control.Text == "Chỉ xem màn hình");
        Assert.True(folders.ShowBadge);
        Assert.Contains("1 đã ghim", folders.AccessibleDescription);
        chat.SetRemoteArmed(true, true);
        var accent = entry.ForeColor;
        chat.SetRemoteArmed(true, false);
        Assert.NotEqual(accent, entry.ForeColor);
        Assert.True(entry.ShowBadge);
        Assert.StartsWith("Đang cho phép", entry.AccessibleDescription);
        chat.SetRemoteArmed(false, false);
        Assert.False(entry.ShowBadge);
        chat.SetRemoteAvailable(false);
        chat.SetSharedFoldersAvailable(false);
        Assert.False(entry.Visible);
        Assert.False(folders.Visible);
        return Task.CompletedTask;
    });

    [Fact]
    public Task RemoteViewerKeepsStopVisibleAndRestoresBoundsAfterFullscreen() => OnUi(host =>
    {
        using var viewer = new RemoteScreenViewer("Máy kiểm thử") { Opacity = 0 };
        viewer.Show(host);
        var original = viewer.Bounds;
        var originalBorder = viewer.FormBorderStyle;
        Button(viewer, "Toàn màn hình").PerformClick();
        Assert.Equal(FormBorderStyle.None, viewer.FormBorderStyle);
        Assert.Equal(Screen.FromControl(viewer).Bounds, viewer.Bounds);
        Assert.True(Button(viewer, "Dừng xem").Visible);
        Assert.True(viewer.ClientRectangle.Contains(Button(viewer, "Thoát toàn màn hình").Parent!.Bounds));
        Button(viewer, "Thoát toàn màn hình").PerformClick();
        Assert.Equal(originalBorder, viewer.FormBorderStyle);
        Assert.Equal(original, viewer.Bounds);
        return Task.CompletedTask;
    });

    [Fact]
    public Task RemoteViewerChatSendsAndReceivesInSameConversationAndKeepsDraft() => OnUi(async host =>
    {
        var cluster = Guid.NewGuid();
        var secret = FrameworkIO.RandomBytes(32);
        await using var left = new TestNode(cluster, secret, "Trợ giúp");
        await using var right = new TestNode(cluster, secret, "Người chia sẻ");
        await left.InitializeAsync();
        await right.InitializeAsync();
        var me = await left.Store.GetNodeInfoAsync();
        var other = await right.Store.GetNodeInfoAsync();
        await left.Store.RememberPeerAsync(other, "127.0.0.1");
        await right.Store.RememberPeerAsync(me, "127.0.0.1");
        var conversation = await left.Store.OpenDirectAsync(other.User.Id);
        var sender = left.Host.Services.GetRequiredService<IDistributedStore>();
        var receiver = right.Host.Services.GetRequiredService<IDistributedStore>();
        using var main = ActivatorUtilities.CreateInstance<MainForm>(left.Host.Services, new EmptyScanner(),
            new ChatImageService(left.Host.Services.GetRequiredService<IFileTransferService>()));
        main.EmbedInWorkspace((_, _, _, _) => { }, () => true);
        host.Controls.Add(main); main.Show();
        await main.StartViewAsync();
        await main.SelectConversationAsync(conversation);

        // Two real synthetic stores and the regular registered send/replication path, no screen capture or input injection.
        var configure = typeof(MainForm).GetMethod("ConfigureRemoteViewerChat", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var input = new RemoteInputViewer();
        using var viewer = new RemoteScreenViewer("Người chia sẻ", input) { Opacity = 0 };
        configure.Invoke(main, [viewer, conversation]);
        viewer.Show(host);
        await viewer.RenderAsync(new(4, 4, new byte[64]), CancellationToken.None);
        Button(viewer, "Mở chat").PerformClick();
        var pane = Children(viewer).OfType<RemoteViewerChatPanel>().Single();
        var editor = Children(pane).OfType<PromptTextBox>().Single();
        var history = Children(pane).OfType<RichTextBox>().Single();
        Assert.True(pane.Visible);
        Assert.True(pane.Left > Children(viewer).OfType<PictureBox>().Single().Left);
        editor.Text = "  Tin từ cửa sổ hỗ trợ  ";
        Button(viewer, "Thu chat").PerformClick();
        Assert.False(pane.Visible);
        Button(viewer, "Mở chat").PerformClick();
        Assert.Equal("  Tin từ cửa sổ hỗ trợ  ", editor.Text);

        Button(viewer, "Toàn màn hình").PerformClick();
        Assert.True(pane.Visible && Button(pane, "Gửi").Visible);
        Button(pane, "Gửi").PerformClick();
        await Until(() => editor.TextLength == 0 && history.Text.Contains("Tin từ cửa sổ hỗ trợ"));
        var queued = Assert.Single(await left.Store.GetMessagesAsync(conversation));
        Assert.Equal("Tin từ cửa sổ hỗ trợ", queued.Text);
        var ownEvents = await sender.GetEventRangeAsync(new(me.NodeId, 0));
        await receiver.ImportEventsAsync(ownEvents);
        Assert.Contains(await right.Store.GetMessagesAsync(conversation), m => m.Id == queued.Id);
        var reply = await right.Store.SaveOutgoingAsync(me.User.Id, "Đã nhận ở máy bên kia");
        Assert.Equal(conversation, reply.ConversationId);
        await sender.ImportEventsAsync(await receiver.GetEventRangeAsync(new(other.NodeId, 0)));
        await Until(() => history.Text.Contains("Đã nhận ở máy bên kia"));

        editor.Text = "Giữ bản nháp sau khi đóng";
        viewer.Close();
        using var reopened = new RemoteScreenViewer("Người chia sẻ") { Opacity = 0 };
        configure.Invoke(main, [reopened, conversation]);
        reopened.Show(host);
        Button(reopened, "Mở chat").PerformClick();
        var reopenedEditor = Children(reopened).OfType<PromptTextBox>().Single();
        Assert.Equal("Giữ bản nháp sau khi đóng", reopenedEditor.Text);

        // Even if a stale viewer were still visible while the user navigates away, it cannot send to the new chat.
        await main.SelectConversationAsync(Guid.NewGuid());
        Button(reopened, "Gửi").PerformClick();
        await Until(() => Children(reopened).OfType<Label>().Any(l => l.Text.Contains("Chưa gửi được")));
        Assert.Equal("Giữ bản nháp sau khi đóng", reopenedEditor.Text);
        Assert.Equal(2, (await left.Store.GetMessagesAsync(conversation)).Count);
    });
}
