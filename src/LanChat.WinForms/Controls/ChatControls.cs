using System.Drawing.Drawing2D;
using System.Globalization;
using LanChat.Domain;
using LanChat.Application;
using LanChat.WinForms.Forms;
using ChatMessage = LanChat.Domain.Message;

namespace LanChat.WinForms.Controls;

public sealed class MessageBubbleControl : UserControl
{
    private static readonly Color SentBackground = Color.FromArgb(237, 244, 255);
    private static readonly Color SentBorder = Color.FromArgb(201, 219, 245);
    private static readonly Color SystemBackground = Color.FromArgb(235, 240, 247);

    /// <summary>Các màu nền và chữ của bubble, dùng cho tin nhắn của người gửi khác.</summary>
    private static readonly (Color Background, Color Ink)[] DefaultSenderColors =
    [
        (Color.FromArgb(221, 233, 255), Color.FromArgb(37, 78, 161)),   // Xanh dương
        (Color.FromArgb(218, 239, 231), Color.FromArgb(26, 100, 77)),   // Xanh lá
        (Color.FromArgb(242, 229, 252), Color.FromArgb(107, 56, 137)),  // Tím
        (Color.FromArgb(251, 232, 219), Color.FromArgb(144, 69, 35)),   // Nâu cam
        (Color.FromArgb(252, 226, 235), Color.FromArgb(143, 56, 88))    // Hồng
    ];

    /// <summary>Lấy danh sách màu bubble cho người gửi. Ghi đè trong lớp dẫn xuất (nếu class không sealed).</summary>
    protected (Color Background, Color Ink)[] SenderColors => DefaultSenderColors;
    private readonly TableLayoutPanel _card = new() { ColumnCount = 1, RowCount = 6, Margin = Padding.Empty };
    private readonly PersonNameLabel _sender = Theme.NameLabel("", 9, true);
    private readonly ReplyQuoteControl _quote = new();
    private readonly MentionTextControl _body = new();
    private readonly DeliveryStatusLabel _state = new() { AutoSize = false, Font = Theme.GetFont(8, false), ForeColor = Theme.Muted };
    private readonly FlowLayoutPanel _files = new() { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, Margin = Padding.Empty };
    private readonly FlowLayoutPanel _pictures = new() { Dock = DockStyle.Fill, WrapContents = true, Margin = Padding.Empty };
    private ChatImageService? _images;
    private AttachmentActions? _attachmentActions;
    private bool _updatingHeight;
    private (int Width, int Dpi) _layoutSize;
    private (int Maximum, int Gutter, int AvatarSpace) _layoutConstraints;
    private readonly ContextMenuStrip _menu = new ThemeMenuStrip();
    private readonly ContextMenuStrip _reactionMenu = new ThemeMenuStrip();
    private readonly CheckBox _select = new()
    {
        Visible = false,
        AutoSize = false,
        AccessibleName = "Chọn tin nhắn",
        AccessibleRole = AccessibleRole.CheckButton,
        AccessibleDescription = "Nhấn để chọn hoặc bỏ chọn tin nhắn",
        Margin = Padding.Empty
    };
    private bool _selectionMode, _selected, _settingSelection;
    internal event Action<Guid, bool>? SelectionChanged;
    private ChatMessage? _message;
    private Presentation? _presentation;
    private sealed record Presentation(Guid Id, Guid Sender, string Text, long CreatedAt, MessageKind Kind,
        bool Edited, bool Recalled, bool Forwarded, MessageStatus Status, string? LastError, int ReadCount, string Name,
        string? Department, string Reactions, ReplyQuote? Quote, bool Own, bool StartsGroup, bool Unread, bool SeparateBefore, bool ShowDate, string Mentions);
    private readonly IconButton _reply = Theme.Icon(UiIcon.Reply, "Trả lời");
    private readonly IconButton _react = Theme.Icon(UiIcon.Heart, "Cảm xúc");
    private readonly IconButton _more = Theme.Icon(UiIcon.More, "Thao tác khác");
    private readonly FlowLayoutPanel _actions = new() { Dock = DockStyle.Fill, WrapContents = false, Margin = Padding.Empty };
    private readonly Panel _footer = new() { Dock = DockStyle.Fill, Margin = Padding.Empty };
    private ToolTip? _toolTips;
    private bool _own, _startsGroup, _unread, _separateBefore;
    private AttachmentDto[] _attachments = [];
    private Rectangle _bubbleBounds, _avatarBounds;
    private Color _border;
    private (Color Background, Color Ink) _avatarColor;
    private string _initials = "";
    internal Guid MessageId => _message?.Id ?? Guid.Empty;
    internal bool Highlighted { get => _highlighted; set { if (_highlighted == value) return; _highlighted = value; Invalidate(); } }
    private bool _highlighted;
    private UiPreferences _appearance = new();
    internal void ApplyPreferences(UiPreferences preferences)
    {
        _appearance = preferences;
        foreach (AttachmentItemControl item in _pictures.Controls) item.SetResourceSaving(preferences.SaveSystemResources);
        _body.Font = Theme.GetFont(preferences.MessageFontSize, false);
        UpdateLayout();
    }
    public event Action<ChatMessage, string>? ActionRequested;
    public event Action<AttachmentDto>? FileRequested;
    internal event Action<AttachmentDto, AttachmentCommand>? AttachmentCommandRequested;
    internal event Action<Guid, Guid>? QuoteRequested;
    private readonly ChatDrawingCache _drawing;

    public MessageBubbleControl() : this(null) { }

    internal MessageBubbleControl(ChatDrawingCache? drawing)
    {
        _drawing = drawing ?? new ChatDrawingCache();
        Size = new Size(400, 120); Margin = Padding.Empty;
        BackColor = Theme.Canvas; DoubleBuffered = true; ResizeRedraw = true;
        _card.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        foreach (var control in new Control[] { _sender, _quote, _body, _pictures, _files, _footer })
        {
            _card.RowStyles.Add(new RowStyle(SizeType.Absolute, 0));
            _card.Controls.Add(control, 0, _card.RowStyles.Count - 1);
        }
        foreach (var label in new Label[] { _sender, _state })
        {
            label.AutoSize = false; label.Margin = Padding.Empty; label.UseMnemonic = false;
        }
        _sender.AutoEllipsis = true;
        _state.AutoEllipsis = true;
        _state.Dock = _actions.Dock = DockStyle.None;
        _footer.Controls.AddRange([_state, _actions]);
        Controls.Add(_card);
        Controls.Add(_select);
        _select.CheckedChanged += (_, _) => { if (!_settingSelection && _message is not null) SelectionChanged?.Invoke(_message.Id, _select.Checked); };
        _quote.Click += (_, _) =>
        {
            if (_message is { IsRecalled: false, ReplyToMessageId: Guid id } message)
                QuoteRequested?.Invoke(message.ConversationId, id);
        };
        foreach (var (caption, action, icon) in new[] { ("Trả lời", "reply", UiIcon.Reply), ("Sao chép", "copy", UiIcon.Copy),
            ("Chuyển tiếp", "forward", UiIcon.Forward), ("Chọn nhiều", "select", UiIcon.Check), ("Sửa", "edit", UiIcon.Edit), ("Thu hồi", "recall", UiIcon.Restore),
            ("Xóa phía tôi", "delete", UiIcon.Delete) })
        {
            var item = _menu.Items.Add(caption, UiIcons.ForMenu(icon)); item.Tag = action;
            item.Click += (_, _) => { if (_message is not null) { if (action == "copy") UiInteraction.Copy(this, _message.Text); else ActionRequested?.Invoke(_message, action); } };
        }
        var reactions = new ToolStripMenuItem("Cảm xúc", UiIcons.ForMenu(UiIcon.Heart)); reactions.Tag = "react";
        void AddReaction(string caption, string action)
        {
            void SelectReaction(object? sender, EventArgs e)
            {
                if (_message is { IsRecalled: false, Kind: not MessageKind.System } message)
                    ActionRequested?.Invoke(message, action);
            }
            var icon = action == "unreact" ? UiIcons.ForMenu(UiIcon.Close) : null;
            reactions.DropDownItems.Add(caption, icon, SelectReaction);
            _reactionMenu.Items.Add(caption, icon, SelectReaction);
        }
        foreach (var emoji in new[] { "👍", "❤️", "😂", "😮", "😢" }) AddReaction(emoji, "react:" + emoji);
        AddReaction("Gỡ cảm xúc của tôi", "unreact");
        _menu.Items.Add(reactions);
        var saveAll = _menu.Items.Add("Lưu tất cả đính kèm của tin…", UiIcons.ForMenu(UiIcon.Save));
        saveAll.Tag = "save-all";
        saveAll.Click += (_, _) => { if (_message is not null) ActionRequested?.Invoke(_message, "save-all"); };
        _menu.Opening += (_, _) => saveAll.Visible = _attachments.Length > 1;
        foreach (var button in new[] { _reply, _react, _more })
        {
            button.MinimumSize = Size.Empty; button.AutoSize = false;
            button.FlatAppearance.BorderSize = 0;
            button.FlatAppearance.MouseOverBackColor = Theme.Selection;
            button.Padding = Padding.Empty;
            button.Margin = Padding.Empty;
            _actions.Controls.Add(button);
        }
        _reply.Click += (_, _) => { if (_message is { IsRecalled: false } m) ActionRequested?.Invoke(m, "reply"); };
        _react.Click += (_, _) =>
        {
            var below = _react.PointToScreen(new Point(0, _react.Height));
            var workingArea = Screen.FromControl(_react).WorkingArea;
            var size = _reactionMenu.GetPreferredSize(Size.Empty);
            var x = Math.Max(workingArea.Left, Math.Min(below.X, workingArea.Right - size.Width));
            var y = below.Y + size.Height <= workingArea.Bottom ? below.Y : below.Y - _react.Height - size.Height;
            var anchor = _react.PointToClient(new Point(x, Math.Max(workingArea.Top, y)));
            _reactionMenu.Show(_react, anchor);
        };
        _more.Click += (_, _) => _menu.Show(_more, new Point(0, _more.Height));
        Disposed += (_, _) => { _menu.Dispose(); _reactionMenu.Dispose(); };
        _menu.Opening += (_, _) => { foreach (ToolStripItem item in _menu.Items) item.Enabled = _message is not null && _message.Kind != MessageKind.System && ((string?)item.Tag == "delete" || (!_message.IsRecalled && ((string?)item.Tag is not ("edit" or "recall") || _own))); };
        ContextMenuStrip = _card.ContextMenuStrip = _sender.ContextMenuStrip = _body.ContextMenuStrip = _state.ContextMenuStrip = _menu;
        if (drawing is null)
        {
            Disposed += (_, _) => _drawing.Dispose();
            SizeChanged += (_, _) => EnsureLayout();
            DpiChangedAfterParent += (_, _) => EnsureLayout();
        }
    }
    public void ConfigureImages(ChatImageService images) => _images = images;
    internal void SetSelection(bool mode, bool selected, bool selectable)
    {
        if (_selectionMode == mode && _selected == selected && _select.Enabled == selectable) return;
        var reflow = _selectionMode != mode;
        _selectionMode = mode; _selected = selected; _settingSelection = true;
        try { _select.Visible = mode; _select.Enabled = selectable; _select.Checked = selected; }
        finally { _settingSelection = false; }
        if (reflow) UpdateLayout(); else Invalidate();
    }
    internal void ConfigureAttachments(AttachmentActions actions) => _attachmentActions = actions;

