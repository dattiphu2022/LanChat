using LanChat.WinForms.Controls;

namespace LanChat.WinForms.Forms;

internal sealed partial class NetworkWorkspace
{
    private readonly UpdateCoordinator _updates;
    private readonly Button _updateButton;
    private bool _installRequested, _installing;
    internal VerifiedInstaller? PendingInstaller { get; private set; }

    private void RefreshUpdateButton()
    {
        if (IsDisposed) return;
        var state = _updates.State;
        _updateButton.Visible = state.Release is not null;
        _updateButton.Enabled = !_busy && !_installing && !_exiting;
        _updateButton.AccessibleDescription = "Mở Cài đặt, tab Cập nhật. " + state.Message;
    }

    private bool HasActiveWork => _busy || _scan is not null || UiInteraction.ForegroundDialog(this) is not null ||
        _updates.Service.Packages.Preparing || _updates.Service.Packages.ActiveTransfers > 0 ||
        _running.Values.Any(item => item.View.HasActiveWork);

    private async Task InstallUpdateAsync()
    {
        if (_exiting || _installing) return;
        if (_updates.Service.Packages.ActiveTransfers > 0)
        { Report("Máy này đang cung cấp bộ cài cho máy khác. Hãy chờ tải xong rồi bấm cài lại."); return; }
        if (HasActiveWork)
        {
            Report("Hãy hoàn tất hoặc hủy tác vụ đang chạy rồi chọn Cài đặt ngay.");
            return;
        }
        if (!_updates.Service.Packages.TryPauseForInstall())
        { Report("Bộ cài đang được chuẩn bị hoặc đang phục vụ máy khác. Hãy bấm cài lại sau."); return; }
        _installing = true;
        UpdateActionState();
        VerifiedInstaller? installer = null;
        try
        {
            installer = await _updates.PrepareInstallerAsync();
            if (_exiting) return;
            if (installer is null) { Report(_updates.State.Message); return; }
            if (HasActiveWork) { Report("Đã tải. Hãy hoàn tất tác vụ đang chạy rồi bấm cài lại."); return; }
            if (_running.Values.Any(item => item.View.HasUnsentDrafts) && !UiInteraction.Discard(this,
                "Bạn còn bản nháp chưa gửi hoặc thay đổi thành viên chưa lưu. Bỏ các bản nháp để cài đặt ngay?", "Cập nhật LanChat"))
            { Report("Đã tải. Bạn có thể cài sau."); return; }
            if (_exiting || HasActiveWork) { Report("Hãy hoàn tất tác vụ đang chạy rồi bấm cài lại."); return; }
            PendingInstaller = installer;
            installer = null;
        }
        finally { installer?.Dispose(); if (PendingInstaller is null) _updates.Service.Packages.Resume(); _installing = false; if (!IsDisposed) UpdateActionState(); }
        if (PendingInstaller is not null) ExitApplication();

        void Report(string message)
        {
            _feedback.Text = message;
            _updates.Notify(message);
        }
    }
}
