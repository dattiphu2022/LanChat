using System.Diagnostics;
using LanChat.Application;

namespace LanChat.WinForms.Forms;

internal sealed partial class RemoteScreenPrompt
{
    private readonly Button _allowNote = new() { Text = "Chọn ô Notepad…", AutoSize = true, Visible = false };
    private readonly Button _endNote = new() { Text = "Từ chối", AutoSize = true, Visible = false };
    private System.Windows.Forms.Timer? _noteTimer;
    private TaskCompletionSource<IRemoteInputTarget?>? _pendingNote;
    private NativeNoteTarget? _note;
    private CancellationToken _noteConsent;
    private Func<NativeNoteTarget?>? _pickNote;
    private long _pickAt;
    private string? _viewCaption;

    private void InstallNoteButtons(FlowLayoutPanel row)
    {
        row.Controls.Add(_endNote); row.Controls.Add(_allowNote);
        _endNote.Click += (_, _) => EndNoteOnUi();
        _allowNote.Click += (_, _) =>
        {
            if (_pendingNote is null || _noteConsent.IsCancellationRequested || End.IsCancellationRequested) return;
            _allowNote.Enabled = false;
            _pickAt = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 5L;
            _prompt.Text = "Trong 5 giây, bấm vào ô soạn thảo Notepad bạn muốn cho phép. Không chọn tài liệu riêng tư.";
            _noteTimer!.Start();
        };
    }

    private async Task<IRemoteInputTarget?> AskNoteAsync(string viewer, Rectangle screen, int width, int height, CancellationToken ct)
    {
        var answer = new TaskCompletionSource<IRemoteInputTarget?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancel = ct.Register(() =>
        {
            answer.TrySetResult(null);
            Post(() => { if (ReferenceEquals(_pendingNote, answer)) EndNoteOnUi(); });
        });
        if (!Post(() =>
        {
            if (ct.IsCancellationRequested || End.IsCancellationRequested || !Visible)
            { answer.TrySetResult(null); return; }
            _viewCaption = _prompt.Text;
            _pendingNote = answer;
            _noteConsent = ct;
            _pickNote = () => NativeNoteTarget.Pick(screen, width, height);
            _noteTimer = new() { Interval = 160 };
            _noteTimer.Tick += (_, _) => CheckNoteOnUi();
            _endNote.Text = "Từ chối"; _endNote.Show();
            _allowNote.Enabled = true; _allowNote.Show();
            ClientSize = new Size(500, 128);
            _prompt.Text = Caption(viewer) + " xin thao tác chuột/phím. Chỉ duyệt một ô soạn thảo Notepad; bạn vẫn có thể dừng bất cứ lúc nào.";
        })) return null;
        return await answer.Task.ConfigureAwait(false);
    }

    private bool Post(Action action)
    {
        try
        {
            if (IsDisposed || !IsHandleCreated) return false;
            BeginInvoke(action);
            return true;
        }
        catch (InvalidOperationException) { return false; }
    }

    private void CheckNoteOnUi()
    {
        if (End.IsCancellationRequested || !Visible) { EndNoteOnUi(); return; }
        if (_note is not null)
        {
            if (!_note.IsEligible()) EndNoteOnUi("Đã dừng thao tác vì cửa sổ hoặc ô đã chọn thay đổi. Vẫn chia sẻ chỉ xem.");
            return;
        }
        if (_noteConsent.IsCancellationRequested || _pendingNote is null) { EndNoteOnUi(); return; }
        if (_pickAt == 0 || Stopwatch.GetTimestamp() < _pickAt) return;
        NativeNoteTarget? target;
        try { target = _pickNote!(); }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        { target = null; }
        if (target is null)
        {
            EndNoteOnUi("Ô Notepad không được hỗ trợ, không còn ở trước hoặc không nằm trọn trên màn hình đã chọn. Vẫn chia sẻ chỉ xem.");
            return;
        }
        var answer = _pendingNote;
        _pendingNote = null;
        _note = target;
        _allowNote.Hide();
        _endNote.Text = "Dừng điều khiển";
        _prompt.Text = "Chỉ ô Notepad vừa chọn được phép thao tác. Đổi ô/cửa sổ hoặc chọn Dừng điều khiển để thu hồi.";
        Refresh();
        if (!answer.TrySetResult(target)) { target.Dispose(); EndNoteOnUi(); }
    }

    private void EndNoteOnUi(string? reason = null)
    {
        _noteTimer?.Stop(); _noteTimer?.Dispose(); _noteTimer = null;
        _pendingNote?.TrySetResult(null); _pendingNote = null;
        _note?.Stop(); _note = null; _pickNote = null; _pickAt = 0;
        _allowNote.Hide(); _endNote.Hide();
        if (_viewCaption is not null) _prompt.Text = reason ?? _viewCaption;
    }
}

internal sealed class RemoteInputPictureBox : PictureBox
{
    internal RemoteInputPictureBox() { SetStyle(ControlStyles.Selectable, true); TabStop = true; }
    internal Func<int, bool, bool>? DesktopKey { get; set; }
    internal Action<Point, int>? DesktopHorizontalWheel { get; set; }
    internal event Action<Image>? ImagePainted;

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (Image is { } painted) ImagePainted?.Invoke(painted);
    }

    protected override bool IsInputKey(Keys keyData) => DesktopKey is not null || keyData is Keys.Left or Keys.Right or Keys.Up or Keys.Down
        or Keys.Home or Keys.End or Keys.Back or Keys.Enter or Keys.Delete || base.IsInputKey(keyData);
    protected override void WndProc(ref Message message)
    {
        if (Focused && DesktopKey is { } key && message.Msg is 0x0100 or 0x0101 or 0x0104 or 0x0105)
        {
            var bits = message.LParam.ToInt64();
            var scan = (int)((bits >> 16) & 511); // scan code and E0
            if (key(scan, message.Msg is 0x0101 or 0x0105)) return;
        }
        if (Focused && DesktopHorizontalWheel is { } wheel && message.Msg == 0x020E)
        {
            var point = message.LParam.ToInt64();
            wheel(PointToClient(new Point(unchecked((short)point), unchecked((short)(point >> 16)))),
                unchecked((short)(message.WParam.ToInt64() >> 16)));
            return;
        }
        base.WndProc(ref message);
    }
}