    internal void AttachActionToolTips(ToolTip toolTips)
    {
        _toolTips = toolTips;
        var buttons = new[] { _reply, _react, _more };
        foreach (var button in buttons) toolTips.SetToolTip(button, button.AccessibleName);
        Disposed += (_, _) =>
        {
            foreach (var button in buttons) toolTips.SetToolTip(button, "");
            toolTips.SetToolTip(_state, "");
        };
    }

    internal void EnsureLayout()
    {
        if (_layoutSize != (Width, this.LayoutDpi())) UpdateLayout(reuseMeasurements: true);
    }

    private void UpdateLayout(bool reuseMeasurements = false)
    {
        if (_updatingHeight || _message is null) return;
        _updatingHeight = true;
        var previousDpi = _layoutSize.Dpi;
        _layoutSize = (Width, this.LayoutDpi());
        try
        {
            var scale = ChatDrawingCache.ForDpi(_layoutSize.Dpi);
            var system = _message.Kind == MessageKind.System;
            var gutter = Math.Min(scale.Pixels(8), Width / 8);
            var selectionSpace = _selectionMode ? scale.Pixels(26) : 0;
            var avatarSpace = !system && Width >= scale.Pixels(130) ? scale.Pixels(34) : 0;
            var maximum = Math.Max(1, Math.Min(Width - gutter * 2 - avatarSpace - selectionSpace, scale.Pixels(system ? 480 : 620)));
            int CardLeft(int cardWidth) => system ? selectionSpace + (Width - selectionSpace - cardWidth) / 2 :
                _own ? Width - gutter - avatarSpace - cardWidth : gutter + selectionSpace + avatarSpace;

            var constraints = (maximum, gutter, avatarSpace);
            if (reuseMeasurements && previousDpi == _layoutSize.Dpi && _layoutConstraints == constraints && !_bubbleBounds.IsEmpty)
            {
                // In a wide viewport the bubble is already capped. Moving it
                // is enough; do not remeasure its text, files or table rows.
                var delta = CardLeft(_bubbleBounds.Width) - _bubbleBounds.Left;
                if (delta != 0)
                {
                    _card.Left += delta;
                    _bubbleBounds.Offset(delta, 0);
                    if (_own && !_avatarBounds.IsEmpty) _avatarBounds.Offset(delta, 0);
                    Invalidate();
                }
                return;
            }
            _layoutConstraints = constraints;
            var insetX = Math.Min(scale.Pixels(10), (maximum - 1) / 2);
            var insetY = scale.Pixels(_appearance.Density == UiDensity.Compact ? 3 : _appearance.Density == UiDensity.Comfortable ? 8 : 5);
            var measurementWidth = Math.Max(1, maximum - insetX * 2);
            int TextWidth(string text, Font font) => _drawing.Measure(text, font, measurementWidth, _layoutSize.Dpi).Width;
            var buttonSize = new Size(scale.Pixels(26), scale.Pixels(24));
            foreach (Button button in _actions.Controls) button.Size = buttonSize;
            var actionsWidth = system ? 0 : buttonSize.Width * 3;
            var natural = Math.Max(scale.Pixels(184), Math.Min(TextWidth(_state.Text, _state.Font) + _state.Padding.Horizontal, scale.Pixels(220)) + actionsWidth + scale.Pixels(12));
            natural = Math.Max(natural, TextWidth(_body.Text, _body.Font));
            if (_startsGroup) natural = Math.Max(natural, Math.Min(TextWidth(_sender.Text, _sender.Font), scale.Pixels(240)));
            if (_presentation?.Quote is not null) natural = Math.Max(natural, scale.Pixels(300));
            var pictureWidth = scale.Pixels(176);
            if (_pictures.Controls.Count > 0)
            {
                var padding = scale.Pixels(6);
                foreach (AttachmentItemControl item in _pictures.Controls) pictureWidth = Math.Max(pictureWidth, item.ActionWidth + padding);
                natural = Math.Max(natural, Math.Min(3, _pictures.Controls.Count) * (pictureWidth + scale.Pixels(4)));
            }
            foreach (AttachmentItemControl item in _files.Controls) natural = Math.Max(natural, item.PreferredRowWidth);
            var cardWidth = Math.Max(1, Math.Min(maximum, natural + insetX * 2));
            var contentWidth = Math.Max(1, cardWidth - insetX * 2);
            var x = CardLeft(cardWidth);
            var y = scale.Pixels(_startsGroup ? 8 : _appearance.Density == UiDensity.Compact ? 1 : _appearance.Density == UiDensity.Comfortable ? 5 : 2) + (_separateBefore ? 2 : 0);
            if (_selectionMode) _select.SetBounds(gutter, y + scale.Pixels(6), scale.Pixels(20), scale.Pixels(20));

            _card.SuspendLayout();
            var picturesHeight = 0;
            if (_pictures.Controls.Count > 0)
            {
                var tileWidth = Math.Max(1, Math.Min(pictureWidth, contentWidth));
                var gap = scale.Pixels(4);
                var columns = Math.Max(1, contentWidth / (tileWidth + gap));
                tileWidth = Math.Max(1, Math.Min(tileWidth, contentWidth / columns - gap));
                foreach (AttachmentItemControl item in _pictures.Controls)
                {
                    item.Margin = new Padding(0, 0, scale.Pixels(4), scale.Pixels(4)); item.FitWidth(tileWidth);
                }
                var rows = (_pictures.Controls.Count + columns - 1) / columns;
                picturesHeight = rows * (_pictures.Controls[0].Height + scale.Pixels(4));
            }
            var filesHeight = 0;
            foreach (AttachmentItemControl item in _files.Controls)
            {
                item.Margin = new Padding(0, 0, 0, scale.Pixels(4)); item.FitWidth(contentWidth);
                filesHeight += item.Height + item.Margin.Vertical;
            }
            var bodyHeight = _body.Text.Length == 0 ? 0 :
                _drawing.Measure(_body.Text, _body.Font, contentWidth, _layoutSize.Dpi).Height + scale.Pixels(4);
            _body.Margin = new Padding(0, 0, 0, bodyHeight > 0 && _attachments.Length > 0 ? scale.Pixels(4) : 0);
            var top = scale.Pixels(2);
            var showQuickActions = !system && contentWidth >= scale.Pixels(174);
            _reply.Visible = _react.Visible = showQuickActions;
            actionsWidth = system ? 0 : buttonSize.Width * (showQuickActions ? 3 : 1);
            var footerHeight = Math.Max(_state.PreferredHeight, system ? 0 : buttonSize.Height) + top;
            _actions.SetBounds(contentWidth - actionsWidth, top, actionsWidth, buttonSize.Height);
            _state.SetBounds(0, top, Math.Max(1, contentWidth - actionsWidth - (system ? 0 : scale.Pixels(6))), footerHeight - top);
            _quote.Margin = new Padding(0, 0, 0, scale.Pixels(4));
            var quoteHeight = _quote.HeightForWidth(contentWidth);
            var senderHeight = !system && _startsGroup ? _sender.PreferredHeight + scale.Pixels(2) : 0;
            var replyHeight = quoteHeight == 0 ? 0 : quoteHeight + _quote.Margin.Vertical;
            var textHeight = bodyHeight + _body.Margin.Vertical;
            void SetRowHeight(int row, int height)
            {
                if (_card.RowStyles[row].Height != height) _card.RowStyles[row].Height = height;
            }

            SetRowHeight(0, senderHeight);
            SetRowHeight(1, replyHeight);
            SetRowHeight(2, textHeight);
            SetRowHeight(3, picturesHeight);
            SetRowHeight(4, filesHeight);
            SetRowHeight(5, footerHeight);
            var height = senderHeight + replyHeight + textHeight + picturesHeight + filesHeight + footerHeight;
            _card.SetBounds(x + insetX, y + insetY, contentWidth, height);
            _card.ResumeLayout(true);
            _bubbleBounds = new Rectangle(x, y, cardWidth, height + insetY * 2);
            _avatarBounds = avatarSpace == 0 || !_startsGroup ? Rectangle.Empty : new Rectangle(_own ? _bubbleBounds.Right + scale.Pixels(6) : gutter + selectionSpace,
                y + scale.Pixels(2), scale.Pixels(26), scale.Pixels(26));
            var rowHeight = Math.Max(_bubbleBounds.Bottom, _avatarBounds.Bottom) + scale.Pixels(2);
            if (Height != rowHeight) Height = rowHeight;
            Invalidate();
        }
        finally { _updatingHeight = false; }
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        DrawDividerLine(e.Graphics);
        DrawBubbleBackground(e.Graphics);
        DrawAvatar(e.Graphics);
    }

    private void DrawDividerLine(Graphics g)
    {
        if (!_separateBefore) return;
        var y = this.ScalePixels(8);
        var width = Math.Max(0, Width - this.ScalePixels(16));
        if (width <= 0) return;
        using var divider = new SolidBrush(Theme.Border);
        g.FillRectangle(divider, this.ScalePixels(8), y, width, 1);
    }

    private void DrawBubbleBackground(Graphics g)
    {
        if (_bubbleBounds.Width <= 1 || _bubbleBounds.Height <= 1) return;

        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        if (!g.ClipBounds.IntersectsWith(Rectangle.Inflate(_bubbleBounds, 1, 1))) return;

        var diameter = Math.Min(this.ScalePixels(12), Math.Min(_bubbleBounds.Width, _bubbleBounds.Height));
        var path = _drawing.RoundedOutline(_bubbleBounds, diameter);

        using var fill = new SolidBrush(_card.BackColor);
        g.FillPath(fill, path);

        var borderColor = (_highlighted, _selected) switch
        {
            (true, _) => Theme.Blue,
            (false, true) => Theme.Blue,
            _ => _unread ? Color.FromArgb(151, 183, 231) : Theme.Adapt(_border)
        };
        var borderWidth = (_highlighted, _selected) switch { (true, _) => 2f, (false, true) => 2f, _ => 1f };
        using var edge = new Pen(borderColor, borderWidth);
        g.DrawPath(edge, path);
    }

