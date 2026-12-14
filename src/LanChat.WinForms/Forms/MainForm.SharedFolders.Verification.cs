#if DEBUG
using LanChat.Application;
using LanChat.Domain;
using LanChat.WinForms.Controls;

namespace LanChat.WinForms.Forms;

public sealed partial class MainForm
{
    private async Task<Guid> CreateSharedFolderVerificationGroupAsync(Guid local, Guid other, bool owner, CancellationToken ct)
    {
        if (owner)
        {
            var command = new ControlCommand(Guid.NewGuid(), ControlCommandType.GroupCreated, local, Guid.NewGuid(),
                "Nhóm kiểm thử phạm vi thư mục", Members: [local, other]);
            while (!(await Consensus.ProposeAsync(command, ct)).Success) await Task.Delay(250, ct);
        }
        while (true)
        {
            var groups = await Distributed.GetGroupsAsync(ct);
            if (groups.FirstOrDefault(group => group.Name == "Nhóm kiểm thử phạm vi thư mục") is { } group) return group.Id;
            await Task.Delay(100, ct);
        }
    }

    private async Task VerifySharedFoldersAsync(Guid direct, Guid group, bool owner, bool legacy, string report, CancellationToken ct)
    {
        const string first = "Kiểm thử thư mục chia sẻ 1";
        const string second = "Kiểm thử thư mục chia sẻ 2";
        const string done = "Kiểm thử thư mục chia sẻ hoàn tất";
        var folders = _sharedFolders ?? throw new InvalidOperationException("Thiếu dịch vụ thư mục chia sẻ.");
        await SelectConversationAsync(direct);
        await RefreshAsync();
        SharedFoldersPanel OpenTools()
        {
            Descendants(_chat).OfType<Button>().Single(button => button.AccessibleName == "Các thư mục luôn được chia sẻ").PerformClick();
            return _sharedFolderDialog?.Panel ?? throw new InvalidOperationException("Hộp thư mục chia sẻ không mở.");
        }
        var panel = OpenTools();
        Button ButtonNamed(string text) => Descendants(panel).OfType<Button>().Single(button => button.Text == text);
        async Task UntilAsync(Func<bool> condition)
        {
            while (!condition())
            {
                await Task.Delay(100, ct);
                await RefreshAsync();
            }
        }
        Task SignalAsync(string text) => Distributed.SendToConversationAsync(direct, text, ct: ct);

        if (owner)
        {
            var source = Path.Combine(Path.GetDirectoryName(report)!, "SharedFixture");
            Directory.CreateDirectory(Path.Combine(source, "Rỗng"));
            File.WriteAllText(Path.Combine(source, "ban.txt"), "ban đầu");
            File.WriteAllText(Path.Combine(source, "đổi.txt"), "đổi tên");
            File.WriteAllText(Path.Combine(source, "xóa.txt"), "xóa");
            SharedFolderPickerForVerification = () => source;
            try { Descendants(panel).OfType<Button>().Single(button => button.AccessibleName == "Chia sẻ thư mục").PerformClick(); }
            finally { SharedFolderPickerForVerification = null; }
            while ((await folders.ListAsync(direct, ct)).Length == 0) await Task.Delay(100, ct);
            if (legacy)
            {
                var notice = await WaitForMessageAsync(direct, m => m.SenderUserId == _localUser &&
                    m.Text.Contains("Cần phiên bản LanChat hỗ trợ"), ct);
                while ((await Distributed.GetMessageDetailsAsync(notice.Id, ct)).ReceivedCount == 0) await Task.Delay(100, ct);
                return;
            }
            await WaitForMessageAsync(direct, m => m.Text == first, ct);
            File.WriteAllText(Path.Combine(source, "ban.txt"), "cập nhật");
            File.Move(Path.Combine(source, "đổi.txt"), Path.Combine(source, "đã đổi.txt"));
            File.Delete(Path.Combine(source, "xóa.txt"));
            File.WriteAllText(Path.Combine(source, "mới.txt"), "tệp mới");
            await SignalAsync(second);
            await WaitForMessageAsync(direct, m => m.Text == done, ct);
            if (File.ReadAllText(Path.Combine(source, "ban.txt")) != "cập nhật" ||
                File.ReadAllText(Path.Combine(source, "mới.txt")) != "tệp mới")
                throw new InvalidDataException("Nội dung nguồn không đúng sau khi máy nhận mở.");
            return;
        }

        var list = Descendants(panel).OfType<ListBox>().Single();
        await UntilAsync(() => list.Items.Count == 1);
        if (list.Items[0] is not SharedFoldersPanel.FolderRow { Folder.UpdatedAt: null })
            throw new InvalidDataException("Ánh xạ phải hiện trước khi tải.");
        string? opened = null;
        SharedFolderOpenResult? openResult = null;
        SharedFolderOpenForVerification = path => { opened = path; return Task.CompletedTask; };
        SharedFolderResultForVerification = result => openResult = result;
        try
        {
            ButtonNamed("Mở").PerformClick();
            await UntilAsync(() => opened is not null || openResult is not null);
            if (opened is null || openResult?.Status != SharedFolderOpenStatus.Updated ||
                File.ReadAllText(Path.Combine(opened, "ban.txt")) != "ban đầu" || !Directory.Exists(Path.Combine(opened, "Rỗng")) ||
                !File.GetAttributes(opened).HasFlag(FileAttributes.ReadOnly) ||
                !File.GetAttributes(Path.Combine(opened, "ban.txt")).HasFlag(FileAttributes.ReadOnly))
                throw new InvalidDataException("Mở từ UI chưa tải đủ cây thư mục đầu tiên.");
            ButtonNamed("Ghim").PerformClick();
            await UntilAsync(() => Descendants(panel).OfType<Button>().Any(button => button.AccessibleName?.StartsWith("Mở thư mục đã ghim", StringComparison.Ordinal) == true));
            await SelectConversationAsync(group);
            if (_sharedFolderDialog is not null || panel.Visible)
                throw new InvalidOperationException("Ghim bị hiển thị sai cuộc chat.");
            await SelectConversationAsync(direct);
            panel = OpenTools();
            var pinned = Descendants(panel).OfType<Button>().Single(button => button.AccessibleName?.StartsWith("Mở thư mục đã ghim", StringComparison.Ordinal) == true);
            await SignalAsync(first);
            await WaitForMessageAsync(direct, m => m.Text == second, ct);
            opened = null; openResult = null;
            pinned.PerformClick();
            await UntilAsync(() => opened is not null || openResult is not null);
            if (opened is null || openResult?.Status != SharedFolderOpenStatus.Updated ||
                File.ReadAllText(Path.Combine(opened, "ban.txt")) != "cập nhật" || File.Exists(Path.Combine(opened, "xóa.txt")) ||
                !File.Exists(Path.Combine(opened, "đã đổi.txt")) || !File.Exists(Path.Combine(opened, "mới.txt")))
                throw new InvalidDataException("Mở từ hàng ghim chưa cập nhật thay đổi.");
            ButtonNamed("Bỏ ghim").PerformClick();
            await UntilAsync(() => !Descendants(panel).OfType<Button>().Any(button => button.AccessibleName?.StartsWith("Mở thư mục đã ghim", StringComparison.Ordinal) == true));
            await SignalAsync(done);
        }
        finally { SharedFolderOpenForVerification = null; SharedFolderResultForVerification = null; }
    }
}
#endif
