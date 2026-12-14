using LanChat.Application;

namespace LanChat.WinForms.Forms;

internal sealed class DesktopResumeGate
{
    private int _required, _inputApproval, _inputConfirmationRequired;
    // Presentation only: an input pause does not always require another local choice.
    internal bool InputConfirmationRequired => Volatile.Read(ref _inputConfirmationRequired) != 0;
    internal void SetInputConfirmationRequired(bool required) => Volatile.Write(ref _inputConfirmationRequired, required ? 1 : 0);
    internal bool Required => Volatile.Read(ref _required) != 0;
    internal void Require()
    {
        Interlocked.Exchange(ref _required, 1);
        ClearInputApproval();
        SetInputConfirmationRequired(false);
    }
    internal void Approve() => Interlocked.Exchange(ref _required, 0);
    internal void ApproveInput() => Interlocked.Exchange(ref _inputApproval, 1);
    internal bool ConsumeInputApproval() => Interlocked.Exchange(ref _inputApproval, 0) != 0;
    internal void ClearInputApproval() => Interlocked.Exchange(ref _inputApproval, 0);
}

// Must be called under the input target's dispatch gate. Never retry a denied Windows target in place.
internal sealed class DesktopPauseGuard(DesktopResumeGate resume)
{
    private IntPtr _deniedWindow;
    private Point? _deniedPoint;
    private bool _denied, _observePause;

    internal void Denied(IntPtr window, Point? point = null)
    {
        resume.ClearInputApproval();
        resume.SetInputConfirmationRequired(false);
        _deniedWindow = window;
        _deniedPoint = point;
        _denied = _observePause = true;
    }

    internal void ObserveInputPause() => _observePause = true;

    // A dispatch-time ordinary transition can disappear before the owner's next probe.
    // Emit one blocked observation so the batch is dropped, not treated as an unexplained failure.
    internal bool AllowDispatch(RemoteDesktopAccess access)
    {
        if (access == RemoteDesktopAccess.InputBlocked) ObserveInputPause();
        return access == RemoteDesktopAccess.Allowed;
    }

    private RemoteDesktopAccess WithoutInputConfirmation(RemoteDesktopAccess access)
    {
        resume.SetInputConfirmationRequired(false);
        return access;
    }
    internal void ScreenBlocked() => resume.Require();

    internal RemoteDesktopAccess Evaluate(bool active, bool sameDisplay, bool ordinaryDesktop, bool indicatorVisible,
        IntPtr foreground, bool reachable, Func<Point, IntPtr> windowAt, Func<IntPtr, bool>? canReachWindow = null,
        bool verifiedShellPointer = false)
    {
        if (!active || !sameDisplay) return WithoutInputConfirmation(RemoteDesktopAccess.Revoked);
        if (!ordinaryDesktop)
        {
            ScreenBlocked();
            return RemoteDesktopAccess.ScreenBlocked;
        }
        if (!indicatorVisible) return WithoutInputConfirmation(RemoteDesktopAccess.Revoked);
        if (resume.Required) return WithoutInputConfirmation(RemoteDesktopAccess.AwaitingLocalResume);
        // A verified ordinary shell may receive a fresh pointer activation without a keyboard foreground.
        // Never use that path to clear any recorded denial or the protected-desktop resume requirement.
        if (!reachable || (foreground == IntPtr.Zero && !verifiedShellPointer) || (verifiedShellPointer && _denied))
            return WithoutInputConfirmation(RemoteDesktopAccess.InputBlocked);
        if (_observePause)
        {
            _observePause = false;
            return WithoutInputConfirmation(RemoteDesktopAccess.InputBlocked);
        }
        if (_denied)
        {
            var candidate = _deniedPoint is { } point ? windowAt(point) : foreground;
            if (candidate == _deniedWindow)
            {
                if (candidate == IntPtr.Zero || canReachWindow?.Invoke(candidate) == false)
                    return WithoutInputConfirmation(RemoteDesktopAccess.InputBlocked);
                if (!resume.ConsumeInputApproval())
                {
                    resume.SetInputConfirmationRequired(true);
                    return RemoteDesktopAccess.InputBlocked;
                }
            }
        }
        resume.ClearInputApproval();
        _denied = false;
        _deniedWindow = IntPtr.Zero;
        _deniedPoint = null;
        return WithoutInputConfirmation(RemoteDesktopAccess.Allowed);
    }
}