    private void DrawAvatar(Graphics g)
    {
        if (_avatarBounds.IsEmpty || g.ClipBounds.IsEmpty) return;
        if (!g.ClipBounds.IntersectsWith(_avatarBounds)) return;

        using var brush = new SolidBrush(_avatarColor.Background);
        g.FillEllipse(brush, _avatarBounds);

        TextRenderer.DrawText(g, _initials, _sender.Font, _avatarBounds, _avatarColor.Ink,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
    }

    internal void Bind(ChatMessage m, MessageDetails? details, bool own, bool startsGroup, bool unread, bool separateBefore = false, Guid localUser = default)
    {
        var name = details?.SenderName?.Trim();
        if (string.IsNullOrWhiteSpace(name)) name = own ? "Bạn" : "Người dùng";
        var files = m.IsRecalled ? Array.Empty<AttachmentDto>() : details?.Attachments ?? [];
        var sentAt = new DateTime(m.CreatedAtTicks, DateTimeKind.Utc).ToLocalTime();
        var showDate = sentAt.Date != DateTime.Today;
        var presentation = new Presentation(m.Id, m.SenderUserId, m.Text, m.CreatedAtTicks, m.Kind, m.IsEdited, m.IsRecalled,
            m.ForwardedFromMessageId.HasValue, m.Status, m.LastError, details?.ReadCount ?? 0, name!, details?.SenderDepartment,
            string.Join("  ", details?.Reactions ?? []), m.IsRecalled ? null : details?.Quote, own, startsGroup, unread, separateBefore, showDate, string.Join(";", (details?.Mentions ?? []).Where(v => v.UserIds.Contains(localUser)).Select(v => $"{v.Start}:{v.Length}")));
        if (_message?.Id != m.Id) { _menu.Close(); _reactionMenu.Close(); }
        _message = m;
        if (_presentation == presentation && _attachments.SequenceEqual(files))
        {
            EnsureLayout();
            return;
        }
        _presentation = presentation;
        _own = own; _startsGroup = startsGroup; _unread = unread; _separateBefore = separateBefore;
        var system = m.Kind == MessageKind.System;
        _card.SuspendLayout();
        try
        {
            _avatarColor = own ? SenderColors[0] : SenderColors[(int)((uint)m.SenderUserId.GetHashCode() % SenderColors.Length)];
            var sender = new PersonName(name!, details?.SenderDepartment);
            _sender.SetName(sender);
            _sender.ForeColor = Theme.Adapt(_avatarColor.Ink);
            _initials = Initials(name!);
            AccessibleName = system ? "Thông báo nhóm" : sender.ToString() + (unread ? " · Chưa đọc" : "");
            _sender.Visible = !system && startsGroup;
            _actions.Visible = !system;
            foreach (var button in _actions.Controls.OfType<Button>()) button.Enabled = !m.IsRecalled || button == _more;
            _quote.Bind(m.IsRecalled ? null : details?.Quote, own);

            var timestamp = sentAt.ToString(showDate ? "dd/MM HH:mm" : "HH:mm");
            var delivery = MessageDeliveryPresentation.For(m, details?.ReadCount ?? 0);
            _state.Icon = own && !system ? delivery.Icon : null;
            _state.Text = timestamp + (m.IsEdited ? " · Đã sửa" : "") + (own && !system ? " · " + delivery.Text : "") +
                (details is null ? "" : "  " + string.Join("  ", details.Reactions));
            _toolTips?.SetToolTip(_state, sentAt.ToString("dd/MM/yyyy HH:mm") + (own && !system ? "\n" + delivery.Detail : ""));
            _state.ForeColor = own && !system ? delivery.Color : Theme.Muted;
            _card.BackColor = system ? Theme.Adapt(SystemBackground) : own ? Theme.Adapt(SentBackground) : Theme.Surface;
            _border = own && !system ? SentBorder : Theme.Border;
            foreach (Button button in _actions.Controls) { button.BackColor = _card.BackColor; button.ForeColor = Theme.Muted; }
            _body.BindText(m.Text, details?.Mentions ?? [], localUser, m.ForwardedFromMessageId.HasValue ? "↗ Đã chuyển tiếp\n" : "",
                _card.BackColor, system ? Theme.Muted : Theme.Ink, system);
            _state.TextAlign = system ? ContentAlignment.MiddleCenter : ContentAlignment.MiddleLeft;
            _actions.FlowDirection = FlowDirection.LeftToRight;
            BindAttachments(files);
            UpdateLayout();
        }
        finally { _card.ResumeLayout(true); }
    }

    private static string Initials(string name)
    {
        var words = name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var first = StringInfo.GetNextTextElement(words[0]);
        return (words.Length == 1 ? first : first + StringInfo.GetNextTextElement(words[words.Length - 1])).ToUpperInvariant();
    }

    private void BindAttachments(AttachmentDto[] files)
    {
        if (_attachments.SequenceEqual(files)) return;
        _attachments = files;
        foreach (Control c in _files.Controls.Cast<Control>().ToArray()) c.Dispose();
        foreach (Control c in _pictures.Controls.Cast<Control>().ToArray()) c.Dispose();
        foreach (var file in files)
        {
            var item = new AttachmentItemControl(file, _images, _attachmentActions);
            item.SetResourceSaving(_appearance.SaveSystemResources);
            item.Selected += f => FileRequested?.Invoke(f);
            item.CommandRequested += (f, command) => AttachmentCommandRequested?.Invoke(f, command);
            Theme.AddAtCurrentDpi(_images is not null && ChatImageService.IsImage(file) ? _pictures : _files, item);
        }
    }
    public void EnsureImagesLoaded() { foreach (AttachmentItemControl item in _pictures.Controls) item.EnsureImageLoaded(); }

#if DEBUG
    internal void ClickActionsForVerification(string emoji)
    {
        if (_reply.Icon != UiIcon.Reply || _react.Icon != UiIcon.Heart || !_reply.Visible || !_react.Visible)
            throw new InvalidOperationException("Thiếu nút biểu tượng Trả lời hoặc Cảm xúc.");
        _react.PerformClick();
        if (!_reactionMenu.Visible) throw new InvalidOperationException("Nút trái tim chưa mở danh sách cảm xúc.");
        _reactionMenu.Items.Cast<ToolStripItem>().Single(item => item.Text == emoji).PerformClick();
        _reactionMenu.Close();
        _reply.PerformClick();
    }
#endif
}

public sealed class MessageListControl : UserControl
{
    private readonly FlowLayoutPanel _flow = new BufferedFlowLayoutPanel { Anchor = AnchorStyles.Top | AnchorStyles.Left, AutoScroll = true, FlowDirection = FlowDirection.TopDown,
        WrapContents = false, BackColor = Theme.Canvas, Padding = new Padding(0, 0, 0, 10) };
    private readonly Label _unreadDivider = Theme.Label("Tin nhắn chưa đọc", 9, true);
    private readonly ToolTip _actionToolTips = new();
    private readonly ChatDrawingCache _drawing = new();
    private readonly Dictionary<Guid, MessageBubbleControl> _bubbles = [];
    private readonly Queue<MessageBubbleControl> _prepared = new();
    private bool IsBoundBubble(MessageBubbleControl bubble) =>
        _bubbles.TryGetValue(bubble.MessageId, out var current) && ReferenceEquals(current, bubble);
    private Guid? _conversation;
    private bool _resizing, _dpiLayoutQueued, _binding;
    private readonly System.Windows.Forms.Timer _resizeTimer = new() { Interval = 90 };
    private (int Width, int Dpi) _viewportLayout;
    private Guid? _firstNewMessage;
    private Guid? _lastMessage;
    private Guid? _highlight;
    private readonly MessageSelection _selection = new();
    private UiPreferences _appearance = new();
    internal void ApplyPreferences(UiPreferences preferences)
    {
        _appearance = preferences;
        var followEnd = AtBottom;
        var anchor = _flow.Controls.OfType<MessageBubbleControl>().FirstOrDefault(c => IsBoundBubble(c) && c.Bottom > 0);
        var top = anchor?.Top ?? 0;
        _flow.SuspendLayout();
        try { foreach (var bubble in _bubbles.Values.Concat(_prepared)) bubble.ApplyPreferences(preferences); }
        finally { _flow.ResumeLayout(true); }
        if (followEnd) ScrollToEnd(); else if (anchor is not null) ScrollTo(anchor.Top - top);
    }
    internal bool Selecting => _selection.Active;
    internal int MessageCount => _selection.Available;
    internal Guid[] ForwardIds => _selection.ForwardIds;
    internal QrText SelectedText => _selection.Text;
    internal event Action? SelectionChanged;
    internal void BeginSelection(Guid? messageId = null)
    {
        if (messageId is Guid id && !_selection.CanSelect(id)) return;
        _selection.Begin();
        if (messageId is Guid selected) _selection.Select(selected, true);
        RefreshSelection(true);
    }
    internal void EndSelection() { _selection.End(); RefreshSelection(true); }
    internal void SelectAll() { _selection.All(); RefreshSelection(false); }
    internal void ClearSelection() { _selection.Clear(); RefreshSelection(false); }
    private void RefreshSelection(bool preserveViewport)
    {
        var followEnd = AtBottom;
        var anchor = _flow.Controls.OfType<MessageBubbleControl>().FirstOrDefault(c => IsBoundBubble(c) && c.Bottom > 0);
        var top = anchor?.Top ?? 0;
        _flow.SuspendLayout();
        try { foreach (var pair in _bubbles) pair.Value.SetSelection(_selection.Active, _selection.IsSelected(pair.Key), _selection.CanSelect(pair.Key)); }
        finally { _flow.ResumeLayout(true); }
        if (preserveViewport) { if (followEnd) ScrollToEnd(); else if (anchor is not null) ScrollTo(anchor.Top - top); }
        SelectionChanged?.Invoke();
    }
    public event Action<bool>? NewMessages;
    public event Action? ReachedBottom;
    private ChatImageService? _images;
    private AttachmentActions? _attachmentActions;
    public event Action<ChatMessage, string>? ActionRequested;
    public event Action<AttachmentDto>? FileRequested;
    internal event Action<AttachmentDto, AttachmentCommand>? AttachmentCommandRequested;
    internal event Action<Guid, Guid>? QuoteRequested;
    public MessageListControl()
    {
        Dock = DockStyle.Fill; BackColor = Theme.Canvas; Controls.Add(_flow);
        _unreadDivider.Dock = DockStyle.None;
        _unreadDivider.AutoSize = false;
        _unreadDivider.TextAlign = ContentAlignment.MiddleCenter;
        _unreadDivider.Margin = Padding.Empty;
        _unreadDivider.BackColor = Theme.Canvas;
        _unreadDivider.Paint += (_, e) =>
        {
            var halfText = TextRenderer.MeasureText(_unreadDivider.Text, _unreadDivider.Font).Width / 2 + this.ScalePixels(12);
            var x = _unreadDivider.Width / 2; var y = _unreadDivider.Height / 2;
            var inset = this.ScalePixels(14);
            if (x - halfText <= inset) return;
            using var line = new Pen(_unreadDivider.ForeColor);
            e.Graphics.DrawLine(line, inset, y, x - halfText, y);
            e.Graphics.DrawLine(line, x + halfText, y, _unreadDivider.Width - inset, y);
        };
        Disposed += (_, _) =>
        {
            _resizeTimer.Stop();
            _resizeTimer.Dispose();
            _unreadDivider.Dispose();
            _actionToolTips.Dispose();
            _drawing.Dispose();
        };
        _resizeTimer.Tick += (_, _) => { _resizeTimer.Stop(); ResizeItems(); };
        HandleCreated += (_, _) => ResizeItems();
        ClientSizeChanged += (_, _) => QueueResize();
        DpiChangedAfterParent += (_, _) => QueueDpiLayout();
        _flow.Scroll += (_, _) => OnScrolled();
        _flow.MouseWheel += (_, _) => OnScrolled();
    }
    private void OnScrolled()
    {
        if (_binding || _resizing) return;
        LoadVisibleImages();
        if (AtBottom) { NewMessages?.Invoke(false); ReachedBottom?.Invoke(); }
    }
    private void LoadVisibleImages()
    {
        var viewportHeight = _flow.ClientSize.Height;
        foreach (var bubble in _bubbles.Values)
            if (bubble.Bottom > 0 && bubble.Top < viewportHeight) bubble.EnsureImagesLoaded();
    }
    public void ConfigureImages(ChatImageService images) { _images = images; foreach (var bubble in _bubbles.Values) bubble.ConfigureImages(images); }

