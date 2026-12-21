using System.Drawing;
using System.Windows.Forms;
using LanChat.Application;
using LanChat.Infrastructure;
using LanChat.WinForms;
using System.Reflection;
using LanChat.WinForms.Forms;
using LanChat.WinForms.Controls;
using Xunit;

namespace LanChat.Tests;

public sealed partial class WindowsUiTests
{
    [Fact]
    public Task RemotePauseUiBorderIsOneNativePixelAtNegativeMonitorOrigin() => OnUi(_ =>
    {
        var screen = new Rectangle(-1920, -256, 1920, 1080);
        var segments = RemoteShareIndicator.BorderSegments(screen);
        Assert.Equal(new[]
        {
            new Rectangle(-1920, -256, 1920, 1),
            new Rectangle(-1920, 823, 1920, 1),
            new Rectangle(-1920, -255, 1, 1078),
            new Rectangle(-1, -255, 1, 1078)
        }, segments);
        foreach (var segment in segments)
        {
            using var edge = RemoteShareIndicator.CreateBorderWindow(segment, () => { });
            Assert.Equal(AutoScaleMode.None, edge.AutoScaleMode);
            Assert.True(RemoteShareIndicator.PlaceBorderWindow(edge, segment), $"Cạnh Win32 {edge.Bounds} không khớp {segment}");
            Assert.False(edge.Visible);
        }
        return Task.CompletedTask;
    });

    [Fact]
    public Task RemoteDesktopStopIsInChatAndResumeAppearsOnlyWhenRequired() => OnUi(host =>
    {
        using var chat = new ChatViewControl();
        host.Controls.Add(chat);
        var surface = chat.DesktopShare;
        var stop = Button(surface, "Dừng điều khiển");
        var resume = Button(surface, "Tiếp tục chia sẻ");
        var stopped = 0;
        var resumed = 0;
        surface.StopRequested += () => ++stopped;
        surface.ResumeRequested += () => ++resumed;
        Assert.False(surface.Visible);

        surface.Present("");
        Assert.True(surface.HasVisibleStop);
        Assert.False(resume.Visible);
        Assert.Equal("Dừng điều khiển và chia sẻ màn hình", stop.AccessibleName);
        Assert.Same(host, stop.FindForm());
        stop.PerformClick();
        Assert.Equal(1, stopped);

        surface.Present("Đang kết nối lại…");
        Assert.True(surface.HasVisibleStop);
        Assert.False(resume.Visible);

        surface.Present("Cần bạn xác nhận lại", allowLocalResume: true);
        Assert.True(resume.Visible);
        resume.PerformClick();
        Assert.Equal(1, resumed);
        surface.Present(null);
        Assert.False(surface.HasVisibleStop);

        Assert.True(RemoteShareIndicator.HasExpectedStopSurfaces(desktop: true, count: 4, hotkeyRegistered: true));
        Assert.False(RemoteShareIndicator.HasExpectedStopSurfaces(desktop: true, count: 4, hotkeyRegistered: false));
        Assert.False(RemoteShareIndicator.HasExpectedStopSurfaces(desktop: true, count: 5, hotkeyRegistered: true));
        Assert.True(RemoteShareIndicator.HasExpectedStopSurfaces(desktop: false, count: 5, hotkeyRegistered: false));
        Assert.Equal(("", false), RemoteShareIndicator.DesktopNotice(RemotePilotStatus.Granted));
        Assert.Equal(("Đang kết nối lại…", false), RemoteShareIndicator.DesktopNotice(RemotePilotStatus.Reconnecting));
        Assert.False(RemoteShareIndicator.DesktopNotice(RemotePilotStatus.PausedDesktop).AllowLocalResume);
        Assert.Equal(("", false), RemoteShareIndicator.DesktopNotice(RemotePilotStatus.PausedInput));
        var waiting = RemoteShareIndicator.DesktopNotice(RemotePilotStatus.PausedInput, inputStillWaiting: true);
        Assert.StartsWith("Chờ cửa sổ ổn định.", waiting.Notice);
        Assert.False(waiting.AllowLocalResume);
        Assert.True(RemoteShareIndicator.DesktopNotice(RemotePilotStatus.PausedInput, inputConfirmationRequired: true).AllowLocalResume);
        Assert.True(RemoteShareIndicator.DesktopNotice(RemotePilotStatus.AwaitingLocalResume).AllowLocalResume);
        return Task.CompletedTask;
    });

