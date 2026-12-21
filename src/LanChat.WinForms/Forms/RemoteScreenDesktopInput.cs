using LanChat.Application;

namespace LanChat.WinForms.Forms;

internal sealed partial class RemoteScreenViewer
{
    private readonly HashSet<int> _pointerButtons = [];
    private Point? _lastSharedPixel;
    private Guid _paintedDesktopGrant, _pendingPaintGrant;
    private long _appliedDesktopRevision = -1, _renderedDesktopRevision = -1, _renderedHiddenRevision = -1;

    private void DesktopImagePainted(Image image)
    {
        if (_input is not { Desktop: true } input || !ReferenceEquals(image, _bitmap)) return;
        var state = input.DesktopViewState;
        if (_pendingPaintGrant == Guid.Empty || _pendingPaintGrant != state.Grant ||
            _renderedDesktopRevision != state.Revision || _renderedHiddenRevision != state.HiddenRevision) return;
        _paintedDesktopGrant = _pendingPaintGrant;
        ApplyDesktopViewStatus(state);
    }

    private bool ReadyForDesktopInput(RemoteInputViewer input)
    {
        var state = input.DesktopViewState;
        return _paintedDesktopGrant != Guid.Empty && _paintedDesktopGrant == state.Grant &&
            _renderedDesktopRevision == state.Revision && _renderedHiddenRevision == state.HiddenRevision && _picture.Image is not null;
    }

    private static bool DesktopPicturePaused(RemotePilotStatus status) =>
        status is RemotePilotStatus.PausedDesktop or RemotePilotStatus.AwaitingLocalResume or RemotePilotStatus.Reconnecting or RemotePilotStatus.Ended;

    private void SetUpDesktopInput(RemoteInputViewer input)
    {
        _state.Text = "Đang chờ người bên kia cho phép điều khiển…";
        _picture.DesktopKey = (scan, up) =>
        {
            if (!ReadyForDesktopInput(input)) return false;
            input.Queue(new(up ? RemoteInputKind.KeyUp : RemoteInputKind.KeyDown, Value: scan), _paintedDesktopGrant);
            return true;
        };
        _picture.MouseDown += (_, e) =>
        {
            if (!ReadyForDesktopInput(input) || _bitmap is null ||
                !TryMap(_picture.ClientSize, _bitmap.Size, e.Location, out var pixel) || ButtonCode(e.Button) is not (> 0 and var code)) return;
            _picture.Focus();
            if (!input.TryQueue(new(RemoteInputKind.ButtonDown, pixel.X, pixel.Y, code), _paintedDesktopGrant))
            { ClearDesktopPointerState(); return; }
            _pointerButtons.Add(code);
            _lastSharedPixel = pixel;
            _picture.Capture = true;
        };
        _picture.MouseMove += (_, e) =>
        {
            if (!_picture.Focused || !ReadyForDesktopInput(input) || _bitmap is null ||
                !TryMap(_picture.ClientSize, _bitmap.Size, e.Location, out var pixel) || _lastSharedPixel == pixel) return;
            if (input.TryQueue(new(RemoteInputKind.PointerMove, pixel.X, pixel.Y), _paintedDesktopGrant))
                _lastSharedPixel = pixel;
            else ClearDesktopPointerState();
        };
        _picture.MouseUp += (_, e) =>
        {
            var code = ButtonCode(e.Button);
            if (!_pointerButtons.Remove(code)) return;
            if (ReadyForDesktopInput(input))
            {
                if (_bitmap is not null && TryMap(_picture.ClientSize, _bitmap.Size, e.Location, out var pixel)) _lastSharedPixel = pixel;
                if (_lastSharedPixel is { } last &&
                    !input.TryQueue(new(RemoteInputKind.ButtonUp, last.X, last.Y, code), _paintedDesktopGrant))
                    ClearDesktopPointerState();
            }
            if (_pointerButtons.Count == 0) _picture.Capture = false;
        };
        _picture.MouseWheel += (_, e) => QueueDesktopWheel(e.Location, e.Delta, RemoteInputKind.VerticalWheel);
        _picture.DesktopHorizontalWheel = (point, delta) => QueueDesktopWheel(point, delta, RemoteInputKind.HorizontalWheel);
        _picture.LostFocus += (_, _) => ResetDesktopInput();
        _picture.MouseCaptureChanged += (_, _) => { if (!_picture.Capture && _pointerButtons.Count != 0) ResetDesktopInput(); };
        Deactivate += (_, _) => ResetDesktopInput();
        input.DesktopStatusChanged += OnDesktopViewStatusChanged;
        _picture.ImagePainted += DesktopImagePainted;
        Shown += (_, _) => ApplyDesktopViewStatus(input.DesktopViewState);
    }

