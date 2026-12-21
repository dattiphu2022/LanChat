using System.Drawing;
using LanChat.Application;
using LanChat.WinForms.Forms;
using Xunit;

namespace LanChat.Tests;

public sealed class RemoteDesktopInterruptionTests
{
    [Fact]
    public void DeniedForegroundIsNotRetriedAndNormalFocusCanRecoverWithoutEndingSession()
    {
        var gate = new DesktopResumeGate();
        var policy = new DesktopPauseGuard(gate);
        var prompt = new IntPtr(9);
        var editor = new IntPtr(12);
        RemoteDesktopAccess Probe(IntPtr foreground, bool reachable = true) =>
            policy.Evaluate(true, true, true, true, foreground, reachable, _ => IntPtr.Zero);
        Assert.Equal(RemoteDesktopAccess.Allowed, Probe(editor));
        Assert.Equal(RemoteDesktopAccess.InputBlocked, Probe(prompt, reachable: false));
        policy.Denied(prompt);
        Assert.Equal(RemoteDesktopAccess.InputBlocked, Probe(prompt));
        Assert.Equal(RemoteDesktopAccess.InputBlocked, Probe(prompt));
        Assert.Equal(RemoteDesktopAccess.Allowed, Probe(editor));
        Assert.False(gate.Required);
    }

    [Fact]
    public void TransientPointerDenialIsObservedEvenIfPopupAlreadyClosed()
    {
        var policy = new DesktopPauseGuard(new DesktopResumeGate());
        var editor = new IntPtr(22);
        var coordinate = new Point(-15, 255);
        policy.Denied(IntPtr.Zero, coordinate);
        Assert.Equal(RemoteDesktopAccess.InputBlocked, policy.Evaluate(true, true, true, true, editor, true, point =>
        {
            Assert.Equal(coordinate, point);
            return IntPtr.Zero;
        }));
        Assert.Equal(RemoteDesktopAccess.InputBlocked, policy.Evaluate(true, true, true, true, editor, true, _ => IntPtr.Zero));
        Assert.Equal(RemoteDesktopAccess.Allowed, policy.Evaluate(true, true, true, true, editor, true, _ => editor));
        policy.Denied(new IntPtr(44), coordinate);
        Assert.Equal(RemoteDesktopAccess.InputBlocked, policy.Evaluate(true, true, true, true, editor, true, _ => editor));
        Assert.Equal(RemoteDesktopAccess.Allowed, policy.Evaluate(true, true, true, true, editor, true, _ => editor));
    }

    [Fact]
    public void OrdinaryFocusLossDuringDispatchIsReportedEvenIfWindowRecoversBeforeOwnerProbe()
    {
        var gate = new DesktopResumeGate();
        var policy = new DesktopPauseGuard(gate);
        var editor = new IntPtr(21);
        RemoteDesktopAccess Probe(bool reachable = true) => policy.Evaluate(true, true, true, true,
            editor, reachable, _ => editor, _ => true);
        Assert.Equal(RemoteDesktopAccess.Allowed, Probe());
        Assert.False(policy.AllowDispatch(Probe(reachable: false)));
        // One observable paused status is mandatory even after the ordinary window is ready again.
        Assert.Equal(RemoteDesktopAccess.InputBlocked, Probe());
        Assert.False(gate.InputConfirmationRequired);
        Assert.Equal(RemoteDesktopAccess.Allowed, Probe());
        Assert.True(policy.AllowDispatch(Probe()));
        Assert.False(gate.Required);
        Assert.False(policy.AllowDispatch(RemoteDesktopAccess.Revoked));
        Assert.Equal(RemoteDesktopAccess.Revoked, policy.Evaluate(false, true, true, true, editor, true, _ => editor));
    }

