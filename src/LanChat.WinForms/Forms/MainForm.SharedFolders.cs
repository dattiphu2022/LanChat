using LanChat.Application;
using LanChat.Domain;
using LanChat.WinForms.Controls;
using Microsoft.Extensions.DependencyInjection;

namespace LanChat.WinForms.Forms;

public sealed partial class MainForm
{
    private ISharedFolderService? _sharedFolders;
    private CancellationTokenSource? _sharedFolderOpen;
    private Guid? _sharedFolderConversation;
    private long _sharedFolderRevision = -1;

#if DEBUG
    internal Func<string?>? SharedFolderPickerForVerification { get; set; }
    internal Func<string, Task>? SharedFolderOpenForVerification { get; set; }
    internal Action<SharedFolderOpenResult>? SharedFolderResultForVerification { get; set; }
#endif

    private void ConfigureSharedFolders()
    {
        _sharedFolders = _services.GetService<ISharedFolderService>();
        if (_sharedFolders is null) return;
        _chat.SharedFolders.ShareRequested += async id => await RunUiAsync(() => ShareFolderAsync(id), userOperation: true);
        _chat.SharedFolders.CommandRequested += async (folder, command) => await RunUiAsync(() => ManageSharedFolderAsync(folder, command), userOperation: true);
        VisibleChanged += (_, _) => { if (!Visible) _sharedFolderOpen?.Cancel(); };
    }

    private void ClearSharedFolders()
    {
        _sharedFolderOpen?.Cancel();
        _sharedFolderConversation = null;
        _sharedFolderRevision = -1;
        _chat.SharedFolders.Bind(null, []);
    }

    private async Task RefreshSharedFoldersAsync(ConversationSummary current)
    {
        if (_sharedFolders is null || current.Kind != ConversationKind.Direct) { ClearSharedFolders(); return; }
        var revision = _store.Revision;
        if (_sharedFolderConversation == current.Id && _sharedFolderRevision == revision) return;
        var folders = await _sharedFolders.ListAsync(current.Id, _lifetime.Token);
        if (IsDisposed || current.Id != _activeConversation) return;
        _chat.SharedFolders.Bind(current.Id, folders);
        _sharedFolderConversation = current.Id;
        _sharedFolderRevision = revision;
    }

    private bool IsCurrentSharedFolderChat(Guid id) =>
        !IsDisposed && _activeConversation == id && (_isSelectedNetwork?.Invoke() ?? true);

    private async Task ShareFolderAsync(Guid conversation)
    {
        if (_sharedFolders is null || !IsCurrentSharedFolderChat(conversation) ||
            _summaries.FirstOrDefault(item => item.Id == conversation) is not { Kind: ConversationKind.Direct } current) return;
        var path = PickSharedFolder(current.DisplayName);
        if (path is null || !IsCurrentSharedFolderChat(conversation)) return;
        await Task.Run(() => _sharedFolders.ShareAsync(conversation, path, _lifetime.Token), _lifetime.Token);
        await RefreshAsync();
    }

