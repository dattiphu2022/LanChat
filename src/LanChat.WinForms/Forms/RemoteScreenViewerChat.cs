using LanChat.WinForms.Controls;
using ChatMessage = LanChat.Domain.Message;

namespace LanChat.WinForms.Forms;

internal sealed partial class RemoteScreenViewer
{
    private readonly Button _fullscreen = Theme.Secondary("Toàn màn hình", UiIcon.Fit);
    private readonly Button _toggleChat = Theme.Secondary("Mở chat", UiIcon.Chat);
    private RemoteViewerChatPanel? _viewerChat;
    private (Rectangle Bounds, FormWindowState State, FormBorderStyle Border)? _restoreViewer;

    private void AddViewerChrome()
    {
        var stop = Theme.Secondary("Dừng xem", UiIcon.Stop);
        // The usual close control stays visible even with the border removed.
        stop.Click += (_, _) => Close();
        var bar = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = this.ScalePixels(43),
            WrapContents = false, Padding = new Padding(5, 0, 0, 0), BackColor = Theme.Surface };
        _fullscreen.AccessibleName = "Bật hoặc tắt toàn màn hình";
        _fullscreen.Click += (_, _) => ToggleViewerFullscreen();
        _toggleChat.Visible = false;
        _toggleChat.Click += (_, _) => ToggleViewerChat();
        foreach (var button in new[] { stop, _fullscreen, _toggleChat }) button.Margin = new Padding(3, 2, 3, 2);
        bar.Controls.AddRange([stop, _fullscreen, _toggleChat]);
        Controls.Add(bar);
        ClientSizeChanged += (_, _) => FitViewerChat();
    }

    internal void AttachChat(RemoteViewerChatPanel panel)
    {
        if (_viewerChat is not null) throw new InvalidOperationException("Cửa sổ này đã có khung chat.");
        _viewerChat = panel;
        panel.Visible = false;
        panel.Dock = DockStyle.Right;
        Controls.Add(panel);
        // The status and toolbar keep their full width; the picture fills the remaining content.
        Controls.SetChildIndex(panel, Controls.GetChildIndex(_picture) + 1);
        _toggleChat.Visible = true;
        FitViewerChat();
    }

    private void ToggleViewerChat()
    {
        if (_viewerChat is not { } panel) return;
        var open = !panel.Visible;
        panel.Visible = open;
        _toggleChat.Text = open ? "Thu chat" : "Mở chat";
        FitViewerChat();
        if (open) panel.FocusEditor();
        else _toggleChat.Focus();
    }

    private void FitViewerChat()
    {
        if (_viewerChat is { } panel)
            panel.Width = Math.Min(this.ScalePixels(340), Math.Max(this.ScalePixels(170), ClientSize.Width * 40 / 100));
    }

    private void ToggleViewerFullscreen()
    {
        ResetDesktopInput();
        if (_restoreViewer is { } saved)
        {
            _restoreViewer = null;
            FormBorderStyle = saved.Border;
            WindowState = FormWindowState.Normal;
            Bounds = saved.Bounds;
            WindowState = saved.State;
            _fullscreen.Text = "Toàn màn hình";
        }
        else
        {
            var screen = Screen.FromControl(this).Bounds;
            _restoreViewer = (WindowState == FormWindowState.Normal ? Bounds : RestoreBounds, WindowState, FormBorderStyle);
            WindowState = FormWindowState.Normal;
            FormBorderStyle = FormBorderStyle.None;
            Bounds = screen;
            _fullscreen.Text = "Thoát toàn màn hình";
        }
    }

    protected override bool ProcessCmdKey(ref Message message, Keys keys)
    {
        if (keys == (Keys.Control | Keys.Shift | Keys.F11))
        {
            ToggleViewerFullscreen();
            return true;
        }
        return base.ProcessCmdKey(ref message, keys);
    }
}

internal sealed class RemoteViewerChatPanel : UserControl
{
    internal const int RecentLimit = 36;
    private readonly CancellationToken _end;
    private readonly Func<long> _revision;
    private readonly Func<CancellationToken, Task<IReadOnlyList<ChatMessage>>> _read;
    private readonly Func<string, Task> _send;
    private readonly Action<string> _saveDraft;
    private readonly Guid _conversation, _me, _peerId;
    private readonly string _peer;
    private readonly RichTextBox _history = new() { Dock = DockStyle.Fill, ReadOnly = true, DetectUrls = false,
        BorderStyle = BorderStyle.None, AccessibleName = "Tin nhắn gần đây trong phiên hỗ trợ",
        BackColor = Theme.Surface, ForeColor = Theme.Ink, ScrollBars = RichTextBoxScrollBars.Vertical };
    private readonly PromptTextBox _editor = new() { Dock = DockStyle.Fill, Multiline = true, AcceptsReturn = true,
        MaxLength = 16000, AccessibleName = "Soạn tin trong phiên hỗ trợ", PlaceholderText = "Nhập tin nhắn…" };
    private readonly Button _sendButton = Theme.Button("Gửi", UiIcon.Send);
    private readonly Label _status = Theme.Label("");
    private readonly System.Windows.Forms.Timer _updates = new() { Interval = 800 };
    private bool _reading, _sending, _closing;
    private long _shownRevision = long.MinValue;
    private string _historyText = "";