    [Fact]
    public Task RemoteDesktopStopRemainsReachableAtNarrowChatWidths() => OnUi(host =>
    {
        using var chat = new ChatViewControl();
        host.Controls.Add(chat);
        var surface = chat.DesktopShare;
        var stop = Button(surface, "Dừng điều khiển");
        var stopped = 0;
        surface.StopRequested += () => ++stopped;
        foreach (var width in new[] { 430, 320 })
        {
            host.ClientSize = new Size(width, 650);
            surface.Present("Chờ cửa sổ ổn định. Nếu kéo dài, nhả chuột/phím và trở về màn hình đã chọn.");
            host.PerformLayout(); chat.PerformLayout(); surface.PerformLayout();
            Assert.True(surface.HasVisibleStop);
            Assert.True(surface.ClientRectangle.Contains(stop.Bounds), $"Stop {stop.Bounds} escaped {surface.ClientRectangle} at {width}px");
            stop.PerformClick();
        }
        Assert.Equal(2, stopped);
        return Task.CompletedTask;
    });

    [Fact]
    public void RemoteDesktopPrivilegeWarningSeparatesAdministratorAndUnverifiedRights()
    {
        var elevated = MainForm.DesktopPrivilegeNotice(administrator: true);
        Assert.Contains("đang chạy với quyền quản trị nên không thể bắt đầu phiên điều khiển", elevated);
        Assert.Contains("không cấp quyền quản trị cho máy đối diện", elevated);
        Assert.Contains("Chỉ xem màn hình", elevated);
        var unknown = MainForm.DesktopPrivilegeNotice(administrator: false);
        Assert.Contains("chưa xác minh", unknown);
        Assert.Contains("Không thể cấp quyền điều khiển", unknown);
    }

    [Fact]
    public Task RemoteDesktopAuthorizationShowsDeviceAndDisplayInFirstDialog() => OnUi(_ =>
    {
        var peer = new RemoteDesktopPeer(Guid.Parse("01234567-89ab-cdef-0123-456789abcdef"), "fixture");
        using var options = new RemoteDesktopOptions("Máy thử", owner: true, verifiedPeer: peer);
        Assert.Contains(Children(options).OfType<Label>(), label =>
            label.Text.Contains("Máy thử") && label.Text.Contains("01234567") &&
            label.Text.Contains("một phiên trong 2 phút") && label.Text.Contains("không hỏi lại") && label.Text.Contains("không cấp quyền quản trị"));
        var monitor = Children(options).OfType<ComboBox>().Single(box => box.AccessibleName == "Màn hình cho phép điều khiển");
        Assert.NotEmpty(monitor.Items);
        Assert.NotNull(options.Display);
        Assert.Equal("Cho phép", Button(options, "Cho phép").Text);
        return Task.CompletedTask;
    });

    [Fact]
    public Task RemoteDesktopReservedApprovalWithMissingMonitorDoesNotShowOrStart() => OnUi(async _ =>
    {
        var conversation = Guid.NewGuid();
        var peer = new RemoteDesktopPeer(Guid.NewGuid(), "fixture");
        var offer = new RemoteScreenOffer(conversation, peer.Node, "Máy thử", Desktop: true, DesktopBinding: peer.Binding);
        var absentDisplay = new DesktopShareDisplay("not-a-display-" + Guid.NewGuid(), new Rectangle(0, 0, 100, 100));
        using var arm = new DesktopArm(conversation, peer, 0, null, absentDisplay);
        Assert.True(arm.TryTake(offer, conversation));
        using var prompt = new RemoteScreenPrompt(offer, desktopArm: arm);
        prompt.StartAuthorizedDesktop(offer, CancellationToken.None);
        Assert.Null(await prompt.Answer);
        Assert.False(prompt.HasActiveDesktopShare);
        Assert.True(prompt.IsDisposed);
        using var viewOnly = new RemoteScreenPrompt(offer with { Desktop = false });
        Assert.NotNull(Button(viewOnly, "Bắt đầu chia sẻ"));
        Assert.False(viewOnly.Answer.IsCompleted);
    });