    internal void ConfigureAttachments(AttachmentActions actions) { _attachmentActions = actions; foreach (var bubble in _bubbles.Values) bubble.ConfigureAttachments(actions); }

    private void QueueResize()
    {
        if (!IsHandleCreated || IsDisposed || _resizing || _binding) return;
        _resizeTimer.Stop();
        if (!_dpiLayoutQueued && (_flow.Size != ClientSize || _viewportLayout != (ItemWidth, this.LayoutDpi()))) _resizeTimer.Start();
    }

    private void QueueDpiLayout()
    {
        if (_dpiLayoutQueued || !IsHandleCreated || IsDisposed) return;
        // DPI changes also scale the native children. Reconcile their custom
        // geometry after that pass, without waiting for the interactive resize timer.
        _resizeTimer.Stop();
        _dpiLayoutQueued = true;
        BeginInvoke((Action)(() =>
        {
            _dpiLayoutQueued = false;
            if (!IsDisposed) ResizeItems();
        }));
    }

    private void ResizeItems()
    {
        var size = ClientSize;
        if (_resizing || size.Width <= 0 || size.Height <= 0) return;
        var viewport = (Width: ItemWidth, Dpi: this.LayoutDpi());
        var reflow = _viewportLayout != viewport;
        if (!reflow && _flow.Size == size) return;
        _viewportLayout = viewport;
        _resizing = true;
        try
        {
            var followEnd = !_binding && AtBottom;
            var anchor = !_binding && !followEnd ? _flow.Controls.OfType<MessageBubbleControl>().FirstOrDefault(c => IsBoundBubble(c) && c.Bottom > 0) : null;
            var anchorTop = anchor?.Top ?? 0;
            var width = viewport.Width;
            _flow.SuspendLayout();
            try
            {
                // Commit the viewport and its rows together. Leaving the flow
                // un-docked keeps WinForms from laying out every child per pixel.
                _flow.Size = size;
                if (reflow && !_binding)
                {
                    foreach (var bubble in _bubbles.Values)
                    {
                        bubble.Width = width;
                        bubble.EnsureLayout();
                    }
                }
                if (reflow) _unreadDivider.Size = new Size(width, _unreadDivider.PreferredHeight + this.ScalePixels(14));
            }
            finally { _flow.ResumeLayout(true); }
            if (followEnd) ScrollToEnd();
            else if (anchor is not null) ScrollTo(anchor.Top - anchorTop);
        }
        finally { _resizing = false; }
    }
    private int ItemWidth
    {
        get
        {
            var scrollBar = SystemInformation.GetVerticalScrollBarWidthForDpi(this.LayoutDpi());
            var viewport = ClientSize.Width - scrollBar;
            return Math.Max(1, viewport - _flow.Padding.Horizontal - this.ScalePixels(2));
        }
    }
    private MessageBubbleControl CreateBubble(bool hidden = false)
    {
        var bubble = new MessageBubbleControl(_drawing) { Visible = !hidden };
        bubble.SelectionChanged += (id, selected) => { _selection.Select(id, selected); RefreshSelection(false); };
        bubble.ActionRequested += (message, action) => ActionRequested?.Invoke(message, action);
        bubble.FileRequested += file => FileRequested?.Invoke(file);
        bubble.AttachmentCommandRequested += (file, command) => AttachmentCommandRequested?.Invoke(file, command);
        if (_attachmentActions is not null) bubble.ConfigureAttachments(_attachmentActions);
        bubble.QuoteRequested += (conversationId, messageId) => QuoteRequested?.Invoke(conversationId, messageId);
        if (_images is not null) bubble.ConfigureImages(_images);
        Theme.AddAtCurrentDpi(_flow, bubble);
        bubble.ApplyPreferences(_appearance);
        bubble.AttachActionToolTips(_actionToolTips);
        return bubble;
    }

    internal async Task PrepareAsync(int count, CancellationToken ct, Func<bool>? isCurrent = null)
    {
        // Construct native windows in small batches so the first long history
        // does not monopolize the UI thread. Existing rows cover later switches.
        while (_bubbles.Count + _prepared.Count < count)
        {
            ct.ThrowIfCancellationRequested();
            if (IsDisposed || isCurrent?.Invoke() == false) return;
            for (var i = 0; i < 4 && _bubbles.Count + _prepared.Count < count; i++)
            {
                var bubble = CreateBubble(hidden: true); _prepared.Enqueue(bubble);
                CreateHandles(bubble);
            }
            await Task.Delay(1, ct);
        }
        ct.ThrowIfCancellationRequested();

        static void CreateHandles(Control control)
        {
            _ = control.Handle;
            foreach (Control child in control.Controls) CreateHandles(child);
        }
    }
    internal void Bind(Guid conversation, IReadOnlyList<ChatMessage> messages, Guid localUser, MessageDetails[] details, bool search = false)
    {
        var changedConversation = _conversation != conversation;
        _selection.Bind(messages, changedConversation);
        var followEnd = changedConversation || AtBottom;
        var firstVisible = _flow.Controls.OfType<MessageBubbleControl>().FirstOrDefault(c => IsBoundBubble(c) && c.Bottom > 0);
        var anchorId = firstVisible?.MessageId;
        var anchorTop = firstVisible?.Top ?? 0;
        var last = messages.Count == 0 ? (Guid?)null : messages[messages.Count - 1].Id;
        var byId = new Dictionary<Guid, MessageDetails>(details.Length);
        foreach (var detail in details) byId[detail.Message.Id] = detail;
        var ids = new HashSet<Guid>(messages.Select(x => x.Id));
        var reusable = new Queue<MessageBubbleControl>();
        var width = ItemWidth;
        _binding = true;
        _flow.SuspendLayout();
        try
        {
            if (changedConversation)
            {
                _conversation = conversation;
                _firstNewMessage = _highlight = null;
            }
            var firstUnread = search ? null : messages.FirstOrDefault(m => IsUnread(m, localUser));
            if (firstUnread is not null) _firstNewMessage = firstUnread.Id;
            var markerId = !search && _firstNewMessage is Guid id && ids.Contains(id) ? _firstNewMessage : null;
            _unreadDivider.Text = firstUnread is null ? "Tin nhắn mới" : "Tin nhắn chưa đọc";
            _unreadDivider.ForeColor = firstUnread is null ? Theme.Muted : Theme.Blue;
            _unreadDivider.Visible = markerId.HasValue;
            if (markerId.HasValue && _unreadDivider.Parent is null) _flow.Controls.Add(_unreadDivider);
            // Reuse in visual order; dictionary slot reuse can reverse the rows
            // and otherwise force a native z-order change for every message.
            foreach (var removed in _flow.Controls.OfType<MessageBubbleControl>()
                .Where(bubble => IsBoundBubble(bubble) && !ids.Contains(bubble.MessageId)).ToArray())
            { reusable.Enqueue(removed); _bubbles.Remove(removed.MessageId); }

            ChatMessage? previous = null;
            var index = 0;
            foreach (var m in messages)
            {
                var hasDivider = m.Id == markerId;
                if (hasDivider) SetPosition(_unreadDivider, index++);
                if (!_bubbles.TryGetValue(m.Id, out var bubble))
                {
                    if (reusable.Count > 0) bubble = reusable.Dequeue();
                    else if (_prepared.Count > 0) bubble = _prepared.Dequeue();
                    else bubble = CreateBubble();
                    _bubbles.Add(m.Id, bubble);
                }
                bubble.Width = width;
                byId.TryGetValue(m.Id, out var detail);
                var startsGroup = hasDivider || previous is null || m.Kind == MessageKind.System || previous.Kind == MessageKind.System ||
                    previous.SenderUserId != m.SenderUserId || Math.Abs(m.CreatedAtTicks - previous.CreatedAtTicks) >= TimeSpan.FromMinutes(5).Ticks;
                bubble.Bind(m, detail, m.SenderUserId == localUser, startsGroup, IsUnread(m, localUser), separateBefore: previous is not null &&
                    previous.Kind != MessageKind.System && m.Kind != MessageKind.System && previous.SenderUserId != m.SenderUserId, localUser: localUser);
                bubble.Visible = true;
                bubble.Highlighted = m.Id == _highlight;
                bubble.SetSelection(_selection.Active, _selection.IsSelected(m.Id), _selection.CanSelect(m.Id));
                SetPosition(bubble, index++);
                previous = m;
            }
            // Keep one page of native controls warm when switching from a long
            // conversation to a short one, rather than rebuilding them on return.
            while (reusable.Count > 0)
            {
                var unused = reusable.Dequeue(); unused.Visible = false;
                if (_prepared.Count < 80) _prepared.Enqueue(unused); else unused.Dispose();
            }
            while (_prepared.Count > 80) _prepared.Dequeue().Dispose();
            ResizeItems();
            _flow.ResumeLayout(true);

            if (changedConversation && firstUnread is not null) ScrollTo(_unreadDivider.Top);
            else if (followEnd) ScrollToEnd();
            else if (anchorId is Guid messageId && _bubbles.TryGetValue(messageId, out var anchor)) ScrollTo(anchor.Top - anchorTop);
            if (AtBottom) NewMessages?.Invoke(false);
            else if (changedConversation || _lastMessage != last) NewMessages?.Invoke(true);
            _lastMessage = last;
        }
        finally
        {
            while (reusable.Count > 0) reusable.Dequeue().Dispose();
            _flow.ResumeLayout(true); _binding = false;
        }
        LoadVisibleImages();
        SelectionChanged?.Invoke();
    }

    private void SetPosition(Control child, int index)
    { if (_flow.Controls.GetChildIndex(child) != index) _flow.Controls.SetChildIndex(child, index); }

    private static bool IsUnread(ChatMessage message, Guid localUser) =>
        message.Kind != MessageKind.System && message.SenderUserId != localUser && !message.IsRead;

    public bool AtBottom => !_flow.VerticalScroll.Visible ||
        _flow.VerticalScroll.Value + _flow.VerticalScroll.LargeChange >= _flow.VerticalScroll.Maximum - this.ScalePixels(24);

    private void ScrollTo(int delta) => _flow.AutoScrollPosition = new Point(0, Math.Max(0, delta - _flow.AutoScrollPosition.Y));

    public void ScrollToEnd()
    {
        if (_flow.Controls.Count > 0)
            _flow.AutoScrollPosition = new Point(0, Math.Max(0, _flow.VerticalScroll.Maximum));
        NewMessages?.Invoke(false);
    }
    internal bool FocusMessage(Guid id)
    {
        if (!_bubbles.TryGetValue(id, out var bubble)) return false;
        ClearHighlight();
        _flow.ScrollControlIntoView(bubble); bubble.Highlighted = true; _highlight = id;
        bubble.EnsureImagesLoaded();
        return true;
    }

