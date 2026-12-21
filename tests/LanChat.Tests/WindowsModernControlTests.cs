using System.Drawing;
using System.Windows.Forms;
using LanChat.Application;
using LanChat.Infrastructure;
using LanChat.WinForms;
using LanChat.WinForms.Controls;
using LanChat.WinForms.Forms;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LanChat.Tests;

public sealed partial class WindowsUiTests
{
    [Theory]
    [InlineData(96)] [InlineData(144)] [InlineData(192)]
    public Task ModernFlatButtonsKeepNativeSizeClicksAndTheme(int dpi) => OnUi(host =>
    {
        using var panel = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Canvas };
        host.Controls.Add(panel);
        using var primary = Theme.Button("Gửi", UiIcon.Send);
        using var secondary = Theme.Secondary("Tìm tin", UiIcon.Search);
        using var filter = new ModernButton { Text = "Đã ghim", AccessibleName = "Đã ghim", FlatStyle = FlatStyle.Flat,
            AutoSize = false, BackColor = Theme.Selection, ForeColor = Theme.Blue };
        primary.AccessibleName = "Gửi tin";
        primary.AutoSize = secondary.AutoSize = false;
        primary.Bounds = new Rectangle(20, 20, 112, 36);
        secondary.Bounds = new Rectangle(145, 20, 112, 36);
        filter.Bounds = new Rectangle(270, 20, 80, 32);
        panel.Controls.AddRange([primary, secondary, filter]);
        using var fonts = SimulateDpi(host, dpi);
        var sizes = new[] { primary.Size, secondary.Size, filter.Size };
        var clicks = 0;
        primary.Click += (_, _) => clicks++;
        try
        {
            foreach (var mode in new[] { UiTheme.Light, UiTheme.Dark })
            {
                Theme.SetMode(mode);
                Assert.Equal(sizes, new[] { primary.Size, secondary.Size, filter.Size });
                Assert.Equal("Gửi tin", primary.AccessibleName);
                Assert.True(primary.TabStop && primary.CanSelect);
                primary.PerformClick();
                if (!SystemInformation.HighContrast)
                {
                    using var primaryBitmap = new Bitmap(primary.Width, primary.Height);
                    primary.DrawToBitmap(primaryBitmap, primary.ClientRectangle);
                    Assert.Equal(panel.BackColor.ToArgb(), primaryBitmap.GetPixel(0, 0).ToArgb());
                    Assert.NotEqual(panel.BackColor.ToArgb(), primaryBitmap.GetPixel(primary.Width / 2, Math.Max(3, primary.Height / 8)).ToArgb());
                    using var filterBitmap = new Bitmap(filter.Width, filter.Height);
                    filter.DrawToBitmap(filterBitmap, filter.ClientRectangle);
                    Assert.Equal(panel.BackColor.ToArgb(), filterBitmap.GetPixel(0, 0).ToArgb());
                }
                primary.Enabled = false;
                var before = clicks;
                primary.PerformClick();
                Assert.Equal(before, clicks);
                using var disabled = new Bitmap(primary.Width, primary.Height);
                primary.DrawToBitmap(disabled, primary.ClientRectangle);
                if (!SystemInformation.HighContrast)
                    Assert.Equal(Theme.Selection.ToArgb(), disabled.GetPixel(primary.Width / 2, Math.Max(3, primary.Height / 8)).ToArgb());
                primary.Enabled = true;
            }
            Assert.Equal(2, clicks);
        }
        finally { Theme.SetMode(UiTheme.Light); }
        return Task.CompletedTask;
    });

    [CaptureEvidenceFact("LANCHAT_UI_CAPTURE_DIR")]
    [Trait("Mode", "DesktopEvidence")]
    public async Task CaptureModernGuideWorkspaceAndDialogs()
    {
        var output = Environment.GetEnvironmentVariable("LANCHAT_UI_CAPTURE_DIR")!;
        Directory.CreateDirectory(output);
        var cluster = Guid.NewGuid();
        var secret = FrameworkIO.RandomBytes(32);
        await using var local = new TestNode(cluster, secret, "Minh (mẫu)");
        await using var peer = new TestNode(cluster, secret, "Anh (mẫu)");
        // No network host is started: the recipient's signed synthetic events are imported in memory.
        await local.InitializeAsync(); await peer.InitializeAsync();
        var localProfile = await local.Store.GetProfileAsync(); localProfile.Department = "Nhóm kỹ thuật"; await local.Store.SaveProfileAsync(localProfile);
        var peerProfile = await peer.Store.GetProfileAsync(); peerProfile.Department = "Nhóm thử nghiệm"; await peer.Store.SaveProfileAsync(peerProfile);
        var localInfo = await local.Store.GetNodeInfoAsync(); var peerInfo = await peer.Store.GetNodeInfoAsync();
        await local.Store.RememberPeerAsync(peerInfo, "127.0.0.1"); await peer.Store.RememberPeerAsync(localInfo, "127.0.0.1");
        var conversation = await local.Store.OpenDirectAsync(peerInfo.User.Id);
        await peer.Store.SaveOutgoingAsync(localInfo.User.Id, "Chào Minh! Bạn đã xem tài liệu hướng dẫn chưa?");
        var peerEvents = await peer.Host.Services.GetRequiredService<IDistributedStore>().GetEventRangeAsync(new(peerInfo.NodeId, 0));
        await local.Host.Services.GetRequiredService<IDistributedStore>().ImportEventsAsync(peerEvents);
        await local.Store.SaveOutgoingAsync(peerInfo.User.Id, "Mình đang xem, chiều nay sẽ gửi lại bản tổng hợp nhé.");
        await OnUi(async host =>
        {
            host.ClientSize = new Size(1368, 768);
            using var view = ActivatorUtilities.CreateInstance<MainForm>(local.Host.Services, new ChatImageService(local.Host.Services.GetRequiredService<IFileTransferService>()));
            view.EmbedInWorkspace((_, _, _, _) => { }, () => true);
            view.Dock = DockStyle.Fill; host.Controls.Add(view); view.Show(); await view.StartViewAsync();
            Field<System.Windows.Forms.Timer>(view, "_timer").Stop();
            await view.SelectConversationAsync(conversation);
            void Capture(Control control, string file)
            {
                using var image = new Bitmap(control.Width, control.Height);
                control.DrawToBitmap(image, new Rectangle(Point.Empty, control.Size));
                image.Save(Path.Combine(output, file));
            }
            try
            {
                Theme.SetMode(UiTheme.Light); await Task.Delay(100);
                Capture(view, "guide-chat.png");
                Theme.SetMode(UiTheme.Dark); await Task.Delay(100);
                var darkStatus = Field<ToolStripStatusLabel>(view, "_status");
                if (!SystemInformation.HighContrast)
                    Assert.Equal(Theme.Success, darkStatus.ForeColor);
                Capture(view, "guide-chat-dark.png");
                Theme.SetMode(UiTheme.Light);
                using (var folders = new SharedFoldersDialog(conversation, "Anh (mẫu)") { Opacity = 0 })
                {
                    var folderId = Guid.NewGuid();
                    folders.Panel.Bind(conversation, [new SharedFolder(new(peerInfo.User.Id, folderId), conversation, "Tài liệu tham khảo (mẫu)", false, true, DateTimeOffset.Now),
                        new SharedFolder(new(localInfo.User.Id, Guid.NewGuid()), conversation, "Hướng dẫn dùng chung (mẫu)", true, false, null)]);
                    folders.Show(host); await Task.Delay(100);
                    Capture(folders, "guide-shared-folders.png");
                }
                using var remote = new RemoteActionsDialog(conversation, "Anh (mẫu)") { Opacity = 0 };
                remote.UpdateState(online: true, armed: false, noteEnabled: false);
                remote.Show(host); await Task.Delay(100);
                Assert.False(remote.AllowRemote.Checked);
                var scroll = remote.Controls.OfType<Panel>().Single();
                Assert.Equal(0, scroll.AutoScrollPosition.Y);
                Capture(remote, "guide-remote-support.png");
            }
            finally { Theme.SetMode(UiTheme.Light); }
        });
    }
}