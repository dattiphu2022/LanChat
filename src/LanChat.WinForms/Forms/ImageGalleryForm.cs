using LanChat.Domain;
using System.Diagnostics;
using LanChat.Application;
using LanChat.WinForms.Controls;

namespace LanChat.WinForms.Forms;

internal sealed record GalleryImage(AttachmentDto File, string Caption, PersonName Sender, long CreatedAtTicks);

internal sealed class ImageGalleryForm : DpiForm
{
    private readonly GalleryImage[] _items;
    private readonly ChatImageService _images;
    private readonly AttachmentActions _actions;
    private readonly ImageViewportControl _viewport = new();
    private readonly Label _title = Theme.Label("", 12, true);
    private readonly PersonNameLabel _sender = Theme.NameLabel("");
    private readonly Label _status = Theme.Label("", 9);
    private readonly Label _zoom = Theme.Label("100%", 9);
    private readonly PromptTextBox _caption = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, BackColor = Theme.Surface, BorderStyle = BorderStyle.FixedSingle };
    private readonly FlowLayoutPanel _strip = new BufferedFlowLayoutPanel { Dock = DockStyle.Fill, AutoScroll = true, WrapContents = false };
    private readonly Button _previous = Theme.Button("Trước", UiIcon.Previous);
    private readonly Button _next = Theme.Button("Sau", UiIcon.Next);
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _selection;
    private int _index;
    private int _generation;
    private bool _closed;
    public ImageGalleryForm(GalleryImage[] items, Guid selectedId, ChatImageService images, IFileTransferService files, AttachmentActions? actions = null)
    {
        if (items.Length == 0) throw new ArgumentException("Cuộc trò chuyện chưa có ảnh.");
        _items = items; _images = images; _actions = actions ?? new AttachmentActions(files); _index = Math.Max(0, Array.FindIndex(items, x => x.File.Id == selectedId));
        Icon = AppIcon.Value;
        Text = "Xem ảnh — LanChat"; ClientSize = new Size(1080, 800); MinimumSize = new Size(780, 580); StartPosition = FormStartPosition.CenterParent;
        KeyPreview = true;
        var layout = Theme.Stack(6); layout.Padding = new Padding(12);
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 51));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 82));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var stripRow = new RowStyle(SizeType.Absolute, 100);
        layout.RowStyles.Add(stripRow);
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 18));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        void FitThumbnailStrip()
        {
            var height = Math.Min(this.ScalePixels(100), ClientSize.Height / 6);
            if (stripRow.Height != height) stripRow.Height = height;
        }
        Load += (_, _) => FitThumbnailStrip();
        ClientSizeChanged += (_, _) => FitThumbnailStrip();
        DpiChanged += (_, _) => BeginInvoke((Action)FitThumbnailStrip);
        _title.AutoSize = false; _title.AutoEllipsis = true;
        UiInteraction.Wrap(_status, layout);
        _title.UseMnemonic = false;
        var heading = Theme.Stack(2);
        heading.Margin = Padding.Empty;
        heading.RowStyles.Add(new RowStyle(SizeType.Percent, 55));
        heading.RowStyles.Add(new RowStyle(SizeType.Percent, 45));
        heading.Controls.Add(_title, 0, 0);
        heading.Controls.Add(_sender, 0, 1);
        var captionLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1 };
        captionLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 100)); captionLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        captionLayout.Controls.Add(Theme.Label("Chú thích"), 0, 0); captionLayout.Controls.Add(_caption, 1, 0);
        var buttons = Theme.Toolbar();
        var zoomOut = Theme.Icon(UiIcon.ZoomOut, "Thu nhỏ ảnh", primary: true);
        var zoomIn = Theme.Icon(UiIcon.ZoomIn, "Phóng to ảnh", primary: true);
        zoomOut.MinimumSize = zoomIn.MinimumSize = new Size(42, 36);
        _next.TextImageRelation = TextImageRelation.TextBeforeImage;
        var zoomTips = new ToolTip();
        zoomTips.SetToolTip(zoomOut, zoomOut.AccessibleName);
        zoomTips.SetToolTip(zoomIn, zoomIn.AccessibleName);
        Disposed += (_, _) => zoomTips.Dispose();
        var fit = Theme.Button("Vừa khung", UiIcon.Fit); var actual = Theme.Button("100%", UiIcon.ActualSize); var external = Theme.Button("Mở", UiIcon.Open); var retry = Theme.Button("Tải lại", UiIcon.Refresh);
        var openFolder = Theme.Button("Mở thư mục", UiIcon.Folder);
        var save = Theme.Button("Lưu về máy", UiIcon.Save);
        var more = Theme.Icon(UiIcon.More, "Lưu ảnh cùng tin nhắn");
        var menu = new ThemeMenuStrip();
        var saveAll = menu.Items.Add("Lưu tất cả ảnh của tin…", UiIcons.ForMenu(UiIcon.Save));
        more.Click += (_, _) => menu.Show(more, new Point(0, more.Height));
        saveAll.Click += async (_, _) => await _actions.SaveBatchAsync(this, SelectedMessageImages, _lifetime.Token);
        save.Click += async (_, _) => { var selected = _items[_index].File; await _actions.SaveAsync(this, selected, _lifetime.Token); await ShowLocationAsync(selected); };
        Disposed += (_, _) => menu.Dispose();
        _previous.MinimumSize = _next.MinimumSize = actual.MinimumSize = retry.MinimumSize = new Size(68, 36);
        _zoom.Dock = DockStyle.None; _zoom.Padding = new Padding(0, 10, 0, 0); _zoom.Width = 60;
        buttons.Controls.AddRange([_previous, _next, zoomOut, zoomIn, fit, actual, _zoom, retry, external, openFolder, save, more, UiInteraction.CloseButton(this)]);
        layout.Controls.Add(heading, 0, 0); layout.Controls.Add(_viewport, 0, 1); layout.Controls.Add(_status, 0, 2); layout.Controls.Add(_strip, 0, 3); layout.Controls.Add(captionLayout, 0, 4); layout.Controls.Add(buttons, 0, 5); Controls.Add(layout);
        _previous.Click += async (_, _) => await ShowImageAsync(_index - 1); _next.Click += async (_, _) => await ShowImageAsync(_index + 1);
        retry.Click += async (_, _) => await ShowImageAsync(_index);
        zoomOut.Click += (_, _) => _viewport.Zoom(1 / 1.25f); zoomIn.Click += (_, _) => _viewport.Zoom(1.25f); fit.Click += (_, _) => _viewport.Fit(); actual.Click += (_, _) => _viewport.ActualSize();
        _viewport.ZoomChanged += scale => _zoom.Text = $"{scale:P0}";
        async Task OpenSelectedAsync(bool openContainingFolder)
        {
            if (!external.Enabled) return;
            external.Enabled = openFolder.Enabled = false; var selected = _items[_index].File;
            try { await _actions.OpenAsync(this, selected, _lifetime.Token, openFolder: openContainingFolder); await ShowLocationAsync(selected); }
            finally { if (!IsDisposed) external.Enabled = openFolder.Enabled = true; }
        }
        external.Click += async (_, _) => await OpenSelectedAsync(false);
        openFolder.Click += async (_, _) => await OpenSelectedAsync(true);
        Shown += async (_, _) => { if (_generation == 0) await ShowImageAsync(_index); };
        void Stop()
        {
            if (_closed) return;
            _closed = true; _lifetime.Cancel(); _selection?.Cancel();
            if (!_viewport.IsDisposed) _viewport.Image = null;
        }
        FormClosed += (_, _) => Stop();
        Disposed += (_, _) => { Stop(); _lifetime.Dispose(); };
    }
    internal AttachmentDto[] SelectedMessageImages => _items.Where(x => x.File.MessageId == _items[_index].File.MessageId).Select(x => x.File).ToArray();
    private async Task ShowLocationAsync(AttachmentDto selected, bool onlySaved = false)
    {
        try
        {
            var location = await _actions.LocationAsync(selected, _lifetime.Token);
            if (!_closed && _items[_index].File.Id == selected.Id && (!onlySaved || location.UserSelected))
                _status.Text = location.UserSelected ? (location.Exists ? "Đã lưu: " : "Không tìm thấy: ") + location.Path : "Bản làm việc: " + location.Path;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!_closed && _items[_index].File.Id == selected.Id) _status.Text = UiText.HideIpAddresses(ex.Message); }
    }
    private async Task ShowImageAsync(int index)
    {
        if (index < 0 || index >= _items.Length || _lifetime.IsCancellationRequested) return;
        _selection?.Cancel(); var selection = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token); _selection = selection;
        var generation = ++_generation; _index = index; var item = _items[index]; _viewport.Image = null;
        _previous.Enabled = index > 0; _next.Enabled = index < _items.Length - 1;
        _title.Text = $"{index + 1} / {_items.Length}  ·  {item.File.FileName}";
        var time = $"{new DateTime(item.CreatedAtTicks, DateTimeKind.Utc).ToLocalTime():dd/MM/yyyy HH:mm}";
        var author = item.Sender.Name.Length > 0 ? $"{item.Sender.Name}  ·  {time}" : time;
        _sender.SetName(new PersonName(author, item.Sender.Department));
        _caption.Text = item.Caption.NormalizeLines(); _caption.PlaceholderText = "Không có chú thích"; _status.Text = "Đang tải ảnh…";
        _strip.SuspendLayout();
        try
        {
            foreach (Control control in _strip.Controls.Cast<Control>().ToArray()) control.Dispose();
            var first = Math.Max(0, Math.Min(index - 4, _items.Length - 9));
            for (var i = first; i < Math.Min(first + 9, _items.Length); i++)
            {
                var at = i;
                var thumbnail = new ImageThumbnailControl(_items[i].File, _images, true)
                    { BorderStyle = BorderStyle.FixedSingle, BackColor = i == index ? Theme.Blue : Theme.Canvas };
                thumbnail.Selected += async _ => await ShowImageAsync(at);
                Theme.AddAtCurrentDpi(_strip, thumbnail);
            }
        }
        finally { _strip.ResumeLayout(true); }
        try
        {
            using var progress = new AttachmentDisplayProgress(p => { if (!IsDisposed && generation == _generation) _status.Text = p.Completed >= p.Total ? "Đang đọc ảnh…" : $"Đang tải {p.Completed / 1024d:N0} / {p.Total / 1024d:N0} KB"; });
            var (bitmap, source) = await _images.LoadGalleryAsync(item.File, selection.Token, progress);
            if (IsDisposed || generation != _generation || selection.IsCancellationRequested)
            {
                bitmap.Dispose(); source?.Dispose(); return;
            }
            _viewport.SetImage(bitmap, source); _status.Text = $"{bitmap.Width} × {bitmap.Height}  ·  Cuộn chuột để zoom · Kéo để di chuyển · ← → chuyển ảnh · Esc đóng";
            await ShowLocationAsync(item.File, onlySaved: true);
        }
        catch (OperationCanceledException) when (selection.IsCancellationRequested) { }
        catch (Exception ex) { if (!IsDisposed && generation == _generation) _status.Text = "Chưa xem được ảnh: " + UiText.HideIpAddresses(ex.Message); }
        finally { if (ReferenceEquals(_selection, selection)) _selection = null; selection.Dispose(); }
    }
    protected override bool ProcessCmdKey(ref System.Windows.Forms.Message msg, Keys keyData)
    {
        if (_caption.ContainsFocus && keyData != Keys.Escape) return base.ProcessCmdKey(ref msg, keyData);
        switch (keyData)
        {
            case Keys.Escape: Close(); return true;
            case Keys.Left: _previous.PerformClick(); return true;
            case Keys.Right: _next.PerformClick(); return true;
            case Keys.Add: case Keys.Oemplus: _viewport.Zoom(1.25f); return true;
            case Keys.Subtract: case Keys.OemMinus: _viewport.Zoom(1 / 1.25f); return true;
            default: return base.ProcessCmdKey(ref msg, keyData);
        }
    }