    private string? PickSharedFolder(string recipient)
    {
#if DEBUG
        if (SharedFolderPickerForVerification is { } pick) return pick();
#endif
        using var picker = new FolderPickerDialog { Title = "Chọn thư mục để chia sẻ chỉ đọc" };
        var owner = UiInteraction.Owner(this);
        if (picker.ShowDialog(owner) != DialogResult.OK || picker.SelectedPath is not string path) return null;
        var name = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar));
        var confirm = MessageBox.Show(owner, $"Chia sẻ thư mục “{name}” cho {recipient}?\n\nNgười nhận có thể tải nội dung mới mỗi khi mở thư mục.",
            "Chia sẻ thư mục", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
        return confirm == DialogResult.Yes ? path : null;
    }

    private async Task ManageSharedFolderAsync(SharedFolder folder, SharedFolderCommand command)
    {
        if (_sharedFolders is null || !IsCurrentSharedFolderChat(folder.ConversationId)) return;
        var ct = _lifetime.Token;
        switch (command)
        {
            case SharedFolderCommand.Open:
                await OpenSharedFolderAsync(folder);
                break;
            case SharedFolderCommand.Pin:
                await _sharedFolders.SetPinnedAsync(folder.ConversationId, folder.Id, !folder.IsPinned, ct);
                break;
            case SharedFolderCommand.Revoke:
                if (MessageBox.Show(UiInteraction.Owner(this), $"Ngừng chia sẻ “{folder.Name}” với người nhận?",
                    "Ngừng chia sẻ", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
                await _sharedFolders.RevokeAsync(folder.ConversationId, folder.Id, ct);
                break;
            case SharedFolderCommand.Clear:
                await Task.Run(() => _sharedFolders.ClearCachedCopyAsync(folder.ConversationId, folder.Id, ct), ct);
                break;
        }
        if (IsCurrentSharedFolderChat(folder.ConversationId)) await RefreshAsync();
    }

    private async Task OpenSharedFolderAsync(SharedFolder folder)
    {
        if (_sharedFolderOpen is not null || _sharedFolders is null) return;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        using var progress = new AttachmentOpenProgressForm(folder.Name, cancel, folder: true);
        _sharedFolderOpen = cancel;
        try
        {
            var report = new Progress<FileProgress>(value => { if (!cancel.IsCancellationRequested) progress.Report(value); });
            if (!folder.IsOwner) progress.Show(UiInteraction.Owner(this));
            var result = await Task.Run(() => _sharedFolders.OpenAsync(folder.ConversationId, folder.Id, report, cancel.Token), cancel.Token);
            if (cancel.IsCancellationRequested || !IsCurrentSharedFolderChat(folder.ConversationId)) return;
            progress.Hide();
#if DEBUG
            SharedFolderResultForVerification?.Invoke(result);
#endif
            if (result.Status == SharedFolderOpenStatus.Cached)
            {
#if DEBUG
                if (SharedFolderResultForVerification is null)
#endif
                    MessageBox.Show(UiInteraction.Owner(this), $"Chưa cập nhật được. Đang mở bản gần nhất ({result.UpdatedAt?.LocalDateTime:g}).",
                        "Bản gần nhất", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            if (result.Path is not string path)
            {
#if DEBUG
                if (SharedFolderResultForVerification is null)
#endif
                    UiInteraction.Warn(this, result.Status switch
                    {
                        SharedFolderOpenStatus.Revoked => "Thư mục đã ngừng chia sẻ.",
                        SharedFolderOpenStatus.CachedUnverified => "Không thể xác minh an toàn bản cục bộ. Hãy thử lại khi máy gửi đang chạy LanChat.",
                        _ => "Chưa từng tải thư mục này. Hãy thử lại khi máy gửi đang chạy LanChat."
                    });
                return;
            }
            if (result.Status is SharedFolderOpenStatus.CachedChanged or SharedFolderOpenStatus.CachedUnverified)
            {
                var warning = result.Status == SharedFolderOpenStatus.CachedChanged
                    ? "Bản cục bộ đã thay đổi so với lần tải thành công."
                    : "Chưa có thông tin để xác minh bản cục bộ.";
#if DEBUG
                if (SharedFolderResultForVerification is null)
#endif
                    if (MessageBox.Show(UiInteraction.Owner(this), warning + "\nBạn vẫn muốn mở bản này?",
                        "Bản cục bộ", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            }
            if (cancel.IsCancellationRequested || !IsCurrentSharedFolderChat(folder.ConversationId)) return;
            if (!_sharedFolders.CanLaunch(folder.ConversationId, folder.Id, path, cancel.Token))
            {
                UiInteraction.Warn(this, "Thư mục đã ngừng chia sẻ hoặc bản cục bộ đã thay đổi. Hãy mở lại từ cuộc chat.");
                return;
            }
#if DEBUG
            if (SharedFolderOpenForVerification is { } open) { await open(path); return; }
#endif
            await AttachmentActions.LaunchAsync(path, openFolder: true);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        finally { _sharedFolderOpen = null; }
    }
}
