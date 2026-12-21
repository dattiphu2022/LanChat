using LanChat.WinForms.Forms;

namespace LanChat.WinForms.Controls;

/// <summary>The local stop and restricted resume actions, in the owner's chat and never above other apps.</summary>
internal sealed class DesktopShareControls : FlowLayoutPanel
{
    private readonly Button _stop;
    private readonly Button _resume = Theme.Secondary("Tiếp tục chia sẻ", UiIcon.Check);
    private readonly Label _notice = Theme.Label("", 9);
    internal event Action? StopRequested, ResumeRequested;

    internal DesktopShareControls()
    {
        Dock = DockStyle.Fill;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Margin = Padding.Empty;
        Padding = new Padding(8, 1, 8, 1);
        BackColor = Theme.Surface;
        Visible = false;

        _stop = RemoteShareIndicator.CreateStopButton(desktop: true, () => StopRequested?.Invoke());
        _stop.Dock = DockStyle.None;
        _resume.Font = Theme.GetFont(9, false);
        _resume.MinimumSize = new Size(0, 27);
        _resume.Padding = new Padding(5, 0, 5, 0);
        _resume.Margin = new Padding(2);
        _resume.Visible = false;
        _resume.Click += (_, _) => ResumeRequested?.Invoke();
        _notice.Dock = DockStyle.None;
        _notice.ForeColor = Theme.Error;
        _notice.Margin = new Padding(8, 8, 3, 1);
        Controls.AddRange([_stop, _resume, _notice]);
        SizeChanged += (_, _) => _notice.MaximumSize = new Size(Math.Max(1, ClientSize.Width - Padding.Horizontal - _notice.Margin.Horizontal), 0);
        var tips = new ToolTip();
        tips.SetToolTip(_stop, "Dừng điều khiển và chia sẻ màn hình · Ctrl+Alt+Shift+F10");
        Disposed += (_, _) => tips.Dispose();
    }

    internal bool HasVisibleStop => !IsDisposed && _stop.Visible && _stop.Enabled;

    // Null means there is no share. An empty notice is an ordinary active session.
    internal void Present(string? notice, bool allowLocalResume = false)
    {
        if (IsDisposed || Disposing) return;
        if (notice is null)
        {
            Hide();
            return;
        }
        _notice.Text = notice.Length == 0 ? "Đang được điều khiển" : notice;
        _resume.Visible = allowLocalResume;
        Show();
    }
}