    internal void ClearHighlight()
    {
        if (_highlight is Guid last && _bubbles.TryGetValue(last, out var old)) old.Highlighted = false;
        _highlight = null;
    }
}

public sealed record ComposerSubmission(string Text, string[] Files, Guid? ReplyTo, Guid? EditId)
{ public MessageMention[] Mentions { get; init; } = []; }

internal sealed record ComposerDraft(string Text, string[] Files, Guid? Reply, Guid? Edit, string Context, ComposerDraft? BeforeEdit = null)
{
    public MessageMention[] Mentions { get; init; } = [];
    public bool HasContent => Text.Length > 0 || Files.Length > 0 || Reply.HasValue || Edit.HasValue;
    public IEnumerable<string> AllFiles => Files.Concat(BeforeEdit?.AllFiles ?? []);
}

public sealed partial class ChatInputControl : UserControl
{
    private const int AttachmentBarHeight = 34;
    internal const int BaseHeight = 72 + AttachmentBarHeight;
    private const int ContextHeight = 26;
    private const int EditorHeight = 60;
    private const int PreviewHeight = 84;
    private const int MaxFiles = 20;
    private const int MaxPendingSends = 8;
    private readonly PromptTextBox _text = new() { Multiline = true, Dock = DockStyle.Fill, MaxLength = 16000, ScrollBars = ScrollBars.Vertical, ShowColorEmoji = true,
        PlaceholderText = "Nhập tin nhắn…  Enter để gửi · Shift+Enter để xuống dòng" };
    private readonly Button _send = Theme.Button("Gửi", UiIcon.Send);
    private readonly TableLayoutPanel _root = Theme.Stack(6);
    private readonly LinkLabel _feedback = new() { Dock = DockStyle.Fill, Font = Theme.GetFont(9, false), Margin = new Padding(5, 1, 5, 1) };
    private readonly ToolTip _feedbackTip = new();
    private string _feedbackMessage = "";
    private readonly FlowLayoutPanel _previews = new BufferedFlowLayoutPanel { Dock = DockStyle.Fill, AutoScroll = true, WrapContents = false };
    private readonly LinkLabel _context = new IconLinkLabel(UiIcon.Close) { Dock = DockStyle.Fill, AutoEllipsis = true, AutoSize = false };
    private readonly List<string> _paths = [];
    private readonly Button _addFiles = Theme.Icon(UiIcon.File, "Thêm tệp");
    private readonly Button _addFolder = Theme.Icon(UiIcon.Folder, "Thêm thư mục");
    private readonly Button _pasteImage = Theme.Icon(UiIcon.Paste, "Dán ảnh");
    private readonly Button _captureImage = Theme.Icon(UiIcon.Capture, "Chụp vùng màn hình (ẩn LanChat)");
    private readonly Button _captureWithLanChat = Theme.Icon(UiIcon.Camera, "Chụp vùng màn hình (có LanChat)");
    private readonly Button _windowsEmoji = Theme.Icon(UiIcon.Heart, "Chọn emoji Windows (Win + .)");
    private DraftImageStore? _draftImages;
    private CancellationToken _draftLifetime;
    private Guid? _replyTo, _editId;
    private ComposerDraft? _beforeEdit;
    private int _draftGeneration;
    private int _pendingSends;
    private Guid _composerConversation;
    private readonly List<(Guid Conversation, ComposerDraft Draft)> _failedSends = [];
    private bool _processingImage, _heightQueued;
    internal IEnumerable<string> FailedDraftFiles => _failedSends.SelectMany(item => item.Draft.AllFiles);

    internal void SetComposerConversation(Guid? conversation)
    {
        if (_composerConversation == (conversation ?? Guid.Empty)) return;
        _composerConversation = conversation ?? Guid.Empty;
        _draftGeneration++;
        SetSuggestion(null, false);
    }
    private int _requestedHeight, _editorHeight = EditorHeight;
    public event Func<ComposerSubmission, Task>? SendRequested;
    public event Action<int>? HeightRequested;
    internal event Action? DraftFilesChanged;
    internal void ApplyPreferences(UiPreferences preferences)
    {
        _text.Font = Theme.GetFont(preferences.MessageFontSize, false);
        _gifSuggestion.SetResourceSaving(preferences.SaveSystemResources);
        QueueHeight();
    }
    internal bool IsWorking => _pendingSends > 0 || _processingImage;
    internal bool IsImeComposing => _text.IsComposing;
    internal void FocusEditor() { if (_text.CanFocus && !_processingImage) _text.Focus(); }
    private bool CanAttach => Enabled && !_processingImage && !_editId.HasValue;
    private int CompactEditorPixels => Math.Max(_send.GetPreferredSize(Size.Empty).Height + _send.Margin.Vertical,
        _text.Font.Height * 2 + _text.Margin.Vertical + SystemInformation.BorderSize.Height * 2);
    private int CompactEditorHeight => Math.Max(EditorHeight, (int)Math.Ceiling(CompactEditorPixels * 96d / this.LayoutDpi()));
    internal int MinimumHeight => Math.Max(BaseHeight, AttachmentBarHeight + (int)Math.Ceiling((CompactEditorPixels + Padding.Vertical + _root.Margin.Vertical) * 96d / this.LayoutDpi())) +
        (_context.Text.Length > 0 ? ContextHeight : 0) + (_feedback.Text.Length > 0 ? ContextHeight : 0) + SuggestionHeight;
    public ChatInputControl()
    {
        Dock = DockStyle.Fill; Padding = new Padding(10, 6, 10, 6); BackColor = Theme.Surface;
        _root.RowStyles.Add(new RowStyle(SizeType.Absolute, 0));
        _root.RowStyles.Add(new RowStyle(SizeType.Absolute, 0));
        _root.RowStyles.Add(new RowStyle(SizeType.Absolute, 0));
        _root.RowStyles.Add(new RowStyle(SizeType.Absolute, this.ScalePixels(AttachmentBarHeight)));
        _root.RowStyles.Add(new RowStyle(SizeType.Absolute, 0));
        _root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty };
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var attachmentBar = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, Margin = Padding.Empty };
        Button[] attachmentButtons = [_addFiles, _addFolder, _pasteImage, _captureImage, _captureWithLanChat, _windowsEmoji];
        var toolTips = new ToolTip();
        foreach (var button in attachmentButtons)
        {
            button.AutoSize = false;
            toolTips.SetToolTip(button, button.AccessibleName);
            attachmentBar.Controls.Add(button);
        }
        _send.Anchor = AnchorStyles.Top | AnchorStyles.Left;
        _send.AccessibleName = "Gửi tin nhắn";
        layout.Controls.Add(_text, 0, 0); layout.Controls.Add(_send, 1, 0);
        _feedback.AutoSize = false; _feedback.AutoEllipsis = true; _feedback.UseMnemonic = false;
        _feedback.ForeColor = Theme.Error; _feedback.AccessibleRole = AccessibleRole.StatusBar;
        _root.Controls.Add(_context, 0, 0);
        _root.Controls.Add(_previews, 0, 1);
        _root.Controls.Add(_feedback, 0, 2);
        _root.Controls.Add(attachmentBar, 0, 3);
        _root.Controls.Add(_suggestions, 0, 4);
        _root.Controls.Add(layout, 0, 5);
        Controls.Add(_root);
        void FitButtons()
        {
            var compact = _root.ClientSize.Width < this.ScalePixels(360);
            _send.MinimumSize = new Size(this.ScalePixels(compact ? 56 : 80), this.ScalePixels(32));
        }