    internal RemoteViewerChatPanel(Guid conversation, Guid me, Guid peerId, string peer, string initialDraft,
        Func<long> revision, Func<CancellationToken, Task<IReadOnlyList<ChatMessage>>> read, Func<string, Task> send,
        Action<string> saveDraft, CancellationToken end)
    {
        _conversation = conversation; _me = me; _peerId = peerId; _peer = peer; _revision = revision;
        _read = read; _send = send; _saveDraft = saveDraft; _end = end;
        BackColor = Theme.Surface;
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5, Padding = new Padding(6) };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 45));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var title = Theme.Label("Chat riêng", 10, true);
        title.AutoSize = false; title.AutoEllipsis = true; title.Dock = DockStyle.Fill;
        _status.ForeColor = Theme.Muted;
        UiInteraction.Wrap(_status, this);
        layout.Controls.Add(title, 0, 0); layout.Controls.Add(_history, 0, 1);
        layout.Controls.Add(_editor, 0, 2); layout.Controls.Add(_sendButton, 0, 3); layout.Controls.Add(_status, 0, 4);
        Controls.Add(layout);
        _editor.Text = initialDraft;
        _editor.TextChanged += (_, _) => { _saveDraft(_editor.Text); UpdateEditor(); };
        _editor.KeyDown += async (_, e) =>
        {
            if (e.KeyCode != Keys.Enter || e.Modifiers != Keys.None || _editor.IsComposing) return;
            e.Handled = e.SuppressKeyPress = true;
            await SendAsync();
        };
        _sendButton.Click += async (_, _) => await SendAsync();
        _updates.Tick += async (_, _) => await RefreshChatAsync();
        VisibleChanged += async (_, _) =>
        {
            if (_closing) return;
            if (!Visible) { _updates.Stop(); return; }
            if (IsDisposed || _end.IsCancellationRequested) return;
            _updates.Start();
            await RefreshChatAsync();
        };
        UpdateEditor();
    }

    internal void FocusEditor() => _editor.Focus();

    private void UpdateEditor()
    {
        _sendButton.Enabled = !_sending && !string.IsNullOrWhiteSpace(_editor.Text);
        _editor.ReadOnly = _sending;
    }

    private async Task SendAsync()
    {
        if (_sending || _closing || IsDisposed || _end.IsCancellationRequested || string.IsNullOrWhiteSpace(_editor.Text)) return;
        var draft = _editor.Text;
        _sending = true; UpdateEditor(); _status.Text = "Đang gửi…";
        try
        {
            await _send(draft.Trim());
            // Clear the saved draft even if the window closed during a successful store write.
            _saveDraft("");
            if (IsDisposed || _end.IsCancellationRequested) return;
            _editor.Clear();
            _status.Text = "";
            await RefreshChatAsync();
        }
        catch (Exception)
        {
            if (!IsDisposed && !_end.IsCancellationRequested)
                _status.Text = "Chưa gửi được. Bản nháp vẫn được giữ.";
        }
        finally
        {
            _sending = false;
            if (!IsDisposed && !_end.IsCancellationRequested) UpdateEditor();
        }
    }

    private async Task RefreshChatAsync()
    {
        if (_reading || _closing || IsDisposed || !Visible || _end.IsCancellationRequested) return;
        var revision = _revision();
        if (_shownRevision == revision) return;
        _reading = true;
        try
        {
            var messages = await _read(_end);
            if (IsDisposed || !Visible || _end.IsCancellationRequested) return;
            var text = string.Join("\r\n\r\n", messages.Where(m => m.ConversationId == _conversation && !m.IsDeletedLocal &&
                (m.SenderUserId == _me || m.SenderUserId == _peerId)).Select(Describe));
            if (!string.Equals(text, _historyText, StringComparison.Ordinal))
            {
                var follow = _historyText.Length == 0 ||
                    _history.GetCharIndexFromPosition(new Point(_history.ClientSize.Width - 2, _history.ClientSize.Height - 2)) >= _history.TextLength - 2;
                var selection = _history.SelectionStart;
                _historyText = text;
                _history.Text = text;
                _history.SelectionStart = follow ? _history.TextLength : Math.Min(selection, _history.TextLength);
                _history.ScrollToCaret();
            }
            _shownRevision = revision;
        }
        catch (Exception)
        {
            if (!IsDisposed && !_end.IsCancellationRequested && !_sending)
                _status.Text = "Chưa tải được tin. LanChat sẽ thử lại.";
        }
        finally { _reading = false; }
    }

    private string Describe(ChatMessage message)
    {
        var speaker = message.SenderUserId == _me ? "Bạn" : _peer;
        var time = message.CreatedAtTicks > 0 && message.CreatedAtTicks <= DateTime.MaxValue.Ticks
            ? new DateTime(message.CreatedAtTicks, DateTimeKind.Utc).ToLocalTime().ToString("HH:mm") + " · " : "";
        return time + speaker + "\r\n" + (message.IsRecalled ? "Tin nhắn đã được thu hồi" :
            string.IsNullOrWhiteSpace(message.Text) ? "Tệp đính kèm · xem ở khung chat chính" : message.Text);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_closing) { _closing = true; _updates.Stop(); _updates.Dispose(); }
        base.Dispose(disposing);
    }
}