    [Fact]
    public void RemoteOwnerRequiresReachableChatStopOrTrayStop()
    {
        Assert.True(MainForm.MissingDesktopOwnerStop(ownerShare: true, visibleChatStop: false, availableTrayStop: false));
        Assert.False(MainForm.MissingDesktopOwnerStop(ownerShare: true, visibleChatStop: false, availableTrayStop: true));
        Assert.False(MainForm.MissingDesktopOwnerStop(ownerShare: true, visibleChatStop: true, availableTrayStop: false));
        Assert.False(MainForm.MissingDesktopOwnerStop(ownerShare: false, visibleChatStop: false, availableTrayStop: false));
    }

    [Fact]
    public void EstablishedOwnerCanChangeChatsWithoutLosingTheGrantWhenTrayStopRemains()
    {
        var shared = Guid.NewGuid();
        var otherChat = Guid.NewGuid();
        var peer = new RemoteDesktopPeer(Guid.NewGuid(), "test device");
        using var arm = new DesktopArm(shared, peer, 0, null, new DesktopShareDisplay("test screen", new Rectangle(0, 0, 800, 600)));
        Assert.True(arm.TryTake(new RemoteScreenOffer(shared, peer.Node, "Test", Desktop: true, DesktopBinding: peer.Binding), shared));

        // The same session stays bound to the opening chat even as the selected chat and online indicator change.
        var keep = MainForm.KeepEstablishedDesktopOwner(arm.Taken, true, arm.Conversation, shared,
            revoked: false, localStopAvailable: true);
        Assert.True(keep);
        Assert.False(MainForm.StopDesktopArmForPresence(arm, otherChat, online: true, keepEstablished: keep));
        Assert.False(MainForm.StopTrackedScreenForContext(shared, otherChat, keep));
        // No selected chat means another network/view is selected or the pane is hidden/minimized.
        Assert.False(MainForm.StopDesktopArmForPresence(arm, null, online: false, keepEstablished: keep));
        Assert.False(MainForm.StopTrackedScreenForContext(shared, null, keep));
        Assert.True(MainForm.StopTrackedScreenForContext(shared, null, keepEstablished: false));
    }

    [Fact]
    public void OwnerContinuationRequiresEstablishedGrantMatchingOriginAndReachableStop()
    {
        var chat = Guid.NewGuid();
        var other = Guid.NewGuid();
        Assert.True(MainForm.KeepEstablishedDesktopOwner(true, true, chat, chat, false, true));
        Assert.False(MainForm.KeepEstablishedDesktopOwner(false, true, chat, chat, false, true));
        Assert.False(MainForm.KeepEstablishedDesktopOwner(true, false, chat, chat, false, true));
        Assert.False(MainForm.KeepEstablishedDesktopOwner(true, true, chat, other, false, true));
        Assert.False(MainForm.KeepEstablishedDesktopOwner(true, true, chat, chat, true, true));
        Assert.False(MainForm.KeepEstablishedDesktopOwner(true, true, chat, chat, false, false));
        Assert.False(MainForm.KeepEstablishedDesktopOwner(true, true, null, null, false, true));
    }