        void FitAttachmentBar()
        {
            _root.RowStyles[3].Height = this.ScalePixels(AttachmentBarHeight);
            foreach (var button in attachmentButtons)
            {
                button.MinimumSize = new Size(this.ScalePixels(32), this.ScalePixels(29));
                button.Size = button.MinimumSize;
                button.Margin = new Padding(0, 0, this.ScalePixels(4), 0);
            }
        }
        _root.SizeChanged += (_, _) => { FitButtons(); FitPreviews(); QueueHeight(); };
        DpiChangedAfterParent += (_, _) => { FitButtons(); FitAttachmentBar(); UpdateLayoutHeight(); };
        _addFiles.Click += (_, _) =>
        {
            using var dialog = new OpenFileDialog { Multiselect = true, Title = "Chọn tệp đính kèm", Filter = "Tất cả tệp|*.*" };
            if (dialog.ShowDialog(this) == DialogResult.OK) AddFiles(dialog.FileNames);
        };
        _addFolder.Click += (_, _) => SelectFolder();
        _pasteImage.Click += async (_, _) => await PasteImageAsync();
        _captureImage.Click += async (_, _) => await CaptureImageAsync(hideOwner: true);
        _captureWithLanChat.Click += async (_, _) => await CaptureImageAsync(hideOwner: false);
        _windowsEmoji.Click += (_, _) => { if (_text.Focus()) WindowsEmoji.OpenPicker(); };
        Task PasteImageAsync() => PrepareImageAsync(() =>
            Clipboard.GetDataObject() is { } data ? ClipboardDraftImage.Read(data) : null, "Anh-dan", "Không có ảnh PNG hoặc bitmap trong bảng nhớ tạm.");
        Task CaptureImageAsync(bool hideOwner) => PrepareImageAsync(() =>
            (TopLevelControl as Form ?? FindForm()) is { } owner ? RegionCaptureForm.CaptureRegion(owner, hideOwner) : null, "Anh-chup");
        Disposed += (_, _) => { toolTips.Dispose(); _feedbackTip.Dispose(); };
        _context.LinkClicked += (_, _) => ResetContext();
        _feedback.LinkClicked += (_, _) => RestoreFailedSend();
        InstallDrop(this); InstallDrop(_text); InstallDrop(_previews);
        _send.Click += async (_, _) => await SendAsync();
        _text.Margin = new Padding(3, 4, 3, 5);
        _text.AccessibleName = "Nhập tin nhắn";
        _text.TryPasteImage = TryPasteImage;
        InitializeMentions();
        InitializeSuggestions();
        _text.TextChanged += (_, _) => { UpdateButtons(); QueueHeight(); };
        _text.SizeChanged += (_, _) => QueueHeight();
        _text.FontChanged += (_, _) => QueueHeight();
        _text.HandleCreated += (_, _) => QueueHeight();
        _text.KeyDown += async (_, e) => { if (e.KeyCode == Keys.Enter && !e.Shift && !_text.IsComposing) { e.SuppressKeyPress = true; await SendAsync(); } };
        FitButtons();
        FitAttachmentBar();
        UpdateButtons();
    }

    internal void ConfigureDraftImages(DraftImageStore store, CancellationToken lifetime)
    {
        _draftImages = store;
        _draftLifetime = lifetime;
        UpdateButtons();
    }

    private bool TryPasteImage()
    {
        if (!CanAttach || _draftImages is null) return false;
        try
        {
            if (Clipboard.GetDataObject() is not { } data || !ClipboardDraftImage.PreferImageOnPaste(data)) return false;
            _ = PrepareImageAsync(() => ClipboardDraftImage.Read(data), "Anh-dan", "Không đọc được ảnh trong bảng nhớ tạm.");
            return true;
        }
        catch (System.Runtime.InteropServices.ExternalException) { return false; }
    }

    private Task PrepareImageAsync(Func<Bitmap?> read, string prefix, string? missing = null) =>
        PrepareDraftImageAsync(async store =>
        {
            using var image = read();
            return image is null
                ? ((string Path, Bitmap Thumbnail)?)null
                : await store.StageAsync(image, prefix, _draftLifetime);
        }, missing);

    private async Task PrepareDraftImageAsync(Func<DraftImageStore, Task<(string Path, Bitmap Thumbnail)?>> stage, string? missing = null)
    {
        if (!CanAttach || _draftImages is not { } store) return;
        if (_paths.Count >= MaxFiles)
        {
            ShowImageIssue("Mỗi tin nhắn đính kèm tối đa 20 tệp.");
            return;
        }

        var generation = _draftGeneration;
        _processingImage = true;
        UpdateButtons();
        try
        {
            var result = await stage(store);
            if (result is not { } staged)
            {
                if (missing is not null) ShowImageIssue(missing);
                return;
            }
            if (IsDisposed || _draftLifetime.IsCancellationRequested || generation != _draftGeneration || !Enabled)
            {
                store.Discard(staged.Path, staged.Thumbnail);
                return;
            }
            store.Keep(staged.Path, staged.Thumbnail);
            _paths.Add(staged.Path);
            RefreshPreviews();
            _text.Focus();
        }
        catch (OperationCanceledException) when (_draftLifetime.IsCancellationRequested) { }
        catch (Exception ex) { if (!IsDisposed) ShowImageIssue(UiText.HideIpAddresses(ex.Message)); }
        finally
        {
            _processingImage = false;
            if (!IsDisposed)
            {
                UpdateButtons();
                DraftFilesChanged?.Invoke();
            }
        }
    }

    private void ShowImageIssue(string message) => SetFeedback(message);

    protected override bool ProcessCmdKey(ref System.Windows.Forms.Message msg, Keys keyData)
    {
        if (keyData == Keys.Escape && !_processingImage && (_editId.HasValue || _replyTo.HasValue))
        { ResetContext(); FocusEditor(); return true; }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    private void SetFeedback(string message)
    {
        _feedbackMessage = message;
        RefreshFeedback();
    }

    private void RefreshFeedback()
    {
        var message = _feedbackMessage;
        _feedback.ForeColor = message.Length == 0 ? Theme.Muted : Theme.Error;
        if (message.Length == 0 && _pendingSends > 0)
            message = _pendingSends == MaxPendingSends ? "Hàng chờ gửi đang đầy." : $"Đang xử lý {_pendingSends} lượt gửi…";
        var hasFailedSend = _failedSends.Any(item => item.Conversation == _composerConversation);
        if (hasFailedSend) message = message.Length == 0 ? "Khôi phục tin chưa gửi" : message + " · Khôi phục tin chưa gửi";
        _feedback.Text = message;
        _feedback.Links.Clear();
        if (hasFailedSend)
        {
            _feedback.LinkColor = Theme.Error;
            _feedback.Links.Add(message.Length - "Khôi phục tin chưa gửi".Length, "Khôi phục tin chưa gửi".Length);
        }
        _feedbackTip.SetToolTip(_feedback, message); UpdateLayoutHeight();
    }

    private void UpdateButtons()
    {
        var canAttach = !_processingImage && !_editId.HasValue;
        _addFiles.Enabled = _addFolder.Enabled = canAttach;
        _pasteImage.Enabled = _captureImage.Enabled = _captureWithLanChat.Enabled = canAttach && _draftImages is not null;
        _send.Enabled = !_processingImage && _pendingSends < MaxPendingSends && (!string.IsNullOrWhiteSpace(_text.Text) || (!_editId.HasValue && _paths.Count > 0));
        _send.Text = _editId.HasValue ? "Lưu sửa" : "Gửi";
        QueueSuggestions();
    }

    private void SelectFolder()
    {
        var owner = TopLevelControl ?? this;
        try
        {
            using var dialog = new FolderPickerDialog();
            if (dialog.ShowDialog(owner) == DialogResult.OK && dialog.SelectedPath is string path) AddFiles([path]);
        }
        catch (Exception ex)
        {
            UiInteraction.Warn(this, ex.Message, "Không thêm được thư mục");
        }
    }

    private async Task SendAsync()
    {
        if (_processingImage || !_send.Enabled || SendRequested is not { } send) return;
        var draft = Draft();
        var conversation = _composerConversation;
        var submission = new ComposerSubmission(draft.Text, draft.Files, draft.Reply, draft.Edit) { Mentions = draft.Mentions };
        _pendingSends++;
        if (draft.Edit.HasValue) RestoreDraft(draft.BeforeEdit);
        else ResetDraft();
        var generation = _draftGeneration;
        FocusEditor();
        try { await send(submission); }
        catch (OperationCanceledException) when (_draftLifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!IsDisposed)
            {
                if (_composerConversation == conversation && generation == _draftGeneration && !Draft().HasContent)
                    RestoreDraft(draft);
                else
                    _failedSends.Add((conversation, draft));
                SetFeedback(_composerConversation == conversation
                    ? "Chưa gửi được: " + UiText.HideIpAddresses(ex.Message)
                    : "Có tin chưa gửi ở hội thoại trước.");
            }
        }
        finally
        {
            _pendingSends--;
            if (!IsDisposed)
            {
                RefreshFeedback();
                UpdateButtons();
                DraftFilesChanged?.Invoke();
            }
        }
    }

    private void RestoreFailedSend()
    {
        var index = _failedSends.FindIndex(item => item.Conversation == _composerConversation);
        if (index < 0 || _processingImage) return;
        if (Draft().HasContent)
        {
            SetFeedback("Hãy gửi hoặc xóa nội dung đang soạn trước khi khôi phục.");
            return;
        }
        var draft = _failedSends[index].Draft;
        _failedSends.RemoveAt(index);
        RestoreDraft(draft);
        FocusEditor();
    }
    public void InstallDrop(Control control)
    {
        control.AllowDrop = true;
        control.DragEnter += (_, e) => e.Effect = CanAttach && e.Data?.GetDataPresent(DataFormats.FileDrop) == true ? DragDropEffects.Copy : DragDropEffects.None;
        control.DragDrop += (_, e) => { if (CanAttach && e.Data?.GetData(DataFormats.FileDrop) is string[] paths) AddFiles(paths); };
    }
    public void AddFiles(IEnumerable<string> paths)
    {
        if (!CanAttach) return;
        SetFeedback("");
        var missing = 0; var overflow = 0; var added = 0;
        foreach (var path in paths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!File.Exists(path) && !Directory.Exists(path)) { missing++; continue; }
            if (_paths.Contains(path, StringComparer.OrdinalIgnoreCase)) continue;
            if (_paths.Count >= MaxFiles) { overflow++; continue; }
            _paths.Add(path); added++;
        }
        RefreshPreviews();
        UpdateButtons();
        if (missing > 0 || overflow > 0) ShowImageIssue($"Đã thêm {added} mục." +
            (missing > 0 ? $" {missing} mục không còn tồn tại hoặc không truy cập được." : "") +
            (overflow > 0 ? $" {overflow} mục vượt giới hạn 20 tệp mỗi tin nhắn." : ""));
    }
    private void RefreshPreviews()
    {
        _previews.SuspendLayout();
        try
        {
            foreach (Control control in _previews.Controls.Cast<Control>().ToArray()) control.Dispose();
            foreach (var path in _paths)
            {
                var preview = new AttachmentPreviewControl(path, _draftImages?.Thumbnail(path));
                preview.RemoveRequested += () =>
                {
                    _paths.Remove(path);
                    RefreshPreviews();
                };
                Theme.AddAtCurrentDpi(_previews, preview);
            }
        }
        finally { _previews.ResumeLayout(true); }
        UpdateLayoutHeight();
        UpdateButtons();
        DraftFilesChanged?.Invoke();
    }
    private void QueueHeight()
    {
        if (_heightQueued || IsDisposed || !IsHandleCreated) return;
        _heightQueued = true;
        BeginInvoke((Action)(() => { _heightQueued = false; if (!IsDisposed) UpdateLayoutHeight(); }));
    }
    private void UpdateLayoutHeight()
    {
        var contextHeight = this.ScalePixels(_context.Text.Length > 0 ? ContextHeight : 0);
        var feedbackHeight = this.ScalePixels(_feedback.Text.Length > 0 ? ContextHeight : 0);
        if (_root.RowStyles[0].Height != contextHeight) _root.RowStyles[0].Height = contextHeight;
        if (_root.RowStyles[2].Height != feedbackHeight) _root.RowStyles[2].Height = feedbackHeight;
        var suggestionHeight = this.ScalePixels(SuggestionHeight);
        if (_root.RowStyles[4].Height != suggestionHeight) _root.RowStyles[4].Height = suggestionHeight;
        var suggestionSize = new Size(this.ScalePixels(48), this.ScalePixels(34));
        if (_emojiSuggestion.Size != suggestionSize) _emojiSuggestion.Size = suggestionSize;
        suggestionSize.Width = this.ScalePixels(64);
        if (_gifSuggestion.Size != suggestionSize) _gifSuggestion.Size = suggestionSize;
        var lines = _text.IsHandleCreated ? Math.Max(1, _text.GetLineFromCharIndex(_text.TextLength) + 1) : 1;
        var lineHeight = (int)Math.Ceiling(_text.Font.GetHeight() * 96d / this.LayoutDpi());
        var compact = CompactEditorHeight;
        _editorHeight = compact + Math.Max(0, Math.Min(8, lines) - 2) * lineHeight;
        var requested = MinimumHeight + (_editorHeight - compact) + (_paths.Count > 0 ? PreviewHeight : 0);
        if (_requestedHeight != requested) { _requestedHeight = requested; HeightRequested?.Invoke(requested); }
        FitPreviews();
    }

    private void FitPreviews()
    {
        // When the chat caps our height, keep the attachments reachable and let
        // the text scroll instead of squeezing the preview strip down to zero.
        var available = Math.Max(0, _root.ClientSize.Height - (int)(_root.RowStyles[0].Height + _root.RowStyles[2].Height + _root.RowStyles[3].Height + _root.RowStyles[4].Height) - this.ScalePixels(CompactEditorHeight));
        var height = _paths.Count > 0 ? Math.Min(this.ScalePixels(PreviewHeight), available) : 0;
        if (_root.RowStyles[1].Height != height) _root.RowStyles[1].Height = height;
    }
    public void SetContext(ChatMessage message, bool edit, MessageMention[]? mentions = null)
    {
        if (_processingImage) return;
        if (edit && !_editId.HasValue) _beforeEdit = Draft();
        if (!edit && _editId.HasValue) ResetContext();
        _replyTo = edit ? null : message.Id; _editId = edit ? message.Id : null;
        _context.Text = (edit ? "Sửa: " : "Trả lời: ") + message.Text.NormalizeLines(" ") + "  · Bấm để hủy";
        if (edit) { _paths.Clear(); RefreshPreviews(); RestoreMentions(message.Text, mentions); }
        UpdateButtons();
        UpdateLayoutHeight(); _text.Focus();
    }
    public void ResetContext()
    {
        if (_editId.HasValue) { var draft = _beforeEdit; RestoreDraft(draft); return; }
        _replyTo = null; _context.Text = ""; UpdateButtons(); UpdateLayoutHeight();
    }
    public void ResetDraft() => RestoreDraft(null);
    internal ComposerDraft Draft() => new(_text.Text, _paths.ToArray(), _replyTo, _editId, _context.Text, _beforeEdit) { Mentions = _mentions.Values };
    internal void RestoreDraft(ComposerDraft? draft)
    {
        _draftGeneration++;
        _beforeEdit = draft?.BeforeEdit;
        SetFeedback("");
        RestoreMentions(draft?.Text ?? "", draft?.Mentions); _paths.Clear();
        if (draft is not null) _paths.AddRange(draft.Files);
        _replyTo = draft?.Reply; _editId = draft?.Edit; _context.Text = draft?.Context ?? "";
        UpdateButtons();
        RefreshPreviews();
    }
