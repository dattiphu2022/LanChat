using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using LanChat.Application;
using Microsoft.Win32;

namespace LanChat.WinForms.Forms;

internal abstract class RemoteScreenWindow : DpiForm
{
    protected readonly CancellationTokenSource Ending = new();
    internal CancellationToken End { get; }
    internal bool IsPilot { get; init; }
    internal bool IsDesktop { get; init; }
    private bool _eventsAttached, _endingDisposed;

    protected RemoteScreenWindow()
    {
        End = Ending.Token;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MaximizeBox = false;
        ShowInTaskbar = true;
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        WatchWindowsSession();
    }

    protected void WatchWindowsSession()
    {
        if (_eventsAttached) return;
        _eventsAttached = true;
        SystemEvents.SessionSwitch += SessionSwitch;
        SystemEvents.PowerModeChanged += PowerChange;
        SystemEvents.DisplaySettingsChanged += DisplayChange;
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        Ending.Cancel();
        base.OnFormClosed(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_endingDisposed)
        {
            _endingDisposed = true;
            if (_eventsAttached)
            {
                SystemEvents.SessionSwitch -= SessionSwitch;
                SystemEvents.PowerModeChanged -= PowerChange;
                SystemEvents.DisplaySettingsChanged -= DisplayChange;
                _eventsAttached = false;
            }
            Ending.Cancel();
            Ending.Dispose();
        }
        base.Dispose(disposing);
    }

    private void SessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.ConsoleDisconnect
            or SessionSwitchReason.RemoteDisconnect or SessionSwitchReason.SessionLogoff) EndFromWindows();
    }
    private void PowerChange(object? sender, PowerModeChangedEventArgs e) { if (e.Mode == PowerModes.Suspend) EndFromWindows(); }
    private void DisplayChange(object? sender, EventArgs e) => EndFromWindows();
    internal void StopOnUi() => EndFromWindows();

    private void EndFromWindows()
    {
        try { Ending.Cancel(); }
        catch (ObjectDisposedException) { return; }
        CloseOnUi();
    }

    internal void CloseOnUi()
    {
        try
        {
            if (!IsDisposed && IsHandleCreated) BeginInvoke((Action)(() => { if (!IsDisposed) Close(); }));
        }
        catch (InvalidOperationException) { }
    }

    internal static string Caption(string text)
    {
        var safe = new string(text.Where(c => !char.IsControl(c) &&
            char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format).Take(80).ToArray());
        return string.IsNullOrWhiteSpace(safe) ? "Thiết bị đã xác minh" : safe;
    }
}

internal sealed partial class RemoteScreenPrompt : RemoteScreenWindow
{
    private readonly TaskCompletionSource<RemoteScreenApproval?> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Label _prompt = new() { Dock = DockStyle.Fill, AutoEllipsis = true, Padding = new Padding(5) };
    private readonly ComboBox _monitors = new() { Dock = DockStyle.Top, DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "Màn hình chia sẻ" };
    private readonly Button _start = new() { Text = "Bắt đầu chia sẻ", AutoSize = true };
    private readonly Button _stop = new() { Text = "Từ chối", AutoSize = true };
    private readonly Screen[] _available;
    internal Task<RemoteScreenApproval?> Answer => _answer.Task;
    private RemoteShareIndicator? _indicator;
    private readonly DesktopArm? _desktopArm;
    private int _desktopStatus, _firstDesktopGrant;
    internal event Action<string?, bool>? DesktopNoticeChanged;

    internal void RequestLocalDesktopResume() => _indicator?.RequestLocalResume();

    internal bool HasActiveDesktopShare => IsDesktop && Volatile.Read(ref _firstDesktopGrant) != 0 &&
        Volatile.Read(ref _desktopStatus) != (int)RemotePilotStatus.Ended && !End.IsCancellationRequested &&
        Volatile.Read(ref _indicator)?.IsVisible == true;

