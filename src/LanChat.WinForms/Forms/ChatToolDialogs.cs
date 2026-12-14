using LanChat.Application;
using LanChat.WinForms.Controls;

namespace LanChat.WinForms.Forms;

// Owned dialog presentation, intentionally modeless: neither a conversation nor a running screen session is paused.
internal abstract class ChatToolDialog : DpiForm
{
    internal Guid Conversation { get; }

    protected ChatToolDialog(Guid conversation, string title, Size size)
    {
        Conversation = conversation;
        Text = title;
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        MinimizeBox = MaximizeBox = false;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        ClientSize = size;
        BackColor = Theme.Surface;
    }

    protected Button CreateClose()
    {
        var close = UiInteraction.CloseButton(this);
        close.Click += (_, _) => Close();
        return close;
    }

    protected static Label PeerLabel(string peer) => Theme.Label(RemoteScreenWindow.Caption(peer), 11, bold: true);
}

internal sealed class RemoteActionsDialog : ChatToolDialog
{
    internal readonly CheckBox AllowRemote = new() { Text = "Cho phép điều khiển", AutoSize = true,
        AccessibleName = "Cho phép người đang chat điều khiển máy này", Margin = new Padding(6, 6, 6, 4) };
    internal readonly Button StartRemote = Theme.Secondary("Điều khiển máy khác", UiIcon.Network);
    internal readonly Button ViewRemote = Theme.Secondary("Chỉ xem màn hình", UiIcon.Fit);
    internal readonly LinkLabel ToggleNote = new() { AutoSize = true, Text = "Bật thử trong Notepad", Margin = new Padding(6, 6, 6, 4) };
    internal readonly LinkLabel ViewNote = new() { AutoSize = true, Text = "Xem và xin thao tác trong Notepad", Visible = false,
        Margin = new Padding(6, 6, 6, 4) };
    internal readonly Button StopRemote = Theme.Button("D\u1EEBng chia s\u1EBB", UiIcon.Stop);
    private readonly Label _notice = Theme.Label("", 9);

    internal RemoteActionsDialog(Guid conversation, string peer) : base(conversation, "Điều khiển từ xa", new Size(460, 242))
    {
        var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(12, 10, 12, 8) };
        var layout = Theme.Stack(6);
        layout.Dock = DockStyle.Top;
        layout.AutoSize = true;
        layout.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        for (var i = 0; i < 6; i++) layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true };
        StopRemote.Visible = false;
        actions.Controls.AddRange([StopRemote, StartRemote, ViewRemote]);
        var extras = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true };
        extras.Controls.AddRange([ToggleNote, ViewNote]);
        var footer = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.RightToLeft };
        var close = CreateClose();
        footer.Controls.Add(close);
        layout.Controls.Add(PeerLabel(peer), 0, 0);
        layout.Controls.Add(_notice, 0, 1);
        layout.Controls.Add(AllowRemote, 0, 2);
        layout.Controls.Add(actions, 0, 3);
        layout.Controls.Add(extras, 0, 4);
        layout.Controls.Add(footer, 0, 5);
        UiInteraction.Wrap(_notice, layout);
        scroll.Controls.Add(layout);
        Controls.Add(scroll);
        ActiveControl = close;
    }

    internal void UpdateState(bool online, bool armed, bool noteEnabled)
    {
        AllowRemote.Enabled = online || armed;
        StartRemote.Enabled = ViewRemote.Enabled = online;
        ToggleNote.Text = noteEnabled ? "Tắt thử trong Notepad" : "Bật thử trong Notepad";
        ViewNote.Visible = noteEnabled;
        ViewNote.Enabled = online;
        _notice.Text = armed ? "Đang cho phép người trong chat này. Bỏ tích để dừng ngay." :
            online ? "Chỉ áp dụng cho người trong chat này." : "Thiết bị bên kia đang ngoại tuyến.";
        AllowRemote.Text = armed ? "Đang cho phép điều khiển" : "Cho phép điều khiển";
    }
}

internal sealed class SharedFoldersDialog : ChatToolDialog
{
    internal SharedFoldersPanel Panel { get; } = new();

    internal SharedFoldersDialog(Guid conversation, string peer) : base(conversation, "Các thư mục luôn được chia sẻ", new Size(580, 385))
    {
        var layout = Theme.Stack(3);
        layout.Padding = new Padding(10);
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(PeerLabel(peer), 0, 0);
        layout.Controls.Add(Panel, 0, 1);
        var footer = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.RightToLeft };
        footer.Controls.Add(CreateClose());
        layout.Controls.Add(footer, 0, 2);
        Controls.Add(layout);
    }
}