    [Fact]
    public void ViewerOnlyContinuesOutOfContextAfterAcceptanceWhileStillLive()
    {
        var originalChat = Guid.NewGuid();
        var elsewhere = Guid.NewGuid();
        Assert.True(MainForm.StopTrackedScreenForContext(originalChat, elsewhere,
            MainForm.KeepEstablishedDesktopViewer(false, false, originalChat, false)));
        var accepted = MainForm.KeepEstablishedDesktopViewer(true, false, originalChat, false);
        Assert.False(MainForm.StopTrackedScreenForContext(originalChat, elsewhere, accepted));
        Assert.False(MainForm.StopTrackedScreenForContext(originalChat, null, accepted));
        Assert.False(MainForm.KeepEstablishedDesktopViewer(true, true, originalChat, false));
        Assert.False(MainForm.KeepEstablishedDesktopViewer(true, false, originalChat, true));
        Assert.False(MainForm.KeepEstablishedDesktopViewer(true, false, null, false));
    }

    [Fact]
    public void TrayStopRemainsScopedToTheOriginalSessionAndCannotStopItsReplacement()
    {
        var original = new object();
        var newer = new object();
        object? current = original;
        var running = true;
        var stopped = new List<object>();
        var stop = MainForm.BindDesktopStop(original, () => current, _ => running, stopped.Add);
        stop();
        Assert.Same(original, Assert.Single(stopped));
        running = false;
        stop();
        running = true;
        current = newer;
        stop();
        current = null;
        stop();
        Assert.Same(original, Assert.Single(stopped));
    }