    internal RemoteScreenPrompt(RemoteScreenOffer offer, bool localPilot = false, DesktopArm? desktopArm = null)
    {
        IsPilot = offer.InputPilot;
        IsDesktop = offer.Desktop;
        _desktopArm = desktopArm;
        Text = "Yêu cầu xem màn hình";
        ClientSize = new Size(500, 190);
        MinimumSize = new Size(440, 100);
        MinimizeBox = false;
        _prompt.Text = Caption(offer.ViewerName) + " muốn xem một màn hình của bạn (thiết bị " +
            offer.ViewerNodeId.ToString("N").Substring(0, 8) +
            ").\r\nChỉ cho phép nếu bạn đang hỗ trợ và biết người bên kia. Người xem không điều khiển được. Hãy đóng nội dung riêng tư trước khi đồng ý.";
        _available = IsDesktop ? [] : Screen.AllScreens;
        for (var i = 0; i < _available.Length; i++)
        {
            var s = _available[i];
            var bounds = s.Bounds;
            _monitors.Items.Add($"Màn hình {i + 1} · {bounds.Width}×{bounds.Height}" + (s.Primary ? " · chính" : ""));
            if (s.Primary) _monitors.SelectedIndex = i;
        }
        if (_monitors.SelectedIndex < 0 && _available.Length != 0) _monitors.SelectedIndex = 0;
        _start.Enabled = _available.Length != 0;

        var buttonRow = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft };
        buttonRow.Controls.Add(_stop);
        buttonRow.Controls.Add(_start);
        InstallNoteButtons(buttonRow);
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(8) };
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
        layout.Controls.Add(_prompt, 0, 0);
        layout.Controls.Add(_monitors, 0, 1);
        layout.Controls.Add(buttonRow, 0, 2);
        Controls.Add(layout);
        AcceptButton = CancelButton = _stop;
        ActiveControl = _stop;
        _stop.Click += (_, _) => Close();
        _start.Click += (_, _) => StartShare(offer, localPilot);
    }

    // The visible opt-in already selected and approved one exact display for this authenticated device.
    // This window only owns the cancellation and local stop controls; no second dialog is shown.
    internal void StartAuthorizedDesktop(RemoteScreenOffer offer, CancellationToken consent)
    {
        if (_answer.Task.IsCompleted) return;
        if (!IsDesktop || !offer.Desktop || _desktopArm is not { Taken: true, Expired: false } arm ||
            consent.IsCancellationRequested || End.IsCancellationRequested || arm.Display.Resolve() is not { } screen)
        {
            Dispose();
            return;
        }

        _ = Handle; // Needed for CloseOnUi and status notifications even though this form is never shown.
        WatchWindowsSession();
        try { GdiScreenSource.EnsureInputDesktop(); }
        catch (IOException) { Close(); return; }
        if (consent.IsCancellationRequested || End.IsCancellationRequested) { Close(); return; }
        StartWithIndicator(offer, screen, GdiScreenSource.Fit(screen.Bounds));
    }

    private void StartShare(RemoteScreenOffer offer, bool localPilot)
    {
        var index = _monitors.SelectedIndex;
        if (IsDesktop || End.IsCancellationRequested || index < 0 || index >= _available.Length) return;
        var screen = _available[index];
        var bounds = screen.Bounds;
        try { GdiScreenSource.EnsureInputDesktop(); }
        catch (IOException) { Close(); return; }
        var fit = GdiScreenSource.Fit(bounds);
        var device = screen.DeviceName;
        if (!offer.InputPilot || !localPilot)
        {
            StartWithIndicator(offer, screen, fit);
            return;
        }

        // The local stop control must be in place before the service gets a usable capture factory.
        _monitors.Hide(); _start.Hide();
        _stop.Text = "Dừng chia sẻ";
        AcceptButton = CancelButton = _stop;
        Text = "LanChat · Đang chia sẻ màn hình";
        _prompt.Text = $"Đang chia sẻ {fit.Width}×{fit.Height} cho {Caption(offer.ViewerName)} · chỉ xem";
        BackColor = Color.FromArgb(255, 233, 186);
        ClientSize = new Size(500, 82);
        StartPosition = FormStartPosition.Manual;
        Location = new Point(screen.WorkingArea.Left + 8, screen.WorkingArea.Top + 8);
        // Detach from the chat window so minimizing LanChat cannot hide the stop control.
        Owner = null;
        TopMost = true;
        Refresh();
        _answer.TrySetResult(new RemoteScreenApproval(fit.Width, fit.Height, () =>
            new GdiScreenSource(bounds, device, fit.Width, fit.Height), End, CloseOnUi)
        {
            AskToControl = localPilot && offer.InputPilot
                ? token => AskNoteAsync(offer.ViewerName, bounds, fit.Width, fit.Height, token) : null
        });
    }

    private void StartWithIndicator(RemoteScreenOffer offer, Screen screen, (int Width, int Height) fit)
    {
        if (IsDesktop && (_desktopArm is null || !DesktopIntegrity.CanControl())) { Close(); return; }
        var bounds = screen.Bounds;
        var device = screen.DeviceName;
        var resumeGate = IsDesktop ? new DesktopResumeGate() : null;

        var indicator = new RemoteShareIndicator(screen, Caption(offer.ViewerName), IsDesktop, StopOnUi, IsDesktop ? () =>
        {
            if (End.IsCancellationRequested || resumeGate is null || !GdiScreenSource.IsOrdinaryInputDesktop()) return;
            var status = (RemotePilotStatus)Volatile.Read(ref _desktopStatus);
            if (status == RemotePilotStatus.AwaitingLocalResume && resumeGate.Required) resumeGate.Approve();
            else if (status == RemotePilotStatus.PausedInput && !resumeGate.Required && resumeGate.InputConfirmationRequired)
                resumeGate.ApproveInput();
        } : null, IsDesktop ? () => resumeGate?.InputConfirmationRequired == true : null,
            IsDesktop && DesktopNoticeChanged is not null ? (text, resume) => DesktopNoticeChanged?.Invoke(text, resume) : null);
        try { if (!indicator.TryShow()) { indicator.Dispose(); Close(); return; } }
        catch { indicator.Dispose(); Close(); return; }
        _indicator = indicator;
        Hide();
        if (End.IsCancellationRequested) { Close(); return; }
        (byte[]? Salt, byte[]? Verifier) credential = default;
        if (IsDesktop && (_desktopArm is null || !_desktopArm.TryTakeVerifier(out credential))) { Close(); return; }
        var approval = new RemoteScreenApproval(fit.Width, fit.Height, () =>
            new GdiScreenSource(bounds, device, fit.Width, fit.Height, () => indicator.IsVisible), End, StopOnUi)
        {
            DesktopMinutes = _desktopArm?.Minutes ?? 0,
            DesktopSalt = credential.Salt,
            DesktopVerifier = credential.Verifier,
            OpenDesktop = IsDesktop ? () => new InteractiveDesktopTarget(bounds, device, fit.Width, fit.Height, End, () => indicator.IsVisible, resumeGate!) : null,
            DesktopStatusChanged = IsDesktop ? status =>
            {
                Volatile.Write(ref _desktopStatus, (int)status);
                if (status == RemotePilotStatus.Granted) Interlocked.Exchange(ref _firstDesktopGrant, 1);
                Post(() =>
                {
                    if (!End.IsCancellationRequested && ReferenceEquals(_indicator, indicator))
                    {
                        var current = (RemotePilotStatus)Volatile.Read(ref _desktopStatus);
                        if (current == RemotePilotStatus.Ended) DesktopNoticeChanged?.Invoke(null, false);
                        else indicator.UpdateDesktopStatus(current);
                    }
                });
            } : null
        };
        if (!_answer.TrySetResult(approval)) approval.Dispose();
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _indicator?.Dispose();
        _indicator = null;
        EndNoteOnUi();
        _answer.TrySetResult(null);
        base.OnFormClosed(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _indicator?.Dispose(); _indicator = null; EndNoteOnUi(); _answer.TrySetResult(null); }
        base.Dispose(disposing);
    }
}

