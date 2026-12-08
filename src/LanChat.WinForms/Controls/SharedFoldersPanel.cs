using LanChat.Application;

namespace LanChat.WinForms.Controls;

internal enum SharedFolderCommand { Open, Pin, Revoke, Clear }

internal sealed class SharedFoldersPanel : UserControl
{
    private readonly Button _listButton = Theme.Secondary("Các thư mục luôn được chia sẻ", UiIcon.Folder);
    private readonly Button _share = Theme.Secondary("Chia sẻ thư mục", UiIcon.Folder);
    private readonly ListBox _list = new() { Dock = DockStyle.Fill, AccessibleName = "Các thư mục luôn được chia sẻ", IntegralHeight = false };
    private readonly FlowLayoutPanel _pinned = new() { Dock = DockStyle.Fill, WrapContents = false, AutoScroll = true, Margin = Padding.Empty };
    private readonly FlowLayoutPanel _actions = new() { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true, Margin = Padding.Empty };
    private readonly Button _open = Theme.Secondary("Mở", UiIcon.Folder);
    private readonly Button _pin = Theme.Secondary("Ghim", UiIcon.Pin);
    private readonly Button _revoke = Theme.Secondary("Ngừng chia sẻ", UiIcon.Close);
    private readonly Button _clear = Theme.Secondary("Dọn bản tải", UiIcon.Close);
    private readonly TableLayoutPanel _layout;
    private SharedFolder[] _rows = [];
    private Guid? _conversation;
    private bool _expanded;
    private bool _compact;

    internal event Action<Guid>? ShareRequested;
    internal event Action<SharedFolder, SharedFolderCommand>? CommandRequested;

    internal SharedFoldersPanel()
    {
        Dock = DockStyle.Top;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Margin = Padding.Empty;
        Visible = false;
        AccessibleName = "Các thư mục luôn được chia sẻ";
        var header = Theme.Stack(1);
        header.AutoSize = true;
        header.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        header.Margin = Padding.Empty;
        header.ColumnCount = 2;
        header.ColumnStyles.Clear();
        header.ColumnStyles.Add(new(SizeType.Percent, 100));
        header.ColumnStyles.Add(new(SizeType.AutoSize));
        header.RowStyles.Add(new(SizeType.AutoSize));
        _listButton.Dock = DockStyle.Fill;
        _listButton.TextAlign = ContentAlignment.MiddleLeft;
        _listButton.AccessibleName = AccessibleName;
        _share.AccessibleName = "Chia sẻ thư mục";
        header.Controls.Add(_listButton, 0, 0);
        header.Controls.Add(_share, 1, 0);

        _layout = Theme.Stack(4);
        _layout.Dock = DockStyle.Top;
        _layout.AutoSize = true;
        _layout.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        _layout.RowStyles.Add(new(SizeType.AutoSize));
        _layout.RowStyles.Add(new(SizeType.Absolute, 0));
        _layout.RowStyles.Add(new(SizeType.Absolute, 0));
        _layout.RowStyles.Add(new(SizeType.AutoSize));
        _layout.Controls.Add(header, 0, 0);
        _layout.Controls.Add(_pinned, 0, 1);
        _layout.Controls.Add(_list, 0, 2);
        _layout.Controls.Add(_actions, 0, 3);
        _actions.Controls.AddRange([_open, _pin, _revoke, _clear]);
        Controls.Add(_layout);
        _listButton.Click += (_, _) => { _expanded = !_expanded; Arrange(); };
        _share.Click += (_, _) => { if (_conversation is Guid id) ShareRequested?.Invoke(id); };
        _open.Click += (_, _) => InvokeSelected(SharedFolderCommand.Open);
        _pin.Click += (_, _) => InvokeSelected(SharedFolderCommand.Pin);
        _revoke.Click += (_, _) => InvokeSelected(SharedFolderCommand.Revoke);
        _clear.Click += (_, _) => InvokeSelected(SharedFolderCommand.Clear);
        _list.DoubleClick += (_, _) => InvokeSelected(SharedFolderCommand.Open);
        _list.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; InvokeSelected(SharedFolderCommand.Open); } };
        _list.SelectedIndexChanged += (_, _) => UpdateActions();
        SizeChanged += (_, _) => FitHeader();
        DpiChangedAfterParent += (_, _) => { FitHeader(); Arrange(); };
        Arrange();
    }

    internal void Bind(Guid? conversation, SharedFolder[] folders)
    {
        if (_conversation == conversation && _rows.SequenceEqual(folders)) return;
        var selected = (_list.SelectedItem as FolderRow)?.Folder.Id;
        if (_conversation != conversation) { _expanded = false; selected = null; }
        _conversation = conversation;
        _rows = folders;
        _list.BeginUpdate();
        try
        {
            _list.Items.Clear();
            foreach (var folder in folders) _list.Items.Add(new FolderRow(folder));
            if (selected is not null) _list.SelectedIndex = Array.FindIndex(folders, item => item.Id == selected);
            if (_list.SelectedIndex < 0 && _list.Items.Count > 0) _list.SelectedIndex = 0;
        }
        finally { _list.EndUpdate(); }

        foreach (var control in _pinned.Controls.Cast<Control>().ToArray()) control.Dispose();
        foreach (var folder in folders.Where(item => item.IsPinned))
        {
            var button = Theme.Secondary(folder.Name, UiIcon.Folder);
            button.AccessibleName = "Mở thư mục đã ghim " + folder.Name;
            button.Click += (_, _) => CommandRequested?.Invoke(folder, SharedFolderCommand.Open);
            _pinned.Controls.Add(button);
        }
        Visible = conversation.HasValue;
        Arrange();
    }

    private void FitHeader()
    {
        var compact = Width < this.ScalePixels(400);
        if (_compact == compact) return;
        _compact = compact;
        _share.Text = compact ? "Chia sẻ" : "Chia sẻ thư mục";
        _listButton.Text = compact ? "Thư mục chia sẻ" : AccessibleName;
    }

    private void Arrange()
    {
        _layout.RowStyles[1].Height = _pinned.Controls.Count > 0 ? this.ScalePixels(48) : 0;
        _pinned.Visible = _pinned.Controls.Count > 0;
        var showList = _expanded && _rows.Length > 0;
        _list.Visible = showList;
        _layout.RowStyles[2].Height = showList ? this.ScalePixels(Math.Min(76, 5 + _rows.Length * 22)) : 0;
        _actions.Visible = showList;
        UpdateActions();
    }

    private void InvokeSelected(SharedFolderCommand command)
    {
        if (_list.SelectedItem is FolderRow row) CommandRequested?.Invoke(row.Folder, command);
    }

    private void UpdateActions()
    {
        var folder = (_list.SelectedItem as FolderRow)?.Folder;
        _open.Enabled = _pin.Enabled = folder is not null;
        _pin.Text = folder?.IsPinned == true ? "Bỏ ghim" : "Ghim";
        _revoke.Visible = folder?.IsOwner == true;
        _clear.Visible = folder is { IsOwner: false, UpdatedAt: not null };
    }

    internal sealed record FolderRow(SharedFolder Folder)
    {
        public override string ToString() => Folder.IsOwner ? Folder.Name + " · Bạn chia sẻ" : Folder.Name +
            (Folder.UpdatedAt is { } updated ? $" · Bản gần nhất {updated.LocalDateTime:g}" : " · Chưa từng tải");
    }
}