internal sealed partial class RemoteScreenViewer
{
    private RemoteInputViewer? _input;
    private System.Windows.Forms.Timer? _inputTimer;
    private readonly Button _requestInput = new() { Text = "Xin thao tác", AutoSize = true, Enabled = false };
    private readonly Button _stopInput = new() { Text = "Ngừng thao tác", AutoSize = true, Enabled = false };

    private void SetUpPilot(RemoteInputViewer? input)
    {
        if (input is null) { _picture.TabStop = false; return; }
        _input = input;
        if (input.Desktop) { SetUpDesktopInput(input); return; }
        var bar = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 41, Padding = new Padding(5, 1, 0, 0) };
        bar.Controls.Add(_requestInput);
        bar.Controls.Add(_stopInput);
        Controls.Add(bar);
        Controls.SetChildIndex(_picture, 0);

        _requestInput.Click += (_, _) => { input.Ask(); RenderPilotState(); };
        _stopInput.Click += (_, _) => { input.Stop(); RenderPilotState(); };
        _picture.MouseDown += (_, e) =>
        {
            if (e.Button != MouseButtons.Left) return;
            _picture.Focus();
            QueuePointer(e.Location, RemoteInputKind.Click, 0);
        };
        _picture.MouseWheel += (_, e) => QueuePointer(e.Location, RemoteInputKind.Scroll, Math.Sign(e.Delta));
        _picture.KeyDown += (_, e) =>
        {
            if (e.Modifiers != Keys.None || input.Status != RemotePilotStatus.Granted) return;
            var key = e.KeyCode switch
            {
                Keys.Left => RemoteInputKind.Left, Keys.Right => RemoteInputKind.Right,
                Keys.Up => RemoteInputKind.Up, Keys.Down => RemoteInputKind.Down,
                Keys.Home => RemoteInputKind.Home, Keys.End => RemoteInputKind.End,
                Keys.Back => RemoteInputKind.Backspace, Keys.Delete => RemoteInputKind.Delete,
                Keys.Enter => RemoteInputKind.Enter, _ => (RemoteInputKind)0
            };
            if (key == 0) return;
            e.Handled = e.SuppressKeyPress = true;
            input.Queue(new(key));
        };
        _picture.KeyPress += (_, e) =>
        {
            if (input.Status != RemotePilotStatus.Granted || (ModifierKeys & (Keys.Control | Keys.Alt)) != 0 || char.IsControl(e.KeyChar)) return;
            e.Handled = true;
            input.Queue(new(RemoteInputKind.Character, Value: e.KeyChar));
        };
        _inputTimer = new() { Interval = 180 };
        _inputTimer.Tick += (_, _) => RenderPilotState();
        _inputTimer.Start();
    }

    private void QueuePointer(Point point, RemoteInputKind kind, int value)
    {
        if (_input?.Status != RemotePilotStatus.Granted || _bitmap is null) return;
        if (TryMap(_picture.ClientSize, _bitmap.Size, point, out var pixel))
            _input.Queue(new(kind, pixel.X, pixel.Y, value));
    }

    internal static bool TryMap(Size viewport, Size image, Point point, out Point pixel)
    {
        pixel = Point.Empty;
        if (image.Width <= 0 || image.Height <= 0 || viewport.Width <= 0 || viewport.Height <= 0) return false;
        var scale = Math.Min((double)viewport.Width / image.Width, (double)viewport.Height / image.Height);
        var width = Math.Max(1, (int)(image.Width * scale));
        var height = Math.Max(1, (int)(image.Height * scale));
        var rect = new Rectangle((viewport.Width - width) / 2, (viewport.Height - height) / 2, width, height);
        if (!rect.Contains(point)) return false;
        pixel = new Point(MapImageAxis(point.X - rect.Left, rect.Width, image.Width),
            MapImageAxis(point.Y - rect.Top, rect.Height, image.Height));
        return true;
    }

    private static int MapImageAxis(int position, int viewport, int image) =>
        viewport <= 1 ? (image - 1) / 2 :
            position == viewport - 1 ? image - 1 : (int)((long)position * image / viewport);

    private void RenderPilotState()
    {
        if (_input is null || _bitmap is null) return;
        var status = _input.Status;
        _requestInput.Enabled = status == RemotePilotStatus.Available;
        _stopInput.Enabled = status is RemotePilotStatus.Granted or RemotePilotStatus.Waiting;
        _state.Text = status switch
        {
            RemotePilotStatus.Available => "Chỉ xem. Có thể xin thao tác riêng trong một ô Notepad.",
            RemotePilotStatus.Waiting => "Vẫn chỉ xem. Đang chờ người chia sẻ chọn và đồng ý cho thao tác.",
            RemotePilotStatus.Granted => "Được thao tác trong ô Notepad đã duyệt. Bấm vào ảnh để dùng chuột/phím.",
            RemotePilotStatus.Ended => "Đã ngừng thao tác. Phiên này vẫn chỉ xem.",
            _ => "Chỉ xem. Máy chia sẻ chưa bật thử chuột/phím."
        };
    }
}