#if DEBUG
    internal async Task VerifyAsync()
    {
        await ShowImageAsync(0); if (!_viewport.HasImage || _caption.Text != _items[0].Caption.NormalizeLines()) throw new InvalidOperationException("Ảnh/chú thích đầu chưa hiển thị: " + _status.Text);
        var scale = _viewport.ScaleFactor; _viewport.Zoom(1.5f);
        if (_viewport.ScaleFactor <= scale) throw new InvalidOperationException("Phóng to không thay đổi tỷ lệ.");
        _viewport.ActualSize(); if (_viewport.ScaleFactor != 1) throw new InvalidOperationException("Sai tỷ lệ 100%.");
        _viewport.Fit();
        if (_items.Length < 2) throw new InvalidOperationException("Thiếu album nhiều ảnh.");
        await ShowImageAsync(1); if (!_viewport.HasImage || _caption.Text != _items[1].Caption.NormalizeLines()) throw new InvalidOperationException("Không chuyển được ảnh/chú thích.");
        var first = ShowImageAsync(0); var last = ShowImageAsync(_items.Length - 1); await Task.WhenAll(first, last);
        if (!_viewport.HasImage || _index != _items.Length - 1 || _caption.Text != _items[_items.Length - 1].Caption.NormalizeLines()) throw new InvalidOperationException("Ảnh tải cũ ghi đè lựa chọn mới.");
    }
    internal void VerifyLayout()
    {
        static IEnumerable<Control> Descendants(Control parent) => parent.Controls.Cast<Control>().SelectMany(c => Descendants(c).Prepend(c));
        if (_viewport.Height < 100 || _caption.Lines.Length != _items[_index].Caption.NormalizeLines().Split(new[] { Environment.NewLine }, StringSplitOptions.None).Length) throw new InvalidOperationException("Viewport hoặc dòng chú thích không đúng.");
        foreach (var button in Descendants(this).OfType<Button>())
        {
            var bounds = button.RectangleToScreen(button.ClientRectangle); var visible = bounds;
            for (var parent = button.Parent; parent is not null; parent = parent.Parent) visible = Rectangle.Intersect(visible, parent.RectangleToScreen(parent.ClientRectangle));
            if (visible != bounds) throw new InvalidOperationException("Nút album bị khuất: " + button.Text);
        }
    }
#endif
}
