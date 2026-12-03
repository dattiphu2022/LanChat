namespace LanChat.WinForms.Controls;

internal sealed class UpdatePanel : UserControl
{
    private const string NotesTitle = "Bản cập nhật mới có gì?";
    private readonly UpdateCoordinator _updates;
    private readonly Func<bool> _canStart;
    private readonly Label _versions = Theme.Label("", 11, true);
    private readonly Label _message = Theme.Label("", 9);
    private readonly Label _notesTitle = Theme.Label(NotesTitle, 10, true);
    private readonly RichTextBox _notes = new()
    {
        Dock = DockStyle.Top, Height = 104, ReadOnly = true, DetectUrls = false, ScrollBars = RichTextBoxScrollBars.Vertical,
        BackColor = Theme.Surface, ForeColor = Theme.Ink, AccessibleName = NotesTitle
    };
    private readonly Button _check = Theme.Secondary("Kiểm tra ngay", UiIcon.Refresh);
    private readonly IconButton _apply = Theme.Button("Tải lại", UiIcon.Download);
    private readonly Button _cancel = Theme.Secondary("Hủy tải", UiIcon.Close);
    private readonly ProgressBar _progress = new() { Dock = DockStyle.Top, Height = 18, Maximum = 1000,
        AccessibleName = "Tiến độ tải bản cập nhật" };
    public event Action? InstallRequested;

    public UpdatePanel(UpdateCoordinator updates, Func<bool> canStart)
    {
        _updates = updates;
        _canStart = canStart;
        AutoSize = true; AutoSizeMode = AutoSizeMode.GrowAndShrink; Dock = DockStyle.Top;
        Margin = new Padding(0, 0, 0, 12);
        var layout = Theme.Stack(4);
        layout.Dock = DockStyle.Top; layout.AutoSize = true; layout.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        for (var i = 0; i < 6; i++) layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        UiInteraction.Wrap(_versions, layout);
        UiInteraction.Wrap(_message, layout);
        _message.AccessibleRole = AccessibleRole.StatusBar;
        _check.Click += async (_, _) => await _updates.CheckAsync(true);
        _apply.Click += async (_, _) =>
        {
            if (_updates.State.Ready) InstallRequested?.Invoke();
            else await _updates.DownloadAsync();
        };
        _cancel.Click += (_, _) => _updates.CancelDownload();
        var actions = Theme.Toolbar();
        actions.Controls.AddRange([_apply, _check, _cancel]);
        layout.Controls.Add(_versions, 0, 0);
        layout.Controls.Add(_message, 0, 1);
        layout.Controls.Add(_progress, 0, 2);
        layout.Controls.Add(actions, 0, 3);
        layout.Controls.Add(_notesTitle, 0, 4);
        layout.Controls.Add(_notes, 0, 5);
        Controls.Add(layout);
        RefreshState();
    }

    internal void RefreshState()
    {
        var state = _updates.State;
        _versions.Text = $"Phiên bản hiện tại {LanChat.Application.NodeInfoDto.CurrentApplicationVersion}" +
            (state.Release is { } release ? $" · Bản mới {release.Version}" : "");
        _message.Text = $"{_updates.SourceName} · {state.Message}";
        var notes = state.Release?.ReleaseNotes?.Replace("\r\n", "\n").Replace("\r", "\n") ?? "";
        _notesTitle.Visible = _notes.Visible = notes.Length > 0;
        if (_notes.Text != notes) _notes.Text = notes;
        _check.Visible = !state.Downloading;
        _check.Enabled = _apply.Enabled = !state.Busy && _canStart();
        _apply.Visible = state.Release is not null && !state.Downloading;
        _apply.Text = state.Ready ? "Cài đặt ngay" : "Tải lại";
        _apply.Icon = state.Ready ? UiIcon.Install : UiIcon.Download;
        _progress.Visible = _cancel.Visible = state.Downloading;
        _cancel.Enabled = state.Downloading && !state.Message.StartsWith("Đang hủy", StringComparison.Ordinal);
        _progress.Value = state.Release is { Size: > 0 } item ? (int)Math.Max(0, Math.Min(1000, 1000d * state.Received / item.Size)) : 0;
    }
}
