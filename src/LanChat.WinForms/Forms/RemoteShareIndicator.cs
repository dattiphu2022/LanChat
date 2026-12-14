using System.Diagnostics;
using System.Runtime.InteropServices;
using LanChat.Application;
using LanChat.WinForms.Controls;

namespace LanChat.WinForms.Forms;

/// <summary>A non-activating border on the shared display plus a small local stop affordance.</summary>
internal sealed class RemoteShareIndicator : IDisposable
{
    private readonly Screen _screen;
    private readonly string _peer;
    private readonly bool _desktop;
    private readonly Action _stop;
    private readonly Action? _resume;
    private readonly Func<bool>? _inputConfirmationRequired;
    private System.Windows.Forms.Timer? _inputNoticeTimer;
    private long _inputPauseStarted;
    private string _presentedNotice = "";
    private bool _presentedResume;
    private readonly List<Form> _windows = new(5);
    private IndicatorWindow? _button;
    private Label? _notice;
    private Button? _resumeButton;
    private Button? _stopButton;
    private Rectangle _working;
    private RemotePilotStatus _status;
    private bool _closing;
    private IntPtr[] _visibleWindows = Array.Empty<IntPtr>();
    private const int HotkeyId = 0x4C53;

    internal RemoteShareIndicator(Screen screen, string peer, bool desktop, Action stop, Action? resume = null,
        Func<bool>? inputConfirmationRequired = null)
    { _screen = screen; _peer = peer; _desktop = desktop; _stop = stop; _resume = resume; _inputConfirmationRequired = inputConfirmationRequired; }

    internal static Rectangle[] BorderSegments(Rectangle screen)
    {
        // Screen bounds and these unscaled native windows are in device pixels.
        const int edge = 1;
        return
        [
            new Rectangle(screen.Left, screen.Top, screen.Width, edge),
            new Rectangle(screen.Left, screen.Bottom - edge, screen.Width, edge),
            new Rectangle(screen.Left, screen.Top + edge, edge, screen.Height - edge * 2),
            new Rectangle(screen.Right - edge, screen.Top + edge, edge, screen.Height - edge * 2)
        ];
    }

    internal static Form CreateBorderWindow(Rectangle bounds, Action stop) =>
        new IndicatorWindow(true, stop) { Bounds = bounds, BackColor = Color.LightCoral };

    internal static bool PlaceBorderWindow(Form form, Rectangle bounds)
    {
        var hwnd = form.Handle;
        return HasNativeBounds(hwnd, bounds) ||
            (SetWindowPos(hwnd, IntPtr.Zero, bounds.X, bounds.Y, bounds.Width, bounds.Height,
                0x0004 | 0x0010 | 0x0200 | 0x0400) && HasNativeBounds(hwnd, bounds));
    }

    private static bool HasNativeBounds(IntPtr hwnd, Rectangle bounds) =>
        GetWindowRect(hwnd, out var rect) &&
        rect.Left == bounds.Left && rect.Top == bounds.Top && rect.Right == bounds.Right && rect.Bottom == bounds.Bottom;

