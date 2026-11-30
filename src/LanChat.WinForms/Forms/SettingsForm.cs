using LanChat.WinForms.Controls;

namespace LanChat.WinForms.Forms;

public sealed class SettingsForm : DpiForm
{
    private readonly IconTabControl _tabs = new(UiIcon.Settings, UiIcon.Download) { Dock = DockStyle.Fill };
    private readonly TabPage _general;
    private readonly Button _apply = Theme.Button("Lưu", UiIcon.Save);
    private readonly Button _cancel = Theme.Secondary("Hủy", UiIcon.Close);
    private UpdateSettingsPage? _updates;

    private readonly PromptTextBox _name = new() { Dock = DockStyle.Top, MaxLength = 100, AccessibleName = "Tên",
        PlaceholderText = "Tên hiển thị trong LanChat" };
    private readonly PromptTextBox _department = new() { Dock = DockStyle.Top, MaxLength = 200, AccessibleName = "Đơn vị",
        PlaceholderText = "Ví dụ: Phòng Kế toán (không bắt buộc)" };
    private readonly CheckBox _startup = new() { Dock = DockStyle.Fill, Text = "Khởi động cùng hệ thống", AutoSize = true };

    private readonly CheckBox _runAsAdministrator = new()
    {
        Dock = DockStyle.Fill, AutoSize = true, Text = "Chạy với quyền quản trị viên (yêu cầu UAC)"
    };