internal sealed partial class RemoteScreenViewer : RemoteScreenWindow
{
    private readonly RemoteInputPictureBox _picture = new() { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom, BackColor = Color.Black };
    private readonly Label _state = new() { Dock = DockStyle.Top, Height = 33, Padding = new Padding(8, 5, 0, 0),
        Text = "Đang chờ người bên kia đồng ý. Chỉ xem, không thể điều khiển." };
    private readonly ToolTip _desktopStateTip = new();
    private Bitmap? _bitmap;

    internal RemoteScreenViewer(string name, RemoteInputViewer? input = null)
    {
        IsPilot = input is not null;
        IsDesktop = input?.Desktop == true;
        Text = (IsDesktop ? "Điều khiển màn hình của " : "Xem màn hình của ") + Caption(name) + " · LanChat";
        ClientSize = new Size(880, 580);
        FormBorderStyle = FormBorderStyle.Sizable;
        MaximizeBox = true;
        MinimumSize = new Size(420, 290);
        Controls.Add(_picture);
        Controls.Add(_state);
        AddViewerChrome();
        SetUpPilot(input);
    }

    internal async Task RenderAsync(RemoteScreenFrame frame, CancellationToken token)
    {
        if (token.IsCancellationRequested || End.IsCancellationRequested) throw new OperationCanceledException(token);
        var submittedState = IsDesktop ? _input?.DesktopViewState : null;
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var busy = 0;
        using var stop = token.Register(() => { if (Interlocked.CompareExchange(ref busy, 2, 0) == 0) ready.TrySetCanceled(); });
        try
        {
            BeginInvoke((Action)(() =>
            {
                if (Interlocked.CompareExchange(ref busy, 1, 0) != 0) return;
                try
                {
                    if (IsDisposed || End.IsCancellationRequested || token.IsCancellationRequested) { ready.TrySetCanceled(); return; }
                    Render(frame, submittedState);
                    if (token.IsCancellationRequested || End.IsCancellationRequested)
                    {
                        if (IsDesktop) ClearDesktopPicture();
                        ready.TrySetCanceled();
                        return;
                    }
                    ready.TrySetResult(true);
                }
                catch (Exception ex) { ready.TrySetException(ex); }
            }));
        }
        catch (InvalidOperationException) { ready.TrySetCanceled(); }
        await ready.Task.ConfigureAwait(false);
    }