    [Fact]
    public Task RemoteWorkspaceXIsTrayHideUntilRestoredOrExplicitlyExited() => OnUi(async host =>
    {
        var directory = Temp();
        using var service = new UpdateService(directory);
        using var workspace = new NetworkWorkspace(new NetworkCatalog(new NodeOptions { DataDirectory = directory }),
            new WindowsStartup(directory), service) { Opacity = 0 };
        workspace.Show(host);
        Assert.False(workspace.TraySessionVisibleIndicatorAllowed);
        var tray = Assert.IsType<NotifyIcon>(typeof(NetworkWorkspace).GetField("_tray",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(workspace));
        Assert.Contains(tray.ContextMenuStrip!.Items.OfType<ToolStripMenuItem>(), item => item.Text == "Dừng điều khiển");
        // The actual WinForms Close() follows the same UserClosing route as clicking X.
        workspace.Close();
        Assert.False(workspace.IsDisposed);
        Assert.False(workspace.Visible);
        Assert.True(workspace.TraySessionVisibleIndicatorAllowed);
        await Task.Delay(700); // The normal arm timer interval is 500ms.
        Assert.True(workspace.TraySessionVisibleIndicatorAllowed);
        var restore = typeof(NetworkWorkspace).GetMethod("RestoreWindow", BindingFlags.NonPublic | BindingFlags.Instance)!;
        restore.Invoke(workspace, null);
        Assert.True(workspace.Visible);
        Assert.False(workspace.TraySessionVisibleIndicatorAllowed);
        workspace.Hide(); // Non-tray hiding must not acquire a tray exception.
        Assert.False(workspace.TraySessionVisibleIndicatorAllowed);
        restore.Invoke(workspace, null);
        workspace.Close();
        Assert.True(workspace.TraySessionVisibleIndicatorAllowed);
        workspace.ExitApplication();
        Assert.False(workspace.TraySessionVisibleIndicatorAllowed);
        await Until(() => workspace.IsDisposed);
    });

    [Fact]
    public Task RemoteDesktopGrantWaitsForNativePaintNotBitmapAssignment() => OnUi(async host =>
    {
        var input = new RemoteInputViewer(desktop: true);
        using var viewer = new RemoteScreenViewer("Peer", input) { Opacity = 0 };
        viewer.Show(host);
        var picture = Children(viewer).OfType<RemoteInputPictureBox>().Single();
        picture.Hide();
        var grant = Guid.NewGuid();
        input.Mark(RemotePilotStatus.Granted, grant);
        await viewer.RenderAsync(new RemoteScreenFrame(3, 2, new byte[24]), CancellationToken.None);
        Assert.NotNull(picture.Image);
        Assert.False(picture.DesktopKey!(30, false));
        Assert.Equal(RemotePilotOperation.None, input.Take().Operation);
        var painted = false;
        picture.ImagePainted += _ => painted = true;
        picture.Show();
        picture.Update();
        await Until(() => painted);
        Assert.True(picture.DesktopKey!(30, false));
        Assert.Equal(grant, input.Take().Grant);
    });

    [Fact]
    public Task RemoteDesktopGrantReplacementDiscardsPriorPointerBookkeepingAndStaleFrame() => OnUi(async host =>
    {
        var input = new RemoteInputViewer(desktop: true);
        using var viewer = new RemoteScreenViewer("Máy kiểm thử", input) { Opacity = 0 };
        viewer.Show(host);
        var picture = Children(viewer).OfType<RemoteInputPictureBox>().Single();
        var type = typeof(RemoteScreenViewer);
        var buttons = (HashSet<int>)type.GetField("_pointerButtons", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(viewer)!;
        var last = type.GetField("_lastSharedPixel", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var a = Guid.NewGuid();
        input.Mark(RemotePilotStatus.Granted, a);
        await viewer.RenderAsync(new RemoteScreenFrame(2, 2, new byte[16]), CancellationToken.None);
        Assert.True(picture.DesktopKey!(30, false));
        _ = input.Take();
        buttons.Add(1); // synthetic bookkeeping only: no real capture or input injection
        last.SetValue(viewer, new Point(1, 1));
        var b = Guid.NewGuid();
        input.Mark(RemotePilotStatus.Granted, b);
        Assert.False(picture.DesktopKey!(30, false));
        await viewer.RenderAsync(new RemoteScreenFrame(2, 2, new byte[16]), CancellationToken.None);
        Assert.Empty(buttons);
        Assert.Null(last.GetValue(viewer));
        Assert.Equal(RemotePilotOperation.None, input.Take().Operation);
        var oldFrame = viewer.RenderAsync(new RemoteScreenFrame(2, 2, new byte[16]), CancellationToken.None);
        input.Mark(RemotePilotStatus.PausedDesktop, Guid.Empty);
        var c = Guid.NewGuid();
        input.Mark(RemotePilotStatus.Granted, c);
        await oldFrame;
        Assert.Null(picture.Image);
        Assert.False(picture.DesktopKey!(30, false));
        await viewer.RenderAsync(new RemoteScreenFrame(2, 2, new byte[16]), CancellationToken.None);
        Assert.NotNull(picture.Image);
        Assert.True(picture.DesktopKey!(31, false));
        Assert.Equal(c, input.Take().Grant);
        // A delayed notification must not clear an already painted frame for the current grant.
        type.GetMethod("OnDesktopViewStatusChanged", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(viewer, [RemotePilotStatus.PausedDesktop]);
        await Task.Delay(80);
        Assert.NotNull(picture.Image);
        Assert.True(picture.DesktopKey!(32, false));
        Assert.Equal(c, input.Take().Grant);
        // Defensive: even a malformed reuse of a prior GUID cannot authorize an older picture.
        input.Mark(RemotePilotStatus.PausedInput, Guid.Empty);
        input.Mark(RemotePilotStatus.Granted, c);
        Assert.False(picture.DesktopKey!(32, false));
        await viewer.RenderAsync(new RemoteScreenFrame(2, 2, new byte[16]), CancellationToken.None);
        Assert.True(picture.DesktopKey!(32, false));
        Assert.Equal(c, input.Take().Grant);
        // A click rejected by the neutral-release barrier must not create local pointer bookkeeping.
        input.TryQueue(new(RemoteInputKind.ReleaseAll), c);
        var mouseDown = typeof(Control).GetMethod("OnMouseDown", BindingFlags.Instance | BindingFlags.NonPublic)!;
        mouseDown.Invoke(picture, [new MouseEventArgs(MouseButtons.Left, 1, picture.ClientSize.Width / 2, picture.ClientSize.Height / 2, 0)]);
        Assert.Empty(buttons);
        Assert.Null(last.GetValue(viewer));
        Assert.Equal(RemoteInputKind.ReleaseAll, Assert.Single(input.Take().Inputs).Kind);
        Assert.Equal(RemotePilotOperation.None, input.Take().Operation);
        input.Stop();
        await Until(() => picture.Image is null);
        Assert.False(picture.DesktopKey!(30, false));
    });
    [Fact]
    public Task RemotePauseUiClearsOldPictureAndInputButKeepsStopAndChat() => OnUi(async host =>
    {
        var input = new RemoteInputViewer(desktop: true);
        var firstGrant = Guid.NewGuid();
        using var viewer = new RemoteScreenViewer("Máy kiểm thử", input) { Opacity = 0 };
        viewer.AttachChat(new RemoteViewerChatPanel(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Máy kiểm thử",
            "Bản nháp cục bộ", () => 0, _ => Task.FromResult<IReadOnlyList<LanChat.Domain.Message>>([]),
            _ => Task.CompletedTask, _ => { }, viewer.End));
        viewer.Show(host);
        var picture = Children(viewer).OfType<RemoteInputPictureBox>().Single();
        var chat = Children(viewer).OfType<RemoteViewerChatPanel>().Single();
        bool Status(string text) => Children(viewer).OfType<Label>().Any(label => label.Text.Contains(text));
        Button(viewer, "Mở chat").PerformClick();
        input.Mark(RemotePilotStatus.Granted, firstGrant);
        await viewer.RenderAsync(new RemoteScreenFrame(2, 2, new byte[16]), CancellationToken.None);
        var previous = picture.Image;
        Assert.NotNull(previous);

        Assert.True(picture.DesktopKey!(30, false));
        input.Mark(RemotePilotStatus.PausedInput, Guid.Empty);
        await Until(() => Status("Đang chờ cửa sổ cho phép thao tác"));
        var waitingLabel = Children(viewer).OfType<Label>().Single(label => label.Text == "Đang chờ cửa sổ cho phép thao tác.");
        Assert.Contains("nhả chuột/phím", waitingLabel.AccessibleDescription);
        Assert.Same(previous, picture.Image);
        // A normal desktop popup can change the frame while remote input is blocked.
        var popup = new byte[16]; popup[2] = 255;
        await viewer.RenderAsync(new RemoteScreenFrame(2, 2, popup), CancellationToken.None);
        Assert.Equal(Color.Red.ToArgb(), ((Bitmap)picture.Image!).GetPixel(0, 0).ToArgb());
        Assert.False(picture.DesktopKey!(30, false));
        Assert.Equal(RemotePilotOperation.None, input.Take().Operation);

        input.Mark(RemotePilotStatus.PausedDesktop, Guid.Empty);
        await Until(() => picture.Image is null && Status("Tạm dừng hình ảnh"));
        Assert.True(Button(viewer, "Dừng xem").Visible && chat.Visible);
        await viewer.RenderAsync(new RemoteScreenFrame(2, 2, new byte[16]), CancellationToken.None);
        Assert.Null(picture.Image);

        input.Mark(RemotePilotStatus.AwaitingLocalResume, Guid.Empty);
        await Until(() => Status("chờ người chia sẻ bấm Tiếp tục"));
        Assert.False(picture.DesktopKey!(30, false));

        input.Mark(RemotePilotStatus.Reconnecting, Guid.Empty);
        await Until(() => Status("Đang kết nối lại"));
        Assert.True(chat.Visible);
        Assert.Null(picture.Image);

        var nextGrant = Guid.NewGuid();
        input.Mark(RemotePilotStatus.Granted, nextGrant);
        await Until(() => Status("Đang nhận ảnh màn hình mới"));
        Assert.False(picture.DesktopKey!(30, false));
        Assert.Equal(RemotePilotOperation.None, input.Take().Operation);
        await viewer.RenderAsync(new RemoteScreenFrame(2, 2, new byte[16]), CancellationToken.None);
        Assert.NotNull(picture.Image);
        Assert.NotSame(previous, picture.Image);
        Assert.True(picture.DesktopKey!(48, false));
        var fresh = input.Take();
        Assert.Equal(nextGrant, fresh.Grant);
        Assert.Equal(new RemoteInput(RemoteInputKind.KeyDown, Value: 48), Assert.Single(fresh.Inputs));
    });
}