    private void OnDesktopViewStatusChanged(RemotePilotStatus status)
    {
        try
        {
            if (IsDisposed || Disposing || !IsHandleCreated || End.IsCancellationRequested) return;
            BeginInvoke((Action)(() =>
            {
                // A queued status may have been superseded before the UI thread processed it.
                if (!IsDisposed && !Disposing && !End.IsCancellationRequested && _input is { } input)
                    ApplyDesktopViewStatus(input.DesktopViewState);
            }));
        }
        catch (InvalidOperationException) { }
    }

    private void ApplyDesktopViewStatus(RemoteDesktopViewState state)
    {
        if (state.Revision != _appliedDesktopRevision)
        {
            _appliedDesktopRevision = state.Revision;
            // A grant replacement can arrive without an intervening visible pause. Drop local
            // pointer/capture state from the prior grant without sending releases on the new one.
            if (_paintedDesktopGrant != state.Grant || state.Status != RemotePilotStatus.Granted || _renderedDesktopRevision != state.Revision)
                _paintedDesktopGrant = Guid.Empty;
            if (_pendingPaintGrant != state.Grant || state.Status != RemotePilotStatus.Granted || _renderedDesktopRevision != state.Revision)
                _pendingPaintGrant = Guid.Empty;
            ClearDesktopPointerState();
        }
        if (DesktopPicturePaused(state.Status) || (_bitmap is not null && _renderedHiddenRevision != state.HiddenRevision))
            ClearDesktopPicture();
        _state.Text = state.Status switch
        {
            RemotePilotStatus.Granted when _input is null || !ReadyForDesktopInput(_input) => "Đang nhận ảnh màn hình mới…",
            RemotePilotStatus.Granted => "Đang điều khiển · bấm vào màn hình để dùng chuột/phím.",
            RemotePilotStatus.PausedInput => "Đang chờ cửa sổ cho phép thao tác.",
            RemotePilotStatus.PausedDesktop => "Tạm dừng hình ảnh và thao tác: màn hình chưa sẵn sàng.",
            RemotePilotStatus.AwaitingLocalResume => "Đang chờ người chia sẻ bấm Tiếp tục.",
            RemotePilotStatus.Reconnecting => "Đang kết nối lại… Chưa gửi chuột/phím.",
            RemotePilotStatus.Ended => "Phiên điều khiển đang kết thúc…",
            _ => "Đang chờ người bên kia cho phép điều khiển…"
        };
        var help = state.Status == RemotePilotStatus.PausedInput
            ? "Cửa sổ thông thường tự tiếp tục khi ổn định. Nếu kéo dài, nhờ người chia sẻ nhả chuột/phím, trở về màn hình đã chọn và xử lý yêu cầu xác nhận nếu có."
            : string.Empty;
        if (_state.AccessibleDescription != help)
        {
            _state.AccessibleDescription = help;
            _desktopStateTip.SetToolTip(_state, help);
        }
    }

    private static int ButtonCode(MouseButtons button) => button switch
    {
        MouseButtons.Left => 1, MouseButtons.Right => 2, MouseButtons.Middle => 3,
        MouseButtons.XButton1 => 4, MouseButtons.XButton2 => 5, _ => 0
    };

    private void QueueDesktopWheel(Point position, int delta, RemoteInputKind kind)
    {
        if (!_picture.Focused || _bitmap is null || _input is not { Desktop: true } input || !ReadyForDesktopInput(input) ||
            !TryMap(_picture.ClientSize, _bitmap.Size, position, out var pixel)) return;
        input.Queue(new(kind, pixel.X, pixel.Y, Math.Min(480, Math.Max(-480, delta))), _paintedDesktopGrant);
    }

    private void ResetDesktopInput()
    {
        if (_input is not { Desktop: true } input) return;
        if (ReadyForDesktopInput(input)) input.Queue(new(RemoteInputKind.ReleaseAll), _paintedDesktopGrant);
        ClearDesktopPointerState();
    }

    private void ClearDesktopPointerState()
    {
        _pointerButtons.Clear();
        _lastSharedPixel = null;
        if (_picture.Capture) _picture.Capture = false;
    }
}
