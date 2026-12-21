using System.Text;
using LanChat.Application;
using LanChat.WinForms.Controls;

namespace LanChat.WinForms.Forms;

internal sealed class RemoteDesktopOptions : DpiForm
{
    internal enum PasswordChoice { None, New, Saved, Remember, Delete }
    private static readonly int[] Durations = [5, 10, 15, 20, 30, 40, 60, 120, 180, 240, RemoteDesktopSession.OneDayMinutes, 0];
    private readonly ComboBox _monitor = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 245, AccessibleName = "Màn hình cho phép điều khiển" };
    private readonly DesktopShareDisplay[] _displays = [];
    private readonly ComboBox _duration = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 245 };
    private readonly ComboBox _mode = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 245 };
    private readonly TextBox _password = new() { UseSystemPasswordChar = true, MaxLength = 128, Width = 245,
        AccessibleName = "Mật khẩu điều khiển từ xa" };
    private readonly bool _owner, _hasSaved;
    internal DesktopShareDisplay? Display => _monitor.SelectedIndex is >= 0 and var index &&
        index < _displays.Length ? _displays[index] : null;
    internal int Minutes => _owner ? Durations[_duration.SelectedIndex] : 0;
    internal PasswordChoice Choice => !_owner ? PasswordChoice.New : (_hasSaved, _mode.SelectedIndex) switch
    {
        (_, 0) => PasswordChoice.None, (_, 1) => PasswordChoice.New, (_, 2) => PasswordChoice.Remember,
        (true, 3) => PasswordChoice.Saved, _ => PasswordChoice.Delete
    };

    internal RemoteDesktopOptions(string peer, bool owner, bool hasSaved = false, RemoteDesktopPeer? verifiedPeer = null)
    {
        if (owner && verifiedPeer is null) throw new ArgumentNullException(nameof(verifiedPeer));
        _owner = owner; _hasSaved = hasSaved;
        Text = owner ? "Cho phép điều khiển máy này" : "Điều khiển máy khác";
        ClientSize = new Size(470, owner ? 440 : 235);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = MaximizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        var stack = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown,
            WrapContents = false, AutoScroll = true, Padding = new Padding(12) };
        Controls.Add(stack);
        var name = RemoteScreenWindow.Caption(peer);
        var notice = Theme.Label((owner
            ? $"Chỉ cấp quyền cho {name} · thiết bị đã xác minh {verifiedPeer!.Node.ToString("N").Substring(0, 8)}. " +
                "Bấm Cho phép để thiết bị này bắt đầu một phiên trong 2 phút tới trên màn hình bạn chọn, không hỏi lại."
            : $"Gửi yêu cầu tới thiết bị đã xác minh của {name}. Chỉ bắt đầu sau khi người bên kia đồng ý.") +
            " Thử nghiệm qua LAN với người bạn biết; không cấp quyền quản trị, không điều khiển màn hình khóa, UAC hoặc ứng dụng nâng quyền. " +
            "Chưa nghiệm thu trên hai máy thật.", 10);
        notice.MaximumSize = new Size(420, 0); notice.AutoSize = true;
        stack.Controls.Add(notice);
        if (owner)
        {
            stack.Controls.Add(Theme.Label("Màn hình cho phép điều khiển", 9));
            var screens = Screen.AllScreens;
            _displays = screens.Select(screen => new DesktopShareDisplay(screen.DeviceName, screen.Bounds)).ToArray();
            for (var i = 0; i < screens.Length; i++)
            {
                var bounds = _displays[i].Bounds;
                _monitor.Items.Add($"Màn hình {i + 1} · {bounds.Width}×{bounds.Height}" + (screens[i].Primary ? " · chính" : ""));
                if (screens[i].Primary) _monitor.SelectedIndex = i;
            }
            if (_monitor.SelectedIndex < 0 && screens.Length != 0) _monitor.SelectedIndex = 0;
            stack.Controls.Add(_monitor);
            stack.Controls.Add(Theme.Label("Thời lượng sau khi bắt đầu", 9));
            foreach (var min in Durations) _duration.Items.Add(min == 0 ? "Không giới hạn" :
                min >= 60 ? (min / 60) + " giờ" : min + " phút");
            _duration.SelectedIndex = 1;
            _duration.AccessibleName = "Thời lượng điều khiển";
            stack.Controls.Add(_duration);
            stack.Controls.Add(Theme.Label("Mật khẩu cho người này", 9));
            _mode.Items.AddRange(["Không đặt mật khẩu", "Mật khẩu lần này", "Đặt và lưu cho riêng người này"]);
            if (hasSaved) _mode.Items.AddRange(["Dùng mật khẩu đã lưu", "Xóa mật khẩu đã lưu (không bật quyền)"]);
            _mode.AccessibleName = "Cách dùng mật khẩu";
            _mode.SelectedIndex = hasSaved ? 3 : 0;
            stack.Controls.Add(_mode);
        }
        else stack.Controls.Add(Theme.Label("Mật khẩu bên kia đã cung cấp (để trống nếu không có)", 9));
        stack.Controls.Add(_password);
        var help = Theme.Label(owner ? "Dừng từ khung chat, menu biểu tượng LanChat ở khay hệ thống hoặc Ctrl+Alt+Shift+F10. Mật khẩu đã lưu không tự bật quyền." :
            "Mật khẩu không lưu trên máy này.", 9);
        help.MaximumSize = new Size(420, 0); help.AutoSize = true;
        stack.Controls.Add(help);
        var stop = Theme.Secondary("Hủy", UiIcon.Close);
        stop.DialogResult = DialogResult.Cancel;
        var accept = Theme.Button(owner ? "Cho phép" : "Kết nối", UiIcon.Check);
        accept.Click += (_, _) =>
        {
            if (_owner && Choice != PasswordChoice.Delete && Display is null) return;
            var length = Encoding.UTF8.GetByteCount(_password.Text);
            if (_password.Enabled && (_owner || length > 0) && length is not (>= 8 and <= RemoteDesktopSession.MaximumPasswordBytes))
            {
                UiInteraction.Warn(this, "Mật khẩu cần ít nhất 8 byte UTF-8 và không quá 128 byte.");
                _password.Focus();
                return;
            }
            DialogResult = DialogResult.OK;
            Close();
        };
        var buttons = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        buttons.Controls.AddRange([stop, accept]);
        stack.Controls.Add(buttons);
        CancelButton = stop;
        _mode.SelectedIndexChanged += (_, _) => RefreshMode();
        void RefreshMode()
        {
            _password.Enabled = !_owner || Choice is PasswordChoice.New or PasswordChoice.Remember;
            if (!_password.Enabled) _password.Clear();
            accept.Text = Choice == PasswordChoice.Delete ? "Xóa mật khẩu" : _owner ? "Cho phép" : "Kết nối";
            accept.Enabled = !_owner || Choice == PasswordChoice.Delete || Display is not null;
        }
        RefreshMode();
        ActiveControl = stop;
    }

    internal byte[]? TakePassword()
    {
        var raw = _password.Enabled && _password.TextLength > 0 ? Encoding.UTF8.GetBytes(_password.Text) : null;
        _password.Clear();
        return raw;
    }
}
