using System.Drawing;
using System.Windows.Forms;
using LanChat.Application;
using LanChat.Infrastructure;
using LanChat.WinForms;
using System.Reflection;
using LanChat.WinForms.Forms;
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
    public Task RemoteDesktopIndicatorKeepsACompactLocalStopAndNoRoutineResume() => OnUi(_ =>
    {
        var stopped = 0;
        using var desktopStop = RemoteShareIndicator.CreateStopButton(desktop: true, () => ++stopped);
        using var viewStop = RemoteShareIndicator.CreateStopButton(desktop: false, () => { });
        Assert.Equal("Dừng điều khiển", desktopStop.Text);
        Assert.Equal("Dừng điều khiển và chia sẻ màn hình", desktopStop.AccessibleName);
        Assert.True(desktopStop.PreferredSize.Height + desktopStop.Margin.Vertical <
            viewStop.PreferredSize.Height + viewStop.Margin.Vertical);
        desktopStop.PerformClick();
        Assert.Equal(1, stopped);
        Assert.Equal(("", false), RemoteShareIndicator.DesktopNotice(RemotePilotStatus.Granted));
        Assert.Equal(("Đang kết nối lại…", false), RemoteShareIndicator.DesktopNotice(RemotePilotStatus.Reconnecting));
        Assert.False(RemoteShareIndicator.DesktopNotice(RemotePilotStatus.PausedDesktop).AllowLocalResume);
        Assert.Equal(("", false), RemoteShareIndicator.DesktopNotice(RemotePilotStatus.PausedInput));
        Assert.Equal(("Chờ cửa sổ sẵn sàng…", false), RemoteShareIndicator.DesktopNotice(RemotePilotStatus.PausedInput, inputStillWaiting: true));
        Assert.True(RemoteShareIndicator.DesktopNotice(RemotePilotStatus.PausedInput, inputConfirmationRequired: true).AllowLocalResume);
        Assert.True(RemoteShareIndicator.DesktopNotice(RemotePilotStatus.AwaitingLocalResume).AllowLocalResume);
        return Task.CompletedTask;
    });

    [Fact]
    public Task RemoteDesktopAuthorizationShowsDeviceAndDisplayInFirstDialog() => OnUi(_ =>
    {
        var peer = new RemoteDesktopPeer(Guid.Parse("01234567-89ab-cdef-0123-456789abcdef"), "fixture");
        using var options = new RemoteDesktopOptions("Máy thử", owner: true, verifiedPeer: peer);
        Assert.Contains(Children(options).OfType<Label>(), label =>
            label.Text.Contains("Máy thử") && label.Text.Contains("01234567") &&
            label.Text.Contains("một phiên trong 2 phút") && label.Text.Contains("không hỏi lại"));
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
    public void RemoteTrayContinuationRequiresAnActiveOwnerShareAndExactSelectedConversation()
    {
        var chat = Guid.NewGuid();
        var another = Guid.NewGuid();
        bool Keep(bool tray = true, bool taken = true, bool active = true, Guid? selected = null,
            Guid? tracked = null, bool revoked = false) => MainForm.KeepDesktopShareOnTrayHide(
                tray, taken, active, chat, tracked ?? chat, selected ?? chat, revoked);
        Assert.True(Keep());
        Assert.False(Keep(tray: false)); // Ordinary tab/window hiding is not a tray action.
        Assert.False(Keep(taken: false)); // A waiting consent must never start while hidden.
        Assert.False(Keep(active: false)); // No authenticated frame/status, no visible stop, or not an owner share.
        Assert.False(Keep(selected: another));
        Assert.False(Keep(tracked: another));
        Assert.False(Keep(revoked: true));
        Assert.False(MainForm.KeepDesktopShareOnTrayHide(true, true, true, null, null, null, false));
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
        Assert.Same(previous, picture.Image);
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