#if DEBUG
    internal async Task SubmitForVerificationAsync(string text) { _text.Text = text; await SendAsync(); }
    internal Task AddImageForVerificationAsync(Func<Bitmap?> read) => PrepareImageAsync(read, "Anh-thu");
    internal void DropForVerification(string[] files)
    {
        var data = new DataObject(DataFormats.FileDrop, files);
        var args = new DragEventArgs(data, 0, 0, 0, DragDropEffects.Copy, DragDropEffects.None);
        OnDragEnter(args); if (args.Effect != DragDropEffects.Copy) throw new InvalidOperationException("ChatInput không nhận kéo thả tệp.");
        OnDragDrop(args); if (_paths.Count != files.Length) throw new InvalidOperationException("Thiếu tệp trong preview.");
    }
#endif
}

public sealed class ChatViewControl : UserControl
{
    private readonly PersonNameLabel _title = Theme.NameLabel("Chào mừng đến LanChat", 14, true);
    private readonly Label _subtitle = Theme.Label("Chọn một người trong mạng nội bộ để bắt đầu trò chuyện.");
    private readonly MessageListControl _messages = new();
    private readonly Label _loadingView = new() { Dock = DockStyle.Fill, BackColor = Theme.Canvas,
        TextAlign = ContentAlignment.MiddleCenter, Text = "Đang tải tin nhắn…", Visible = false };
    private bool _loading;
    private readonly ChatInputControl _input = new() { Enabled = false };
    private readonly Button _back = Theme.Icon(UiIcon.Previous, "Quay lại danh sách · Alt+Trái");
    internal event Action? BackRequested;
    internal void ShowBackButton(bool visible) { if (_back.Visible != visible) _back.Visible = visible; }
    private readonly Button _find = Theme.Secondary("Tìm tin", UiIcon.Search);
    private readonly Button _info = Theme.Secondary("Thông tin", UiIcon.Info);
    private readonly Button _selectMessages = Theme.Secondary("Chọn nhiều", UiIcon.Check);
    private readonly IconButton _remoteEntry = Theme.Secondary("Điều khiển", UiIcon.Network);
    private readonly IconButton _foldersEntry = Theme.Secondary("Thư mục", UiIcon.Folder);
    private readonly ToolTip _chatToolTips = new();
    internal event Action? RemoteActionsRequested, SharedFolderActionsRequested;
    internal DesktopShareControls DesktopShare { get; } = new();

    internal void SetRemoteAvailable(bool available) => _remoteEntry.Visible = available;

    internal void SetRemoteArmed(bool armed, bool accent)
    {
        var notice = armed ? "Đang cho phép người trong chat này điều khiển" : null;
        _remoteEntry.ForeColor = armed && accent ? Theme.Error : Theme.Ink;
        _remoteEntry.ShowBadge = armed;
        _remoteEntry.AccessibleDescription = notice;
        var tip = notice ?? _remoteEntry.AccessibleName;
        if (_chatToolTips.GetToolTip(_remoteEntry) != tip) _chatToolTips.SetToolTip(_remoteEntry, tip);
    }