    [Fact]
    public void OrdinaryWindowSwitchWithNullForegroundRecoversWithoutLocalApproval()
    {
        var gate = new DesktopResumeGate();
        var policy = new DesktopPauseGuard(gate);
        var first = new IntPtr(41);
        var second = new IntPtr(42);
        RemoteDesktopAccess Probe(IntPtr foreground, bool reachable) => policy.Evaluate(true, true, true, true,
            foreground, reachable, _ => foreground, w => w == first || w == second);
        Assert.Equal(RemoteDesktopAccess.Allowed, Probe(first, true));
        // Windows can briefly report no foreground while moving between ordinary windows.
        Assert.False(policy.AllowDispatch(Probe(IntPtr.Zero, false)));
        Assert.Equal(RemoteDesktopAccess.InputBlocked, Probe(IntPtr.Zero, false));
        Assert.Equal(RemoteDesktopAccess.InputBlocked, Probe(second, true));
        Assert.False(gate.InputConfirmationRequired);
        Assert.False(gate.Required);
        Assert.Equal(RemoteDesktopAccess.Allowed, Probe(second, true));
        Assert.True(policy.AllowDispatch(Probe(second, true)));
        // Protected or lost-indicator cases remain separate from the normal transition.
        Assert.Equal(RemoteDesktopAccess.Revoked, policy.Evaluate(true, true, true, false, second, true, _ => second));
        Assert.Equal(RemoteDesktopAccess.ScreenBlocked, policy.Evaluate(true, true, false, true, second, true, _ => second));
        Assert.Equal(RemoteDesktopAccess.AwaitingLocalResume, Probe(second, true));
    }

    [Fact]
    public void OrdinaryWindowReplacementDoesNotRequestManualApprovalButUnexplainedDenialDoes()
    {
        var gate = new DesktopResumeGate();
        var policy = new DesktopPauseGuard(gate);
        var oldWindow = new IntPtr(41);
        var nextWindow = new IntPtr(42);
        var point = new Point(10, 10);
        RemoteDesktopAccess Probe(IntPtr window, bool reachable = true) =>
            policy.Evaluate(true, true, true, true, window, true, _ => window, _ => reachable);
        policy.Denied(oldWindow, point);
        Assert.Equal(RemoteDesktopAccess.InputBlocked, Probe(nextWindow));
        Assert.False(gate.InputConfirmationRequired);
        Assert.Equal(RemoteDesktopAccess.Allowed, Probe(nextWindow));
        Assert.False(gate.InputConfirmationRequired);
        // Do not reinterpret an unchanged denied target as a routine focus change.
        policy.Denied(nextWindow, point);
        Assert.Equal(RemoteDesktopAccess.InputBlocked, Probe(nextWindow));
        Assert.False(gate.InputConfirmationRequired);
        Assert.Equal(RemoteDesktopAccess.InputBlocked, Probe(nextWindow, reachable: false));
        Assert.False(gate.InputConfirmationRequired);
        Assert.Equal(RemoteDesktopAccess.InputBlocked, Probe(nextWindow));
        Assert.True(gate.InputConfirmationRequired);
        Assert.Equal(RemoteDesktopAccess.InputBlocked, Probe(nextWindow));
        gate.ApproveInput();
        Assert.Equal(RemoteDesktopAccess.Allowed, Probe(nextWindow));
        Assert.False(gate.InputConfirmationRequired);
    }

    [Fact]
    public void OrdinaryVerifiedShellCanReactivatePointerWithoutKeyboardForeground()
    {
        var gate = new DesktopResumeGate();
        var policy = new DesktopPauseGuard(gate);
        var shell = new IntPtr(100);
        RemoteDesktopAccess Probe(bool verified = true, bool reachable = true, bool ordinary = true,
            bool indicator = true, bool active = true, bool sameDisplay = true) =>
            policy.Evaluate(active, sameDisplay, ordinary, indicator, IntPtr.Zero, reachable,
                _ => shell, w => w == shell, verifiedShellPointer: verified);
        Assert.Equal(RemoteDesktopAccess.InputBlocked, Probe(verified: false));
        Assert.Equal(RemoteDesktopAccess.InputBlocked, Probe(reachable: false));
        policy.ObserveInputPause(); // mode changes must observe an intervening pause, not reuse an old grant
        Assert.Equal(RemoteDesktopAccess.InputBlocked, Probe());
        Assert.Equal(RemoteDesktopAccess.Allowed, Probe());
        Assert.False(gate.InputConfirmationRequired);
        Assert.Equal(RemoteDesktopAccess.Revoked, Probe(indicator: false));
        Assert.Equal(RemoteDesktopAccess.Revoked, Probe(active: false));
        Assert.Equal(RemoteDesktopAccess.Revoked, Probe(sameDisplay: false));
        Assert.Equal(RemoteDesktopAccess.ScreenBlocked, Probe(ordinary: false));
        Assert.Equal(RemoteDesktopAccess.AwaitingLocalResume, Probe());
        Assert.True(gate.Required);
    }