    internal bool TryShow()
    {
        var screen = _screen.Bounds;
        _working = Rectangle.Intersect(screen, _screen.WorkingArea);
        if (_working.Width < 130 || _working.Height < 50) return false;
        foreach (var segment in BorderSegments(screen))
        {
            var border = CreateBorderWindow(segment, Stop);
            // Use exact outer native bounds; WinForms may otherwise apply a minimum window thickness.
            if (!PlaceBorderWindow(border, segment)) { border.Dispose(); return false; }
            Track(border);
            if (!PlaceBorderWindow(border, segment)) return false;
        }

        var caption = (_desktop ? "Đang cho phép " + _peer + " điều khiển" : "Đang chia sẻ cho " + _peer);
        var stop = CreateStopButton(_desktop, Stop);
        var button = new IndicatorWindow(false, Stop) { AccessibleName = caption, Text = caption,
            BackColor = Color.LightCoral };
        _button = button;
        _stopButton = stop;
        var stack = Theme.Stack(3);
        stack.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        stack.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        stack.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var notice = Theme.Label("", 9);
        notice.Visible = false;
        _notice = notice;
        var resume = Theme.Secondary("Tiếp tục chia sẻ", UiIcon.Check);
        resume.Dock = DockStyle.Fill;
        resume.AccessibleName = "Tiếp tục chia sẻ trên máy này";
        resume.Visible = false;
        _resumeButton = resume;
        resume.Click += (_, _) =>
        {
            if ((_status == RemotePilotStatus.AwaitingLocalResume ||
                (_status == RemotePilotStatus.PausedInput && _inputConfirmationRequired?.Invoke() == true)) && IsVisible)
                _resume?.Invoke();
        };
        stack.Controls.Add(notice, 0, 0);
        stack.Controls.Add(resume, 0, 1);
        stack.Controls.Add(stop, 0, 2);
        button.Controls.Add(stack);
        var tips = new ToolTip();
        tips.SetToolTip(stop, caption + (_desktop ? " · Ctrl+Alt+Shift+F10 để dừng" : ""));
        button.Disposed += (_, _) => tips.Dispose();
        FitFloatingButton(false, false);
        if (_desktop && !RegisterHotKey(button.Handle, HotkeyId, 0x4000 | 1 | 2 | 4, 0x79))
        { button.Dispose(); return false; }
        Track(button);
        if (_desktop)
        {
            _inputNoticeTimer = new System.Windows.Forms.Timer { Interval = 250 };
            _inputNoticeTimer.Tick += (_, _) => ApplyDesktopNotice();
        }
        Volatile.Write(ref _visibleWindows, _windows.Select(window => window.Handle).ToArray());
        return _visibleWindows.Take(4).All(window => GetLayeredWindowAttributes(window, out _, out var alpha, out var flags) &&
            alpha != 0 && (flags & 2) != 0) && IsVisible;
    }

    internal static Button CreateStopButton(bool desktop, Action stopRequested)
    {
        var stop = Theme.Button(desktop ? "Dừng điều khiển" : "Dừng chia sẻ", UiIcon.Stop);
        stop.Dock = DockStyle.Fill;
        stop.AccessibleName = desktop ? "Dừng điều khiển và chia sẻ màn hình" : "Dừng chia sẻ màn hình";
        if (desktop)
        {
            stop.Font = Theme.GetFont(9, false);
            stop.MinimumSize = new Size(80, 27);
            stop.Padding = new Padding(4, 0, 4, 0);
            stop.Margin = new Padding(2);
        }
        stop.Click += (_, _) => stopRequested();
        return stop;
    }

    internal static (string Notice, bool AllowLocalResume) DesktopNotice(RemotePilotStatus status,
        bool inputConfirmationRequired = false, bool inputStillWaiting = false) => status switch
    {
        RemotePilotStatus.PausedInput when inputConfirmationRequired => ("Cần xác nhận tại máy này", true),
        RemotePilotStatus.PausedInput when inputStillWaiting => ("Chờ cửa sổ sẵn sàng…", false),
        RemotePilotStatus.PausedDesktop => ("Tạm dừng chia sẻ", false),
        RemotePilotStatus.AwaitingLocalResume => ("Cần bạn xác nhận lại", true),
        RemotePilotStatus.Reconnecting => ("Đang kết nối lại…", false),
        _ => ("", false)
    };

    internal void UpdateDesktopStatus(RemotePilotStatus status)
    {
        if (!_desktop || _closing || _notice is null || _resumeButton is null || _status == status) return;
        _status = status;
        _inputPauseStarted = status == RemotePilotStatus.PausedInput ? Stopwatch.GetTimestamp() : 0;
        if (_inputNoticeTimer is not null) _inputNoticeTimer.Enabled = status == RemotePilotStatus.PausedInput;
        ApplyDesktopNotice();
    }