    internal void SetSharedFoldersAvailable(bool available, int total = 0, int pinned = 0)
    {
        _foldersEntry.Visible = available;
        _foldersEntry.ShowBadge = pinned > 0;
        var count = total == 0 ? null : $"{total} thư mục · {pinned} đã ghim";
        _foldersEntry.AccessibleDescription = count;
        var tip = count is null ? _foldersEntry.AccessibleName : _foldersEntry.AccessibleName + " · " + count;
        if (_chatToolTips.GetToolTip(_foldersEntry) != tip) _chatToolTips.SetToolTip(_foldersEntry, tip);
    }
    private readonly TableLayoutPanel _selectionBar = new() { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
        ColumnCount = 1, RowCount = 2, Visible = false, Margin = Padding.Empty, Padding = new Padding(8, 2, 8, 2), BackColor = Theme.Surface };
    private readonly TableLayoutPanel _selectionActions = new() { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
        RowCount = 2, Margin = Padding.Empty };
    private readonly Label _selectionStatus = Theme.Label("", 9);
    private readonly Button _allMessages = Theme.Secondary("Chọn tất cả", UiIcon.Check);
    private readonly Button _clearMessages = Theme.Secondary("Bỏ chọn", UiIcon.Close);
    private readonly Button _forwardSelected = Theme.Secondary("Chuyển tiếp", UiIcon.Forward);
    internal event Action<Guid[]>? ForwardRequested;
    private readonly Button _shareQr = Theme.Button("Xuất QR", UiIcon.QrCode);
    private readonly Button _cancelSelection = Theme.Secondary("Hủy chọn", UiIcon.Close);
    private readonly LinkLabel _new = new IconLinkLabel(UiIcon.Down)
        { Text = "Tin mới", Visible = false, Anchor = AnchorStyles.Right | AnchorStyles.Bottom, BackColor = Theme.Surface };
    public event Action<bool>? PanelRequested;
    public event Action? ReadRequested;
    private readonly IconLinkLabel _older = new(UiIcon.Up)
        { Text = "Xem tin nhắn cũ hơn", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, Visible = false };
    public event Func<ComposerSubmission, Task>? SendRequested;
    public event Func<Task>? OlderRequested;
    public event Action<ChatMessage, string>? ActionRequested;
    public event Action<AttachmentDto>? FileRequested;
    internal event Action<AttachmentDto, AttachmentCommand>? AttachmentCommandRequested;
    internal event Action<Guid, Guid>? QuoteRequested;
    internal event Action? DraftFilesChanged;
    public ChatViewControl()
    {
        Dock = DockStyle.Fill;
        var layout = Theme.Stack(8);
        var header = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 7, RowCount = 1, Margin = Padding.Empty };
        header.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize)); header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _back.Visible = false; _back.Click += (_, _) => BackRequested?.Invoke();
        header.Controls.Add(_back, 0, 0); header.Controls.Add(_title, 1, 0); header.Controls.Add(_selectMessages, 2, 0); header.Controls.Add(_find, 3, 0); header.Controls.Add(_info, 6, 0);
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.Controls.Add(_foldersEntry, 4, 0);
        header.Controls.Add(_remoteEntry, 5, 0);
        _remoteEntry.Visible = _foldersEntry.Visible = false;
        _remoteEntry.AccessibleName = "Điều khiển từ xa";
        _foldersEntry.AccessibleName = "Các thư mục luôn được chia sẻ";
        _remoteEntry.Click += (_, _) => RemoteActionsRequested?.Invoke();
        _foldersEntry.Click += (_, _) => SharedFolderActionsRequested?.Invoke();
        _find.AccessibleName = "Tìm tin";
        _info.AccessibleName = "Thông tin";
        _selectMessages.AccessibleName = "Chọn nhiều";
        foreach (var button in new[] { _find, _info, _selectMessages, _remoteEntry, _foldersEntry })
        { button.Font = Theme.GetFont(9, false); button.Margin = new Padding(3, 2, 3, 2); }
        var headerTips = _chatToolTips;
        headerTips.SetToolTip(_back, _back.AccessibleName);
        headerTips.SetToolTip(_find, _find.AccessibleName);
        headerTips.SetToolTip(_remoteEntry, _remoteEntry.AccessibleName);
        headerTips.SetToolTip(_foldersEntry, _foldersEntry.AccessibleName);
        headerTips.SetToolTip(_info, _info.AccessibleName);
        headerTips.SetToolTip(_selectMessages, "Chọn nhiều tin nhắn để xuất QR văn bản");
        headerTips.SetToolTip(_allMessages, "Chọn tất cả tin trong phần lịch sử đang hiển thị; tải tin cũ hơn để chọn thêm.");
        Disposed += (_, _) => headerTips.Dispose();
        (bool Compact, int Dpi)? headerLayout = null;
        void FitHeaderActions()
        {
            var compact = header.ClientSize.Width < this.ScalePixels(610);
            var state = (compact, this.LayoutDpi());
            if (headerLayout == state) return;
            headerLayout = state;
            _find.Text = compact ? "" : _find.AccessibleName;
            _info.Text = compact ? "" : _info.AccessibleName;
            _selectMessages.Text = compact ? "" : _selectMessages.AccessibleName;
            _remoteEntry.Text = compact ? "" : "Điều khiển";
            _foldersEntry.Text = compact ? "" : "Thư mục";
            _remoteEntry.MinimumSize = _foldersEntry.MinimumSize = new Size(this.ScalePixels(compact ? 32 : 88), this.ScalePixels(28));
            _find.MinimumSize = _info.MinimumSize = new Size(this.ScalePixels(compact ? 32 : 78), this.ScalePixels(28));
            _selectMessages.MinimumSize = new Size(this.ScalePixels(compact ? 32 : 84), this.ScalePixels(28));
            var inset = this.ScalePixels(compact ? 3 : 5);
            _find.Padding = _info.Padding = _selectMessages.Padding = _remoteEntry.Padding = _foldersEntry.Padding =
                new Padding(inset, this.ScalePixels(3), inset, this.ScalePixels(3));
        }
        header.SizeChanged += (_, _) => FitHeaderActions();
        DpiChangedAfterParent += (_, _) => FitHeaderActions();
        _find.Click += (_, _) => PanelRequested?.Invoke(true); _info.Click += (_, _) => PanelRequested?.Invoke(false);
        _find.Enabled = _info.Enabled = _selectMessages.Enabled = false;
        _selectionBar.RowStyles.Add(new RowStyle(SizeType.AutoSize)); _selectionBar.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _selectionActions.RowStyles.Add(new RowStyle(SizeType.AutoSize)); _selectionActions.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var selectionButtons = new[] { _allMessages, _clearMessages, _forwardSelected, _shareQr, _cancelSelection };
        foreach (var button in selectionButtons) { button.Dock = DockStyle.Fill; _selectionActions.Controls.Add(button); }
        void FitSelectionActions()
        {
            var cellWidth = selectionButtons.Max(b => b.GetPreferredSize(Size.Empty).Width + b.Margin.Horizontal);
            var columns = _selectionBar.ClientSize.Width - _selectionBar.Padding.Horizontal < cellWidth * 5 ? 2 : 5;
            if (_selectionActions.ColumnCount == columns) return;
            _selectionActions.SuspendLayout(); _selectionActions.RowCount = (selectionButtons.Length + columns - 1) / columns;
            _selectionActions.RowStyles.Clear(); for (var row = 0; row < _selectionActions.RowCount; row++) _selectionActions.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            _selectionActions.ColumnCount = columns; _selectionActions.ColumnStyles.Clear();
            for (var i = 0; i < columns; i++) _selectionActions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / columns));
            for (var i = 0; i < selectionButtons.Length; i++) _selectionActions.SetCellPosition(selectionButtons[i], new(i % columns, i / columns));
            _selectionActions.ResumeLayout(true);
        }
        UiInteraction.Wrap(_selectionStatus, _selectionBar); _selectionStatus.UseMnemonic = false;
        _selectionBar.Controls.Add(_selectionActions, 0, 0); _selectionBar.Controls.Add(_selectionStatus, 0, 1);
        _selectionBar.SizeChanged += (_, _) => FitSelectionActions(); FitSelectionActions();
        DpiChangedAfterParent += (_, _) => FitSelectionActions();
        foreach (var button in selectionButtons) button.FontChanged += (_, _) => FitSelectionActions();
        void RefreshSelectionBar()
        {
            _selectionBar.Visible = _messages.Selecting;
            var text = _messages.SelectedText;
            _selectMessages.Enabled = !_loading && _input.Enabled && _messages.MessageCount > 0;
            _shareQr.Enabled = !_loading && text.CanExport;
            _forwardSelected.Enabled = !_loading && _messages.ForwardIds.Length > 0;
            _clearMessages.Enabled = text.Count > 0;
            _selectionStatus.Text = $"Đã chọn {text.Count} tin · {Math.Max(0, text.Bytes)}/{QrText.MaximumBytes} byte UTF-8" +
                (text.Error is null ? " · Chọn trong lịch sử đang hiển thị." : " · " + text.Error);
            _selectionStatus.ForeColor = text.Error is null ? Theme.Muted : Theme.Error;
        }
        _messages.SelectionChanged += RefreshSelectionBar;
        _selectMessages.Click += (_, _) => { if (_messages.Selecting) _messages.EndSelection(); else _messages.BeginSelection(); };
        _allMessages.Click += (_, _) => _messages.SelectAll(); _clearMessages.Click += (_, _) => _messages.ClearSelection();
        _cancelSelection.Click += (_, _) => { _messages.EndSelection(); _selectMessages.Focus(); };
        _forwardSelected.Click += (_, _) => ForwardRequested?.Invoke(_messages.ForwardIds);
        _shareQr.Click += (_, _) => { var text = _messages.SelectedText; if (!text.CanExport) return; using var dialog = new QrShareForm(text); UiInteraction.ShowDialog(dialog, this); };
        var history = new BufferedPanel { Dock = DockStyle.Fill };
        history.Controls.Add(_messages);
        history.Controls.Add(_loadingView);
        _loadingView.BringToFront();
        _messages.NewMessages += value => _new.Visible = value || _returnToLatest;
        _messages.ReachedBottom += () => ReadRequested?.Invoke();
        _new.LinkClicked += async (_, _) => { if (_returnToLatest && OlderRequested is not null) await OlderRequested(); else { _messages.ScrollToEnd(); ReadRequested?.Invoke(); } };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize)); layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 22));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, ChatInputControl.BaseHeight));
        _title.Padding = new Padding(10, 4, 0, 0); _subtitle.Padding = new Padding(10, 0, 0, 0); _subtitle.ForeColor = Theme.Muted;
        _title.AutoSize = false; _title.AutoEllipsis = true; _subtitle.AutoSize = false; _subtitle.AutoEllipsis = true;
        layout.Controls.Add(header, 0, 0); layout.Controls.Add(_subtitle, 0, 1);
        layout.Controls.Add(DesktopShare, 0, 2);
        layout.Controls.Add(_selectionBar, 0, 3); layout.Controls.Add(_older, 0, 4); layout.Controls.Add(history, 0, 5);
        layout.Controls.Add(_new, 0, 6); layout.Controls.Add(_input, 0, 7);
        Controls.Add(layout); _input.SendRequested += async text => { if (SendRequested is not null) await SendRequested(text); };
        _input.DraftFilesChanged += () => DraftFilesChanged?.Invoke();
        var requestedInputHeight = ChatInputControl.BaseHeight;
        void FitComposer()
        {
            var headerHeight = header.Height + (int)layout.RowStyles[1].Height;
            if (DesktopShare.Visible) headerHeight += DesktopShare.Height + DesktopShare.Margin.Vertical;
            if (_older.Visible) headerHeight += _older.PreferredHeight + _older.Margin.Vertical;
            if (_selectionBar.Visible) headerHeight += _selectionBar.Height + _selectionBar.Margin.Vertical;

            if (_new.Visible) headerHeight += _new.PreferredHeight + _new.Margin.Vertical;
            var available = Math.Max(0, layout.ClientSize.Height - headerHeight);
            var preferred = this.ScalePixels(requestedInputHeight);
            // Keep some history visible on short screens. The preview strip can scroll.
            var minimum = this.ScalePixels(_input.MinimumHeight);
            var limit = Math.Max(minimum, (int)(available * .45));
            var height = Math.Min(preferred, Math.Min(available, limit));
            if (layout.RowStyles[7].Height != height) layout.RowStyles[7].Height = height;
        }
        _input.HeightRequested += height => { requestedInputHeight = height; FitComposer(); };
        layout.SizeChanged += (_, _) => FitComposer();
        header.SizeChanged += (_, _) => FitComposer();
        DesktopShare.VisibleChanged += (_, _) => FitComposer();
        DesktopShare.SizeChanged += (_, _) => FitComposer();
        _older.VisibleChanged += (_, _) => FitComposer();
        _new.VisibleChanged += (_, _) => FitComposer();
        _selectionBar.VisibleChanged += (_, _) => FitComposer(); _selectionBar.SizeChanged += (_, _) => FitComposer();
        DpiChangedAfterParent += (_, _) => FitComposer();
        _messages.ActionRequested += (m, a) =>
        {
            if (a == "select") { if (!_loading) _messages.BeginSelection(m.Id); }
            else ActionRequested?.Invoke(m, a);
        };
        _messages.FileRequested += f => FileRequested?.Invoke(f);
        _messages.AttachmentCommandRequested += (f, command) => AttachmentCommandRequested?.Invoke(f, command);
        _messages.QuoteRequested += (conversationId, messageId) => QuoteRequested?.Invoke(conversationId, messageId);
        _input.InstallDrop(this); _input.InstallDrop(_messages);
        _older.LinkClicked += async (_, _) => { if (OlderRequested is not null) await OlderRequested(); };
    }
    public void SelectConversation(string name, bool online, bool group = false) => SelectConversation(new PersonName(name), online, group);

    internal void SelectConversation(PersonName name, bool online, bool group)
    {
        _title.SetName(name);
        _subtitle.Text = group ? "Cuộc trò chuyện nhóm" : online ? "● Đang trực tuyến" : "○ Ngoại tuyến · Tin nhắn sẽ gửi khi kết nối lại";
        _input.Enabled = _find.Enabled = _info.Enabled = !_loading;
        _selectMessages.Enabled = !_loading && _messages.MessageCount > 0;
    }
    internal Task PrepareHistoryAsync(int count, CancellationToken ct, Func<bool>? isCurrent = null) => _messages.PrepareAsync(count, ct, isCurrent);
    internal void SetLoading(bool loading)
    {
        _loading = loading; _loadingView.Text = "Đang tải tin nhắn…"; _loadingView.Visible = loading;
        _input.Enabled = _find.Enabled = _info.Enabled = _messages.Enabled = !loading;
        _selectMessages.Enabled = !loading && _messages.MessageCount > 0; _selectionBar.Enabled = !loading;
        if (loading) _loadingView.BringToFront(); else _new.BringToFront();
    }
    internal void ShowHistoryError() => _loadingView.Text = "Chưa tải được tin nhắn. Bấm lại hội thoại để thử lại.";
    internal void Bind(Guid id, IReadOnlyList<ChatMessage> messages, Guid user, MessageDetails[] details, bool search)
        => _messages.Bind(id, messages, user, details, search);
    internal void ApplyPreferences(UiPreferences preferences) { _messages.ApplyPreferences(preferences); _input.ApplyPreferences(preferences); }
    internal ComposerDraft Draft() => _input.Draft();
    internal bool ComposerWorking => _input.IsWorking;
    internal void ConfigureDraftImages(DraftImageStore store, CancellationToken lifetime) => _input.ConfigureDraftImages(store, lifetime);
    internal void RestoreDraft(ComposerDraft? draft) => _input.RestoreDraft(draft);
    internal void SetComposerConversation(Guid? conversation) => _input.SetComposerConversation(conversation);
    internal IEnumerable<string> FailedDraftFiles => _input.FailedDraftFiles;
    internal void FocusComposer() => _input.FocusEditor();
    internal void ScrollToEnd() => _messages.ScrollToEnd();
    internal bool AtBottom => _messages.AtBottom;
    public void ConfigureImages(ChatImageService images) => _messages.ConfigureImages(images);
    internal void ConfigureAttachments(AttachmentActions actions) => _messages.ConfigureAttachments(actions);
    public void SetContext(ChatMessage message, bool edit, MessageMention[]? mentions = null) => _input.SetContext(message, edit, mentions);
    internal void ConfigureMentions(MentionCandidate[] candidates, Guid[] audience) => _input.ConfigureMentions(candidates, audience);
    public void ResetContext() => _input.ResetContext();
    public void ResetDraft() => _input.ResetDraft();
    public void ClearConversation()
    {
        SetLoading(false);
        _input.ResetDraft(); _input.Enabled = false; _find.Enabled = _info.Enabled = false; _messages.Bind(Guid.Empty, [], Guid.Empty, []);
        _returnToLatest = false; _older.Visible = _new.Visible = false;
        _title.SetName(new PersonName("Chào mừng đến LanChat"));
        _subtitle.Text = "Chọn cuộc trò chuyện để tiếp tục.";
    }
    private bool _returnToLatest;
    public void SetHistoryAvailable(bool older, bool returnToLatest = false)
    {
        _returnToLatest = returnToLatest;
        _older.Visible = older && !returnToLatest;
        _new.Text = returnToLatest ? "Quay về tin nhắn mới" : "Tin mới";
        if (returnToLatest || _messages.AtBottom) _new.Visible = returnToLatest;
    }
    internal bool FocusMessage(Guid id) => _messages.FocusMessage(id);
    internal void ClearHighlight() => _messages.ClearHighlight();
    protected override bool ProcessCmdKey(ref System.Windows.Forms.Message msg, Keys keyData)
    {
        if (keyData == Keys.Escape && !_input.IsImeComposing && _input.DismissMentionSuggestions()) return true;
        if (keyData == Keys.Escape && _messages.Selecting && !_input.IsImeComposing)
        { _messages.EndSelection(); _selectMessages.Focus(); return true; }
        return base.ProcessCmdKey(ref msg, keyData);
    }
#if DEBUG
    internal Task SubmitForVerificationAsync(string text) => _input.SubmitForVerificationAsync(text);
    internal void DropForVerification(string[] files) => _input.DropForVerification(files);
#endif
}