    [Fact]
    public void VerifiedShellFallbackCannotClearPreviousDeniedWindowOrSendKeysOrOtherPointerTargets()
    {
        var gate = new DesktopResumeGate();
        var policy = new DesktopPauseGuard(gate);
        var deniedWindow = new IntPtr(101);
        var shell = new IntPtr(102);
        policy.Denied(deniedWindow, new Point(10, 10));
        Assert.Equal(RemoteDesktopAccess.InputBlocked, policy.Evaluate(true, true, true, true,
            IntPtr.Zero, true, _ => shell, _ => true, verifiedShellPointer: true));
        Assert.Equal(RemoteDesktopAccess.InputBlocked, policy.Evaluate(true, true, true, true,
            IntPtr.Zero, true, _ => shell, _ => true, verifiedShellPointer: true));
        Assert.True(InteractiveDesktopTarget.ShellPointerWindowMatches(shell, shell, true));
        Assert.False(InteractiveDesktopTarget.ShellPointerWindowMatches(shell, deniedWindow, true));
        Assert.False(InteractiveDesktopTarget.ShellPointerWindowMatches(shell, shell, false));
        Assert.False(InteractiveDesktopTarget.ShellPointerWindowMatches(IntPtr.Zero, IntPtr.Zero, true));
        Assert.True(InteractiveDesktopTarget.ShellPointerInputAllowed(RemoteInputKind.PointerMove, 0));
        Assert.True(InteractiveDesktopTarget.ShellPointerInputAllowed(RemoteInputKind.ButtonDown, 1));
        Assert.True(InteractiveDesktopTarget.ShellPointerInputAllowed(RemoteInputKind.ButtonUp, 1));
        Assert.False(InteractiveDesktopTarget.ShellPointerInputAllowed(RemoteInputKind.KeyDown, 30));
        Assert.False(InteractiveDesktopTarget.ShellPointerInputAllowed(RemoteInputKind.KeyUp, 30));
        Assert.False(InteractiveDesktopTarget.ShellPointerInputAllowed(RemoteInputKind.ButtonDown, 2));
        Assert.False(InteractiveDesktopTarget.ShellPointerInputAllowed(RemoteInputKind.VerticalWheel, 120));
        Assert.True(InteractiveDesktopTarget.ShellReleaseNeedsCleanup(RemoteInputKind.ButtonUp, true));
        Assert.False(InteractiveDesktopTarget.ShellReleaseNeedsCleanup(RemoteInputKind.ButtonUp, false));
        Assert.False(InteractiveDesktopTarget.ShellReleaseNeedsCleanup(RemoteInputKind.PointerMove, true));
    }

    [Fact]
    public void DesktopViewSnapshotTracksHiddenEpochAndNotifiesLocalStopExactlyOnce()
    {
        var input = new RemoteInputViewer(desktop: true);
        var events = new List<RemotePilotStatus>();
        input.DesktopStatusChanged += events.Add;
        var first = Guid.NewGuid();
        input.Mark(RemotePilotStatus.Granted, first);
        var before = input.DesktopViewState;
        Assert.Equal(first, before.Grant);
        input.Mark(RemotePilotStatus.PausedInput, Guid.Empty);
        var paused = input.DesktopViewState;
        Assert.True(paused.Revision > before.Revision);
        Assert.Equal(before.HiddenRevision, paused.HiddenRevision);
        input.Mark(RemotePilotStatus.PausedDesktop, Guid.Empty);
        var hidden = input.DesktopViewState;
        Assert.True(hidden.HiddenRevision > paused.HiddenRevision);
        var second = Guid.NewGuid();
        input.Mark(RemotePilotStatus.Granted, second);
        Assert.Equal(second, input.DesktopViewState.Grant);
        Assert.Equal(hidden.HiddenRevision, input.DesktopViewState.HiddenRevision);
        input.Stop();
        input.Stop();
        input.Mark(RemotePilotStatus.Granted, Guid.NewGuid());
        Assert.Equal(RemotePilotStatus.Ended, input.DesktopViewState.Status);
        Assert.Equal(Guid.Empty, input.DesktopViewState.Grant);
        Assert.True(input.DesktopViewState.HiddenRevision > hidden.HiddenRevision);
        Assert.Equal(1, events.Count(state => state == RemotePilotStatus.Ended));
    }