    public SettingsForm(string name, string? department, bool startup, Func<string, string, bool, Task> save,
        UiPreferences? preferences = null, Func<UiPreferences, Task>? savePreferences = null,
        bool runAsAdministrator = false, Action<bool>? saveRunAsAdministrator = null)
    {
        Icon = AppIcon.Value;
        Text = "Cài đặt LanChat";
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = preferences is null ? new Size(400, 270) : new Size(480, saveRunAsAdministrator is null ? 612 : 644);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = MaximizeBox = false;
        ShowInTaskbar = false;
        _general = _tabs.CreatePage("Chung", UiIcon.Settings);
        _tabs.TabPages.Add(_general);
        var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        _general.Controls.Add(scroll);
        _name.Text = name;
        _department.Text = department ?? "";
        _startup.Checked = startup;
        _runAsAdministrator.Checked = runAsAdministrator;

        var layout = Theme.Stack(9);
        layout.Dock = DockStyle.Top; layout.AutoSize = true; layout.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        layout.Padding = new Padding(18, 12, 18, 10);
        for (var row = 0; row < 9; row++) layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _name.Margin = _department.Margin = new Padding(3, 3, 3, 8);
        _startup.Margin = new Padding(3, 5, 3, 5);
        var nameLabel = Theme.Label("&Tên");
        var departmentLabel = Theme.Label("Đơn &vị");
        nameLabel.TabIndex = 0; _name.TabIndex = 1;
        departmentLabel.TabIndex = 2; _department.TabIndex = 3; _startup.TabIndex = 4;
        layout.Controls.Add(nameLabel, 0, 0); layout.Controls.Add(_name, 0, 1);
        layout.Controls.Add(departmentLabel, 0, 2); layout.Controls.Add(_department, 0, 3);
        layout.Controls.Add(_startup, 0, 4);
        _runAsAdministrator.Margin = _startup.Margin;
        _runAsAdministrator.TabIndex = 5;
        if (saveRunAsAdministrator is not null) layout.Controls.Add(_runAsAdministrator, 0, 5);
        var fontSize = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Top, AccessibleName = "Cỡ chữ tin nhắn" };
        fontSize.Items.AddRange(new object[] { "10 pt", "11 pt", "12 pt", "14 pt" });
        var sizes = new[] { 10f,11f,12f,14f }; var initialPreferences = (preferences ?? new()).Validated();
        fontSize.SelectedIndex = Array.IndexOf(sizes, initialPreferences.MessageFontSize);
        var density = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Top, AccessibleName = "Mật độ hiển thị" };
        density.Items.AddRange(new object[] { "Gọn", "Tiêu chuẩn", "Thoải mái" }); density.SelectedIndex = (int)initialPreferences.Density;
        var privacy = new CheckBox { Text = "Ẩn nội dung tin nhắn trên thông báo", AutoSize = true, Dock = DockStyle.Top,
            Checked = initialPreferences.HideNotificationContent, AccessibleName = "Ẩn nội dung thông báo" };
        var theme = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Top, AccessibleName = "Giao diện" };
        theme.Items.AddRange(new object[] { "Sáng", "Tối", "Theo Windows" });
        theme.SelectedIndex = (int)initialPreferences.Theme;
        var reminder = new CheckBox { Text = "Nhắc lại khi còn tin chưa đọc", AutoSize = true, Dock = DockStyle.Top,
            Checked = initialPreferences.RemindUnreadMessages };
        var saveResources = new CheckBox { Text = "Tiết kiệm tài nguyên hệ thống", AutoSize = true, Dock = DockStyle.Top,
            Checked = initialPreferences.SaveSystemResources,
            AccessibleDescription = "Dùng một bộ xử lý logic khi Windows cho phép, giảm tần suất làm mới giao diện, dùng ảnh tĩnh cho gợi ý GIF và mở ảnh trong lịch sử theo yêu cầu." };
        var resourcesHint = new ToolTip();
        resourcesHint.SetToolTip(saveResources, "Dùng một bộ xử lý logic khi Windows cho phép. Quét mạng, đồng bộ và tải tệp nền có thể chậm hơn.");
        Disposed += (_, _) => resourcesHint.Dispose();
        var minutes = new NumericUpDown { Minimum = 1, Maximum = UiPreferences.MaxReminderMinutes,
            Value = initialPreferences.UnreadReminderMinutes, Enabled = reminder.Checked, AccessibleName = "Khoảng nhắc (phút)" };
        reminder.CheckedChanged += (_, _) => minutes.Enabled = reminder.Checked;
        var reminderInterval = Theme.Toolbar();
        reminderInterval.Controls.Add(Theme.Label("Khoảng nhắc (phút)"));
        reminderInterval.Controls.Add(minutes);
        UiPreferences Appearance() => initialPreferences with { MessageFontSize = sizes[Math.Max(0,fontSize.SelectedIndex)],
            Density = (UiDensity)Math.Max(0,density.SelectedIndex), HideNotificationContent = privacy.Checked, Theme = (UiTheme)theme.SelectedIndex,
            RemindUnreadMessages = reminder.Checked, UnreadReminderMinutes = (int)minutes.Value, SaveSystemResources = saveResources.Checked };
        var appearance = Theme.Stack(10); appearance.Dock = DockStyle.Top; appearance.AutoSize = true; appearance.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        for(var i=0;i<10;i++) appearance.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        appearance.Controls.Add(Theme.Label("Cỡ chữ tin nhắn"),0,0); appearance.Controls.Add(fontSize,0,1);
        appearance.Controls.Add(Theme.Label("Mật độ hiển thị"),0,2); appearance.Controls.Add(density,0,3); appearance.Controls.Add(privacy,0,4);
        appearance.Controls.Add(Theme.Label("Giao diện"),0,5); appearance.Controls.Add(theme,0,6);
        appearance.Controls.Add(reminder,0,7); appearance.Controls.Add(reminderInterval,0,8);
        appearance.Controls.Add(saveResources,0,9);
        layout.Controls.Add(appearance,0,6); appearance.Visible = preferences is not null;
        var feedback = Theme.Label("");
        feedback.ForeColor = Color.Firebrick; UiInteraction.Wrap(feedback, layout);
        layout.Controls.Add(feedback, 0, 7);
        var buttons = Theme.Toolbar();
        buttons.FlowDirection = FlowDirection.RightToLeft;
        _cancel.DialogResult = DialogResult.Cancel;
        buttons.Controls.Add(_apply); buttons.Controls.Add(_cancel);
        layout.Controls.Add(buttons, 0, 8); scroll.Controls.Add(layout); Controls.Add(_tabs);
        AcceptButton = _apply; CancelButton = _cancel;
        var saving = false;
        FormClosing += (_, e) =>
        {
            if (saving) { e.Cancel = true; feedback.Text = "Đang lưu cài đặt. Vui lòng chờ hoàn tất."; }
            else if (_updates?.FinishOperationBeforeClosing() == false) e.Cancel = true;
            else if ((_updates?.HasUnsavedChanges == true || _name.Text != name || _department.Text != (department ?? "") ||
                _startup.Checked != startup || _runAsAdministrator.Checked != runAsAdministrator || preferences is not null && Appearance() != initialPreferences) &&
                !UiInteraction.Discard(this, "Bỏ các thay đổi cài đặt chưa lưu?")) e.Cancel = true;
        };
        Shown += (_, _) => { if (_tabs.SelectedTab == _general) { _name.Focus(); _name.SelectAll(); } };
        _apply.Click += async (_, _) =>
        {
            if (saving) return;
            var value = _name.Text.Trim();
            if (value.Length == 0) { feedback.Text = "Vui lòng nhập tên."; _name.Focus(); return; }
            saving = true; appearance.Enabled = false; _name.Enabled = _department.Enabled = _startup.Enabled = _runAsAdministrator.Enabled = buttons.Enabled = false;
            feedback.Text = "Đang lưu cài đặt…";
            try
            {
                await save(value, _department.Text.Trim(), _startup.Checked);
                if (preferences is not null && savePreferences is not null) await savePreferences(Appearance());
                saveRunAsAdministrator?.Invoke(_runAsAdministrator.Checked);
                name = _name.Text; department = _department.Text; startup = _startup.Checked;
                runAsAdministrator = _runAsAdministrator.Checked; initialPreferences = Appearance();
                feedback.Text = "";
                saving = false;
                DialogResult = DialogResult.OK;
            }
            catch (Exception ex) { feedback.Text = UiText.HideIpAddresses(ex.Message); }
            finally { saving = false; if (!IsDisposed) { appearance.Enabled = true; _name.Enabled = _department.Enabled = _startup.Enabled = _runAsAdministrator.Enabled = buttons.Enabled = true; } }
        };
    }

    internal void AddUpdates(UpdateCoordinator updates, UpdateNetworkChoice[] networks, Guid? selectedNetwork, bool openUpdates)
    {
        _updates = new UpdateSettingsPage(updates, networks, selectedNetwork);
        var page = _tabs.CreatePage("Cập nhật", UiIcon.Download);
        page.Controls.Add(_updates);
        _tabs.TabPages.Add(page);
        FormBorderStyle = FormBorderStyle.Sizable;
        MinimumSize = new Size(450, 360);
        ClientSize = new Size(640, 650);
        _updates.InstallRequested += () => DialogResult = DialogResult.Yes;
        _tabs.SelectedIndexChanged += (_, _) =>
        {
            var general = _tabs.SelectedTab == _general;
            AcceptButton = general ? _apply : null;
            CancelButton = general ? _cancel : _updates.CloseButton;
        };
        if (openUpdates) _tabs.SelectedTab = page;
    }
}
