using System.Windows.Forms;
using LanChat.Application;
using LanChat.WinForms.Controls;
using LanChat.WinForms.Forms;
using Xunit;

namespace LanChat.Tests;

public sealed partial class WindowsUiTests
{
    [Fact]
    public Task ChatToolFolderPopupKeepsPinnedShortcutsAndExistingActions() => OnUi(host =>
    {
        var conversation = Guid.NewGuid();
        var owner = Guid.NewGuid();
        var pinned = new SharedFolder(new(owner, Guid.NewGuid()), conversation, "Đã ghim", false, true, DateTimeOffset.Now);
        var own = new SharedFolder(new(owner, Guid.NewGuid()), conversation, "Của tôi", true, false, null);
        using var dialog = new SharedFoldersDialog(conversation, "Máy kiểm thử") { Opacity = 0 };
        var actions = new List<(SharedFolder Folder, SharedFolderCommand Command)>();
        dialog.Panel.CommandRequested += (folder, action) => actions.Add((folder, action));
        Guid? shared = null;
        dialog.Panel.ShareRequested += chat => shared = chat;
        dialog.Panel.Bind(conversation, [own, pinned]);
        dialog.Show(host);
        var list = Children(dialog).OfType<ListBox>().Single();
        Assert.Equal(pinned, Assert.IsType<SharedFoldersPanel.FolderRow>(list.Items[0]).Folder);
        Button(dialog, "Chia sẻ thư mục").PerformClick();
        Assert.Equal(conversation, shared);
        Children(dialog).OfType<Button>().Single(b => b.AccessibleName == "Mở thư mục đã ghim Đã ghim").PerformClick();
        Button(dialog, "Dọn bản tải").PerformClick();
        Assert.False(Button(dialog, "Ngừng chia sẻ").Visible);
        Button(dialog, "Bỏ ghim").PerformClick();
        list.SelectedIndex = 1;
        Assert.False(Button(dialog, "Dọn bản tải").Visible);
        Button(dialog, "Ngừng chia sẻ").PerformClick();
        Button(dialog, "Ghim").PerformClick();
        Assert.Equal(new[] { (pinned, SharedFolderCommand.Open), (pinned, SharedFolderCommand.Clear),
            (pinned, SharedFolderCommand.Pin), (own, SharedFolderCommand.Revoke), (own, SharedFolderCommand.Pin) }, actions);
        Assert.True(host.Enabled);
        Assert.Null(UiInteraction.ForegroundDialog(host));
        Button(dialog, "Đóng").PerformClick();
        Assert.True(dialog.IsDisposed);
        return Task.CompletedTask;
    });
}