    [Fact]
    public void TryQueueReportsReleaseBarrierAndStaleGrantWithoutReplayingClick()
    {
        var input = new RemoteInputViewer(desktop: true);
        var first = Guid.NewGuid();
        input.Mark(RemotePilotStatus.Granted, first);
        Assert.True(input.TryQueue(new(RemoteInputKind.ReleaseAll), first));
        Assert.False(input.TryQueue(new(RemoteInputKind.ButtonDown, 1, 1, 1), first));
        Assert.Equal(RemoteInputKind.ReleaseAll, Assert.Single(input.Take().Inputs).Kind);
        Assert.Equal(RemotePilotOperation.None, input.Take().Operation);
        var second = Guid.NewGuid();
        input.Mark(RemotePilotStatus.Granted, second);
        Assert.False(input.TryQueue(new(RemoteInputKind.ButtonUp, 1, 1, 1), first));
        Assert.True(input.TryQueue(new(RemoteInputKind.ButtonDown, 2, 2, 1), second));
        Assert.Equal(new RemoteInput(RemoteInputKind.ButtonDown, 2, 2, 1), Assert.Single(input.Take().Inputs));
    }
    [Fact]
    public void ProtectedDesktopRequiresLocalApprovalAfterOrdinaryDesktopReturnsButNeverOverrulesHardStop()
    {
        var gate = new DesktopResumeGate();
        var policy = new DesktopPauseGuard(gate);
        var editor = new IntPtr(33);
        RemoteDesktopAccess Probe(bool ordinary = true, bool visible = true, bool active = true, bool screen = true) =>
            policy.Evaluate(active, screen, ordinary, visible, editor, true, _ => editor);
        Assert.Equal(RemoteDesktopAccess.ScreenBlocked, Probe(ordinary: false, visible: false));
        Assert.True(gate.Required);
        Assert.Equal(RemoteDesktopAccess.AwaitingLocalResume, Probe());
        Assert.Equal(RemoteDesktopAccess.AwaitingLocalResume, Probe());
        Assert.Equal(RemoteDesktopAccess.Revoked, Probe(visible: false));
        Assert.Equal(RemoteDesktopAccess.Revoked, Probe(active: false));
        Assert.Equal(RemoteDesktopAccess.Revoked, Probe(screen: false));
        gate.Approve();
        Assert.Equal(RemoteDesktopAccess.Allowed, Probe());
        Assert.Equal(RemoteDesktopAccess.ScreenBlocked, Probe(ordinary: false));
    }

