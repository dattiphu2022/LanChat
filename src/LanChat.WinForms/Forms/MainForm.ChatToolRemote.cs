using LanChat.Domain;
using LanChat.WinForms.Controls;

namespace LanChat.WinForms.Forms;

public sealed partial class MainForm
{
    private RemoteActionsDialog? _remoteActions;
    private Control RemoteDialogContext => _remoteActions is { Disposing: false, IsDisposed: false } dialog ? dialog : this;

    private void ShowRemoteActions()
    {
        if (ActivePrivateChat() is not { } peer) return;
        if (_remoteActions is { } existing && existing.Conversation == peer.Id) { existing.Activate(); return; }
        CloseRemoteActions();
        CloseSharedFoldersDialog();
        var dialog = new RemoteActionsDialog(peer.Id, peer.DisplayName);
        _remoteActions = dialog;
        dialog.FormClosed += (_, _) => { if (ReferenceEquals(_remoteActions, dialog)) _remoteActions = null; };
        bool IsCurrent() => ReferenceEquals(_remoteActions, dialog) && ActivePrivateChat()?.Id == peer.Id;
        dialog.AllowRemote.Checked = _desktopArm?.Conversation == peer.Id;
        dialog.AllowRemote.CheckedChanged += async (_, _) =>
        {
            if (_settingDesktopCheck || !IsCurrent()) return;
            if (!dialog.AllowRemote.Checked) { ClearDesktopArm(true); return; }
            SetDesktopCheckbox(false);
            await RunUiAsync(PrepareDesktopArmAsync, userOperation: true);
        };
        dialog.StopRemote.Click += (_, _) =>
        {
            if (IsCurrent() && _remoteScreenWindow is RemoteScreenPrompt { IsDesktop: true } prompt)
                prompt.StopOnUi();
        };
        dialog.StartRemote.Click += async (_, _) =>
        {
            if (IsCurrent()) await RunUiAsync(StartDesktopViewerAsync, userOperation: true);
        };
        dialog.ViewRemote.Click += async (_, _) =>
        {
            if (IsCurrent()) await RunUiAsync(() => ViewRemoteScreenAsync(false), userOperation: true);
        };
        dialog.ViewNote.LinkClicked += async (_, _) =>
        {
            if (IsCurrent() && _inputPilotEnabled) await RunUiAsync(() => ViewRemoteScreenAsync(true), userOperation: true);
        };
        dialog.ToggleNote.LinkClicked += (_, _) =>
        {
            if (!IsCurrent()) return;
            if (!_inputPilotEnabled && MessageBox.Show(dialog,
                "Tính năng thử nghiệm chỉ thao tác trong một ô Notepad đã chọn, không điều khiển toàn máy. " +
                "Khi chia sẻ màn hình, bạn vẫn phải đồng ý riêng cho từng phiên. Bật thử cho lần mở LanChat này?",
                "Thử hỗ trợ chuột/phím", MessageBoxButtons.YesNo, MessageBoxIcon.Information, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            if (!IsCurrent()) return;
            _inputPilotEnabled = !_inputPilotEnabled;
            if (!_inputPilotEnabled && _remoteScreenWindow is { IsPilot: true, IsDesktop: false } current) current.StopOnUi();
            RefreshRemoteActionsState();
        };
        RefreshRemoteActionsState();
        dialog.Show(TopLevelControl as Form ?? FindForm());
    }

    private void RefreshRemoteActionsState()
    {
        if (_remoteActions is not { } dialog) return;
        var peer = ActivePrivateChat();
        if (peer?.Id != dialog.Conversation) { CloseRemoteActions(); return; }
        dialog.StopRemote.Visible = _remoteScreenWindow is RemoteScreenPrompt { IsDesktop: true } &&
            _screenConversation == dialog.Conversation;
        dialog.UpdateState(peer.Presence == PresenceStatus.Online, _desktopArm?.Conversation == dialog.Conversation, _inputPilotEnabled);
    }

    private void CloseRemoteActions()
    {
        var dialog = _remoteActions;
        _remoteActions = null;
        dialog?.Close();
    }
}