    private void ApplyDesktopNotice()
    {
        if (_closing || _notice is null || _resumeButton is null) return;
        bool inputStillWaiting = _status == RemotePilotStatus.PausedInput &&
            Stopwatch.GetTimestamp() - _inputPauseStarted >= Stopwatch.Frequency;
        var (text, allowLocalResume) = DesktopNotice(_status,
            _status == RemotePilotStatus.PausedInput && _inputConfirmationRequired?.Invoke() == true, inputStillWaiting);
        var showResume = allowLocalResume && _resume is not null;
        if (text == _presentedNotice && showResume == _presentedResume) return;
        _presentedNotice = text;
        _presentedResume = showResume;
        _notice.Text = text;
        _notice.Visible = text.Length != 0;
        _resumeButton.Visible = showResume;
        FitFloatingButton(text.Length != 0, showResume);
    }

    private void FitFloatingButton(bool showNotice, bool showResume)
    {
        if (_button is not { } button || _stopButton is not { } stop || _notice is not { } notice || _resumeButton is not { } resume)
            return;
        var width = Math.Max(stop.PreferredSize.Width + stop.Margin.Horizontal + 8, _desktop ? 110 : 128);
        if (showResume) width = Math.Max(width, resume.PreferredSize.Width + resume.Margin.Horizontal + 8);
        if (showNotice) width = Math.Max(width, 164);
        width = Math.Min(width, _working.Width - 16);
        notice.MaximumSize = new Size(Math.Max(1, width - notice.Margin.Horizontal - 8), 0);
        var height = Math.Max(stop.PreferredSize.Height + stop.Margin.Vertical + 6, _desktop ? 30 : 34);
        if (showNotice) height += notice.PreferredHeight + notice.Margin.Vertical;
        if (showResume) height += resume.PreferredSize.Height + resume.Margin.Vertical;
        height = Math.Min(height, _working.Height - 16);
        button.Bounds = new Rectangle(_working.Right - width - 8, _working.Bottom - height - 8, width, height);
    }

    internal bool IsVisible
    {
        get
        {
            var windows = Volatile.Read(ref _visibleWindows);
            return windows.Length == 5 && windows.All(window => IsWindowVisible(window) &&
                !IsIconic(window) && (DwmGetWindowAttribute(window, 14, out var cloaked, sizeof(int)) != 0 || cloaked == 0));
        }
    }

    private void Track(Form form)
    {
        _windows.Add(form);
        form.FormClosed += (_, _) => Stop();
        form.VisibleChanged += (_, _) => { if (!form.Visible) Stop(); };
        form.HandleDestroyed += (_, _) => Stop();
        form.Show();
    }

    private void Stop() { if (!_closing) _stop(); }

    public void Dispose()
    {
        if (_closing) return;
        _closing = true;
        _inputNoticeTimer?.Dispose();
        _inputNoticeTimer = null;
        Volatile.Write(ref _visibleWindows, Array.Empty<IntPtr>());
        if (_desktop && _button is { IsHandleCreated: true }) UnregisterHotKey(_button.Handle, HotkeyId);
        foreach (var form in _windows) form.Dispose();
        _windows.Clear();
    }

    private sealed class IndicatorWindow : Form
    {
        private readonly bool _border;
        private readonly Action _stop;
        internal IndicatorWindow(bool border, Action stop)
        {
            _border = border; _stop = stop;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            Padding = border ? Padding.Empty : new Padding(2);
            if (border) Opacity = .93; // use WinForms alpha initialization for the click-through layered border
        }
        protected override bool ShowWithoutActivation => true;
        protected override CreateParams CreateParams
        {
            get
            {
                var p = base.CreateParams;
                p.ExStyle |= 0x08000000 | 0x00000080; // NOACTIVATE, TOOLWINDOW
                if (_border) p.ExStyle |= 0x00080000 | 0x00000020; // LAYERED + TRANSPARENT crosses process boundaries
                return p;
            }
        }
        protected override void WndProc(ref Message message)
        {
            if (message.Msg == 0x0312 && message.WParam.ToInt64() == HotkeyId) { _stop(); return; }
            if (_border && message.Msg == 0x0084) { message.Result = new IntPtr(-1); return; }
            base.WndProc(ref message);
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { internal int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect bounds);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter,
        int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool GetLayeredWindowAttributes(IntPtr hwnd, out uint color, out byte alpha, out uint flags);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int result, int size);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hwnd, int id);
}