    [Fact]
    public void PauseAndReconnectDiscardQueuedInputAndCannotOverrideLocalStop()
    {
        var viewer = new RemoteInputViewer(desktop: true);
        var grant = Guid.NewGuid();
        var states = new List<RemotePilotStatus>();
        viewer.DesktopStatusChanged += status => { Assert.Equal(status, viewer.Status); states.Add(status); };
        viewer.Mark(RemotePilotStatus.Granted, grant);
        viewer.Queue(new(RemoteInputKind.KeyDown, Value: 24));
        viewer.Mark(RemotePilotStatus.PausedDesktop, Guid.Empty);
        viewer.Queue(new(RemoteInputKind.KeyUp, Value: 24));
        viewer.Mark(RemotePilotStatus.AwaitingLocalResume, Guid.Empty);
        viewer.Mark(RemotePilotStatus.Reconnecting, Guid.Empty);
        var newGrant = Guid.NewGuid();
        viewer.Mark(RemotePilotStatus.Granted, newGrant);
        Assert.Equal(RemotePilotOperation.None, viewer.Take().Operation);
        viewer.Queue(new(RemoteInputKind.KeyDown, Value: 26), grant);
        Assert.Equal(RemotePilotOperation.None, viewer.Take().Operation);
        viewer.Queue(new(RemoteInputKind.KeyDown, Value: 25), newGrant);
        var reply = viewer.Take();
        Assert.Equal(newGrant, reply.Grant);
        Assert.Equal(25, Assert.Single(reply.Inputs).Value);
        Assert.True(viewer.Accepted);
        Assert.Equal(new[] { RemotePilotStatus.Granted, RemotePilotStatus.PausedDesktop, RemotePilotStatus.AwaitingLocalResume,
            RemotePilotStatus.Reconnecting, RemotePilotStatus.Granted }, states);
        viewer.Mark(RemotePilotStatus.Reconnecting, Guid.Empty);
        viewer.Stop();
        viewer.Mark(RemotePilotStatus.Granted, Guid.NewGuid());
        Assert.Equal(RemotePilotStatus.Ended, viewer.Status);
        Assert.Equal(RemotePilotOperation.Stop, viewer.Take().Operation);
    }

    [Fact]
    public void NormalPointerUsesTheSharedPixelNotAChosenAppWhileKeysRemainInScope()
    {
        var monitor = new Rectangle(-1920, 0, 1920, 1080);
        var spanningWindow = new Rectangle(-100, 200, 400, 300);
        Assert.False(InteractiveDesktopTarget.FocusOnDisplay(monitor, spanningWindow));
        Assert.True(InteractiveDesktopTarget.FocusOnDisplay(monitor, new Rectangle(-300, 200, 120, 120)));
        Assert.False(InteractiveDesktopTarget.FocusOnDisplay(monitor, new Rectangle(-1, 100, 500, 500)));
        Assert.False(InteractiveDesktopTarget.FocusOnDisplay(monitor, new Rectangle(0, 100, 500, 500)));
        Assert.True(InteractiveDesktopTarget.WheelDestination(true, true, true));
        Assert.False(InteractiveDesktopTarget.WheelDestination(false, true, true));
        Assert.False(InteractiveDesktopTarget.WheelDestination(true, false, true));
        Assert.False(InteractiveDesktopTarget.WheelDestination(true, true, false));
        Assert.True(InteractiveDesktopTarget.AcceptsPointer(monitor, new Point(-1, 1079), normalTarget: true));
        Assert.True(InteractiveDesktopTarget.AcceptsPointer(monitor, new Point(-1800, 1043), normalTarget: true));
        Assert.False(InteractiveDesktopTarget.AcceptsPointer(monitor, new Point(-200, 500), normalTarget: false));
        Assert.False(InteractiveDesktopTarget.AcceptsPointer(monitor, new Point(0, 100), normalTarget: true));
    }

    [Fact]
    public void SameOrdinaryWindowCanResumeOnlyWithLocalApprovalAndReachableTarget()
    {
        var gate = new DesktopResumeGate();
        var policy = new DesktopPauseGuard(gate);
        var target = new IntPtr(9);
        RemoteDesktopAccess Probe(bool eligible = true) =>
            policy.Evaluate(true, true, true, true, target, true, _ => target, _ => eligible);
        policy.Denied(target, new Point(10, 10));
        Assert.Equal(RemoteDesktopAccess.InputBlocked, Probe());
        Assert.Equal(RemoteDesktopAccess.InputBlocked, Probe());
        gate.ApproveInput();
        Assert.Equal(RemoteDesktopAccess.InputBlocked, Probe(false));
        Assert.Equal(RemoteDesktopAccess.Allowed, Probe());
        policy.Denied(target);
        Assert.Equal(RemoteDesktopAccess.InputBlocked, Probe());
        Assert.Equal(RemoteDesktopAccess.InputBlocked, Probe());
    }