    private void Render(RemoteScreenFrame frame, RemoteDesktopViewState? submittedState)
    {
        var control = IsDesktop ? _input : null;
        if (control is not null)
        {
            var state = control.DesktopViewState;
            if (submittedState is not { } submitted || submitted.Revision != state.Revision || DesktopPicturePaused(state.Status))
            {
                ApplyDesktopViewStatus(state);
                return;
            }
        }
        var first = _bitmap is null;
        var bitmap = _bitmap ??= new Bitmap(frame.Width, frame.Height, PixelFormat.Format32bppRgb);
        var data = bitmap.LockBits(new Rectangle(0, 0, frame.Width, frame.Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
        try
        {
            var step = frame.Width * 4;
            if (data.Stride == step) Marshal.Copy(frame.Pixels, 0, data.Scan0, frame.Pixels.Length);
            else for (var line = 0; line < frame.Height; line++)
                Marshal.Copy(frame.Pixels, line * step, IntPtr.Add(data.Scan0, line * data.Stride), step);
        }
        finally { bitmap.UnlockBits(data); }
        if (control is not null)
        {
            var state = control.DesktopViewState;
            // Never label a queued image with a newer grant. A state change during the copy
            // also invalidates this bitmap before it reaches the PictureBox.
            if (submittedState is not { } submitted || submitted.Revision != state.Revision || DesktopPicturePaused(state.Status))
            {
                ClearDesktopPicture();
                ApplyDesktopViewStatus(state);
                return;
            }
            _renderedDesktopRevision = state.Revision;
            _renderedHiddenRevision = state.HiddenRevision;
            _pendingPaintGrant = state.Grant;
            if (_paintedDesktopGrant != _pendingPaintGrant) _paintedDesktopGrant = Guid.Empty;
            ApplyDesktopViewStatus(state);
            if (!ReferenceEquals(_bitmap, bitmap)) return;
        }
        else if (first) _state.Text = $"Đang xem {frame.Width}×{frame.Height} · Chỉ xem qua LAN · Dừng xem để kết thúc";
        if (!ReferenceEquals(_picture.Image, bitmap)) _picture.Image = bitmap;
        _picture.Invalidate();
        // Only OnPaint can activate a new grant.
        if (IsDesktop && _paintedDesktopGrant != _pendingPaintGrant && _picture.Visible) _picture.Update();
    }

    private void ClearDesktopPicture()
    {
        _paintedDesktopGrant = _pendingPaintGrant = Guid.Empty;
        _renderedDesktopRevision = _renderedHiddenRevision = -1;
        if (_bitmap is not { } stale) return;
        _bitmap = null;
        _picture.Image = null;
        stale.Dispose();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (IsDesktop && _input is { } input)
            {
                input.DesktopStatusChanged -= OnDesktopViewStatusChanged;
                _picture.ImagePainted -= DesktopImagePainted;
            }
            _inputTimer?.Stop(); _inputTimer?.Dispose(); _inputTimer = null;
            _desktopStateTip.Dispose();
            ClearDesktopPicture();
        }
        base.Dispose(disposing);
    }
}
