using System.ComponentModel;
using System.Diagnostics;
using LanChat.Application;
using LanChat.WinForms.Controls;

namespace LanChat.WinForms.Forms;

internal sealed class AboutForm : DpiForm
{
    internal const string AuthorName = "Trung tá Nguyễn Quốc Đạt - K02 - BCA";
    private const string ProjectUrl = "https://github.com/dattiphu2022/LanChat.git";

    public AboutForm()
    {
        Text = "Giới thiệu LanChat";
        Icon = AppIcon.Value;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        ShowInTaskbar = MinimizeBox = MaximizeBox = false;
        ClientSize = new Size(560, 560);
        MinimumSize = new Size(500, 450);
        AutoScroll = true;

        var layout = Theme.Stack(3);
        layout.Padding = new Padding(24, 20, 24, 16);
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Margin = Padding.Empty };
        var content = Theme.Stack(4); content.Dock = DockStyle.Top; content.AutoSize = true; content.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        content.RowStyles.Add(new RowStyle(SizeType.Absolute, 91));
        content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        content.RowStyles.Add(new RowStyle(SizeType.AutoSize)); content.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var header = new TableLayoutPanel { Dock = DockStyle.Fill, Margin = Padding.Empty, ColumnCount = 2, RowCount = 3 };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 66));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.RowStyles.Add(new RowStyle(SizeType.Absolute, 39));
        header.RowStyles.Add(new RowStyle(SizeType.Absolute, 22));
        header.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        using var largeIcon = new Icon(AppIcon.Value, new Size(48, 48));
        var icon = largeIcon.ToBitmap();
        Disposed += (_, _) => icon.Dispose();
        var logo = new PictureBox { Image = icon, SizeMode = PictureBoxSizeMode.Zoom, Size = new Size(48, 48),
            Anchor = AnchorStyles.Top | AnchorStyles.Left, Margin = new Padding(0, 6, 0, 0) };
        header.Controls.Add(logo, 0, 0);
        header.SetRowSpan(logo, 3);
        header.Controls.Add(Theme.Label("LanChat", 24, true), 1, 0);
        header.Controls.Add(Theme.Label("Nhắn tin nội bộ trên Windows"), 1, 1);
        var version = Theme.Label($"Phiên bản {NodeInfoDto.CurrentApplicationVersion}  ·  Giao thức v{NodeInfoDto.CurrentProtocol}", 9);
        version.ForeColor = Theme.Muted;
        header.Controls.Add(version, 1, 2);

        var author = Theme.Stack(2);
        author.Dock = DockStyle.Top; author.AutoSize = true; author.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        author.BackColor = Theme.Canvas;
        author.Margin = new Padding(0, 0, 0, 6);
        author.Padding = new Padding(12, 8, 12, 8);
        author.RowStyles.Add(new RowStyle(SizeType.Absolute, 21));
        author.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var credit = Theme.Label("Tác giả", 9);
        credit.ForeColor = Theme.Muted;
        author.Controls.Add(credit, 0, 0);
        var authorName = Theme.Label(AuthorName, 15, true); UiInteraction.Wrap(authorName, author);
        author.Controls.Add(authorName, 0, 1);

        var introduction = Theme.Label("LanChat phục vụ trao đổi công việc và chia sẻ tài liệu giữa các máy trong mạng nội bộ (LAN).\n\n" +
            "Ứng dụng hỗ trợ chat riêng, chat nhóm và gửi ảnh, tệp, thư mục. Tin nhắn và tệp được mã hóa đầu cuối. " +
            "Tin đang chờ sẽ tự đồng bộ khi kết nối trở lại.");
        UiInteraction.Wrap(introduction, content);
        introduction.Margin = new Padding(0, 12, 0, 0);

        var resources = Theme.Toolbar();
        resources.Margin = Padding.Empty;
        LinkLabel ResourceLink(string text, UiIcon icon) => new IconLinkLabel(icon) { Text = text,
            Margin = new Padding(5, 4, 12, 4), LinkColor = Theme.Blue };
        var project = ResourceLink("Dự án trên GitHub", UiIcon.Open);
        project.AccessibleDescription = ProjectUrl;
        var license = ResourceLink("Giấy phép MIT", UiIcon.File);
        license.LinkClicked += (_, _) =>
        {
            using var dialog = new LicenseForm();
            UiInteraction.ShowDialog(dialog, this);
        };
        var thirdParty = ResourceLink("Giấy phép thư viện", UiIcon.File);
        thirdParty.LinkClicked += (_, _) =>
        {
            using var dialog = new LicenseForm(showThirdParty: true);
            UiInteraction.ShowDialog(dialog, this);
        };
        resources.Controls.AddRange([project, license, thirdParty]);
        var links = new ToolTip();
        links.SetToolTip(project, ProjectUrl);
        Disposed += (_, _) => links.Dispose();

        var footer = Theme.Toolbar();
        footer.FlowDirection = FlowDirection.LeftToRight;
        footer.Margin = Padding.Empty;
        var close = Theme.Button("Đóng", UiIcon.Close);
        close.DialogResult = DialogResult.OK;
        var donation = Theme.Secondary("Ủng hộ phát triển", UiIcon.Heart);
        donation.Click += (_, _) =>
        {
            using var dialog = new DonationForm();
            UiInteraction.ShowDialog(dialog, this);
        };
        footer.Controls.Add(donation);
        footer.Controls.Add(close);
        var status = Theme.Label("", 9);
        status.ForeColor = Theme.Muted;
        status.UseMnemonic = false;
        status.Visible = false;
        project.LinkClicked += (_, _) =>
        {
            try
            {
                using var browser = Process.Start(new ProcessStartInfo(ProjectUrl) { UseShellExecute = true });
            }
            catch (Win32Exception)
            {
                status.Text = "Chưa mở được trình duyệt. " + ProjectUrl;
                status.Visible = true;
            }
        };
        AcceptButton = CancelButton = close;
        Shown += (_, _) => { close.Focus(); scroll.AutoScrollPosition = Point.Empty; };

        content.Controls.Add(header, 0, 0); content.Controls.Add(author, 0, 1);
        content.Controls.Add(introduction, 0, 2); content.Controls.Add(resources, 0, 3); scroll.Controls.Add(content);
        UiInteraction.Wrap(status, layout);
        layout.Controls.Add(scroll, 0, 0);
        layout.Controls.Add(status, 0, 1); layout.Controls.Add(footer, 0, 2);
        Controls.Add(layout);
    }
}