    [Fact]
    public void NormalOwnedPopupUsesVerifiedPointRegardlessOfOtherDisplayForeground()
    {
        var gate = new DesktopResumeGate();
        var policy = new DesktopPauseGuard(gate);
        var foreground = new IntPtr(5);
        var visiblePopup = new IntPtr(7);
        var screen = new Rectangle(-1000, -50, 1000, 800);
        var insidePopup = new Point(-200, 300);
        Assert.Equal(RemoteDesktopAccess.Allowed,
            policy.Evaluate(true, true, true, true, foreground, true, _ => visiblePopup));
        Assert.True(InteractiveDesktopTarget.AcceptsPointer(screen, insidePopup, normalTarget: true));
        Assert.False(InteractiveDesktopTarget.AcceptsPointer(screen, insidePopup, normalTarget: false));
        Assert.False(InteractiveDesktopTarget.AcceptsPointer(screen, new Point(0, 300), normalTarget: true));
    }

    [Fact]
    public void DownscaledPictureCanTargetAllFourCornersWithoutEscapingLetterbox()
    {
        var viewport = new Size(250, 200);
        var image = new Size(1920, 1080);
        Assert.True(RemoteScreenViewer.TryMap(viewport, image, new Point(0, 30), out var topLeft));
        Assert.True(RemoteScreenViewer.TryMap(viewport, image, new Point(249, 30), out var topRight));
        Assert.True(RemoteScreenViewer.TryMap(viewport, image, new Point(0, 169), out var bottomLeft));
        Assert.True(RemoteScreenViewer.TryMap(viewport, image, new Point(249, 169), out var bottomRight));
        Assert.Equal(new Point(0, 0), topLeft);
        Assert.Equal(new Point(1919, 0), topRight);
        Assert.Equal(new Point(0, 1079), bottomLeft);
        Assert.Equal(new Point(1919, 1079), bottomRight);
        Assert.False(RemoteScreenViewer.TryMap(viewport, image, new Point(249, 170), out _));
    }

    [Fact]
    public void NativeNeutralReleaseTracksEvenPartialOrBlockedResult()
    {
        var keys = new HashSet<int> { 29, 30 };
        var buttons = new HashSet<int> { 1 };
        InteractiveDesktopTarget.RecordReleased(keys, buttons, [29, 30], [1], 0);
        Assert.Equal(2, keys.Count);
        Assert.Single(buttons);
        InteractiveDesktopTarget.RecordReleased(keys, buttons, [29, 30], [1], 1);
        Assert.Equal(30, Assert.Single(keys));
        Assert.Equal(1, Assert.Single(buttons));
        InteractiveDesktopTarget.RecordReleased(keys, buttons, [30], [1], 2);
        Assert.Empty(keys);
        Assert.Empty(buttons);
    }

    [Fact]
    public void GdiCopyFailureDuringDesktopSwitchIsPausedButOrdinaryFailureIsNotHidden()
    {
        Assert.IsType<RemoteDesktopUnavailableException>(GdiScreenSource.CaptureFailure(false, 5));
        var ordinary = Assert.IsType<IOException>(GdiScreenSource.CaptureFailure(true, 5));
        Assert.Equal(5, Assert.IsType<System.ComponentModel.Win32Exception>(ordinary.InnerException).NativeErrorCode);
    }

    [Fact]
    public void OfflinePresenceDoesNotEndTheCurrentTakenArmButStillBlocksWaitingOrAnotherChat()
    {
        var chat = Guid.NewGuid();
        var peer = new RemoteDesktopPeer(Guid.NewGuid(), "fixture");
        var display = new DesktopShareDisplay("monitor-fixture", new Rectangle(0, 0, 800, 600));
        using var arm = new DesktopArm(chat, peer, 0, null, display);
        Assert.True(MainForm.StopDesktopArmForPresence(arm, chat, online: false));
        Assert.False(MainForm.StopDesktopArmForPresence(arm, chat, online: true));
        Assert.True(arm.TryTake(new RemoteScreenOffer(chat, peer.Node, "Demo", Desktop: true, DesktopBinding: peer.Binding), chat));
        Assert.False(MainForm.StopDesktopArmForPresence(arm, chat, online: false));
        Assert.True(MainForm.StopDesktopArmForPresence(arm, Guid.NewGuid(), online: true));
        Assert.True(MainForm.StopDesktopArmForPresence(arm, null, online: false));
    }
}
