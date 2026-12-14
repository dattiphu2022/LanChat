using System.Runtime.InteropServices;
using LanChat.Application;

namespace LanChat.WinForms.Forms;

/// <summary>Foreground-only SendInput on the ordinary Windows desktop, scoped to the approved display.</summary>
internal sealed class InteractiveDesktopTarget : IRemoteDesktopInputTarget
{
    private readonly object _gate = new();
    private static readonly object DeferredGate = new();
    private static DeferredRelease? _deferred;
    private readonly Rectangle _screen;
    private readonly string _device;
    private readonly int _width, _height;
    private readonly CancellationToken _stop;
    private readonly Func<bool> _indicatorVisible;
    private readonly DesktopPauseGuard _pause;
    private bool _releasePending;
    private IntPtr _shellPointerRoot;
    private readonly CancellationTokenSource _revoked = new();
    private readonly CancellationTokenRegistration _abort;
    private readonly HashSet<int> _keys = [];
    private readonly HashSet<int> _buttons = [];
    private readonly IntPtr _monitor;
    private bool _disposed;
    internal static int NativeInputSize => Marshal.SizeOf(typeof(INPUT));
    public CancellationToken Revoked { get; }

    internal InteractiveDesktopTarget(Rectangle screen, string device, int width, int height, CancellationToken stop,
        Func<bool> indicatorVisible, DesktopResumeGate resume)
    {
        _screen = screen; _device = device; _width = width; _height = height; _stop = stop; _indicatorVisible = indicatorVisible;
        _pause = new DesktopPauseGuard(resume);
        Revoked = _revoked.Token;
        _monitor = MonitorFromPoint(new POINT { X = screen.Left + screen.Width / 2, Y = screen.Top + screen.Height / 2 }, 0);
        stop.ThrowIfCancellationRequested();
        if (!DesktopIntegrity.CanControl()) throw new IOException("LanChat phải chạy bằng quyền người dùng thường.");
        if (_monitor == IntPtr.Zero || !StillSameScreen()) throw new IOException("Màn hình được duyệt đã thay đổi.");
        lock (DeferredGate)
        {
            TryReleaseDeferred();
            if (_deferred is not null)
                throw new IOException("H\u00E3y \u0111\u01B0a ti\u00EAu \u0111i\u1EC3m v\u1EC1 m\u00E0n h\u00ECnh \u0111\u00E3 chia s\u1EBB \u0111\u1EC3 nh\u1EA3 chu\u1ED9t/ph\u00EDm c\u1EE7a phi\u00EAn tr\u01B0\u1EDBc, r\u1ED3i th\u1EED l\u1EA1i.");
        }
        _abort = stop.Register(Revoke);
    }

    public RemoteDesktopAccess Probe()
    {
        lock (_gate) return ProbeLocked();
    }

    private RemoteDesktopAccess ProbeLocked()
    {
        if (_disposed || _stop.IsCancellationRequested || _revoked.IsCancellationRequested || !StillSameScreen())
            return RemoteDesktopAccess.Revoked;
        var ordinary = GdiScreenSource.IsOrdinaryInputDesktop();
        var foreground = ordinary ? GetForegroundWindow() : IntPtr.Zero;
        var normalCapture = ordinary && SafeMouseCapture(_screen);
        // Closing the last ordinary app can leave no foreground thread. Permit only a verified shell
        // pointer activation, without treating missing focus as authorization for another window.
        var shellPointerRoot = ordinary && (foreground == IntPtr.Zero || !normalCapture)
            ? VerifiedShellPointerRoot(foreground) : IntPtr.Zero;
        if (_shellPointerRoot != shellPointerRoot) _pause.ObserveInputPause(); // new frame/grant before switching modes
        _shellPointerRoot = shellPointerRoot;
        var ready = _pause.Evaluate(true, true, ordinary, ordinary && _indicatorVisible(), foreground,
            normalCapture || shellPointerRoot != IntPtr.Zero, WindowAt, DesktopIntegrity.CanReachWindow,
            verifiedShellPointer: shellPointerRoot != IntPtr.Zero);
        if (ready != RemoteDesktopAccess.Allowed)
        {
            _releasePending |= _keys.Count != 0 || _buttons.Count != 0;
            return ready;
        }
        if (_releasePending && !ReleaseIfPermitted(_screen, _keys, _buttons))
        {
            if (GdiScreenSource.IsOrdinaryInputDesktop()) return RemoteDesktopAccess.InputBlocked;
            _pause.ScreenBlocked();
            return RemoteDesktopAccess.ScreenBlocked;
        }
        _releasePending = false;
        return RemoteDesktopAccess.Allowed;
    }

    public void OnScreenBlocked()
    {
        lock (_gate)
        {
            _pause.ScreenBlocked();
            _releasePending = true;
        }
    }

    public void OnChannelPaused()
    {
        lock (_gate)
        {
            _releasePending = true;
            if (!_disposed && !_stop.IsCancellationRequested) ProbeLocked();
        }
    }

    public Task<bool> DispatchAsync(RemoteInput input, CancellationToken grant)
    {
        lock (_gate)
        {
            if (grant.IsCancellationRequested || !input.Valid || !input.Desktop || !_pause.AllowDispatch(ProbeLocked()))
                return Task.FromResult(false);
            return Task.FromResult(Dispatch(input, grant));
        }
    }

    // Client coordinates avoid invisible resize borders and define where the focused control is usable.
    private static bool WindowClientOnDisplay(Rectangle screen, IntPtr window)
    {
        if (window == IntPtr.Zero || !IsWindowVisible(window) || !GetClientRect(window, out var bounds)) return false;
        var left = new POINT { X = bounds.Left, Y = bounds.Top };
        var right = new POINT { X = bounds.Right, Y = bounds.Bottom };
        return ClientToScreen(window, ref left) && ClientToScreen(window, ref right) &&
            FocusOnDisplay(screen, Rectangle.FromLTRB(left.X, left.Y, right.X, right.Y));
    }

    internal static bool FocusOnDisplay(Rectangle shared, Rectangle focus) =>
        focus.Width > 0 && focus.Height > 0 && shared.Contains(focus);

    private static IntPtr Root(IntPtr window) => window == IntPtr.Zero ? IntPtr.Zero : GetAncestor(window, 2);

    private static bool KeyboardDestination(Rectangle screen, out IntPtr focus)
    {
        var foreground = GetForegroundWindow();
        var info = new GUITHREADINFO { Size = Marshal.SizeOf(typeof(GUITHREADINFO)) };
        focus = IntPtr.Zero;
        if (foreground == IntPtr.Zero || !GetGUIThreadInfo(0, ref info)) return false;
        focus = info.Focus;
        var root = Root(focus);
        return root != IntPtr.Zero && root == Root(foreground) &&
            DesktopIntegrity.CanReachWindow(foreground) && DesktopIntegrity.CanReachWindow(focus) &&
            WindowClientOnDisplay(screen, focus) && foreground == GetForegroundWindow();
    }

    internal static bool WheelDestination(bool focusWithinDisplay, bool sameRoot, bool rootWithinDisplay) =>
        focusWithinDisplay && sameRoot && rootWithinDisplay;

    internal static bool AcceptsPointer(Rectangle shared, Point point, bool normalTarget) =>
        normalTarget && shared.Contains(point);

    private static IntPtr WindowAt(Point point)
    {
        var target = WindowFromPoint(new POINT { X = point.X, Y = point.Y });
        return target == IntPtr.Zero || target == GetDesktopWindow() ? GetShellWindow() : target;
    }

    // Use the actual hit-test result for shell-only input, including an unknown result of zero.
    private static IntPtr ShellWindowAt(Point point) => WindowFromPoint(new POINT { X = point.X, Y = point.Y });

    // Read-only checks of the ordinary Windows shell. No focus changes, elevation or desktop switching.
    private static IntPtr VerifiedShellPointerRoot(IntPtr foreground)
    {
        if (!GdiScreenSource.IsOrdinaryInputDesktop() || !DesktopIntegrity.CanControl()) return IntPtr.Zero;
        var shell = GetShellWindow();
        var root = Root(shell);
        if (root == IntPtr.Zero || !IsWindowVisible(root) ||
            (foreground != IntPtr.Zero && Root(foreground) != root) ||
            !DesktopIntegrity.CanReachWindow(shell) || !DesktopIntegrity.CanReachWindow(root)) return IntPtr.Zero;
        var global = new GUITHREADINFO { Size = Marshal.SizeOf(typeof(GUITHREADINFO)) };
        var hasGlobal = GetGUIThreadInfo(0, ref global);
        if ((!hasGlobal && foreground != IntPtr.Zero) || (hasGlobal && (global.Capture != IntPtr.Zero ||
                global.MenuOwner != IntPtr.Zero || global.MoveSize != IntPtr.Zero))) return IntPtr.Zero;
        var thread = GetWindowThreadProcessId(shell, out _);
        var shellInfo = new GUITHREADINFO { Size = Marshal.SizeOf(typeof(GUITHREADINFO)) };
        if (thread == 0 || !GetGUIThreadInfo(thread, ref shellInfo) || shellInfo.Capture != IntPtr.Zero ||
            shellInfo.MenuOwner != IntPtr.Zero || shellInfo.MoveSize != IntPtr.Zero ||
            GetForegroundWindow() != foreground || GetShellWindow() != shell ||
            !GdiScreenSource.IsOrdinaryInputDesktop()) return IntPtr.Zero;
        return root;
    }

    internal static bool ShellPointerWindowMatches(IntPtr shellRoot, IntPtr targetRoot, bool targetReachable) =>
        shellRoot != IntPtr.Zero && shellRoot == targetRoot && targetReachable;

    internal static bool ShellPointerInputAllowed(RemoteInputKind kind, int value) =>
        kind == RemoteInputKind.PointerMove || (kind is RemoteInputKind.ButtonDown or RemoteInputKind.ButtonUp && value == 1);

    private bool StillSameScreen() =>
        Screen.AllScreens.Any(s => s.Bounds == _screen && string.Equals(s.DeviceName, _device, StringComparison.OrdinalIgnoreCase));

    private bool Dispatch(RemoteInput input, CancellationToken grant)
    {
        if (input.Kind == RemoteInputKind.ReleaseAll)
        {
            _releasePending = true;
            return _pause.AllowDispatch(ProbeLocked());
        }
        // Release only where the cursor actually is via the checked neutral cleanup path;
        // never move it to the submitted button-up coordinates while the button is held.
        if (_shellPointerRoot != IntPtr.Zero && input.Kind == RemoteInputKind.ButtonUp)
            return DiscardShellInput(input);
        if (_shellPointerRoot != IntPtr.Zero &&
            (!ShellPointerInputAllowed(input.Kind, input.Value) ||
                (input.Kind == RemoteInputKind.PointerMove && _buttons.Count != 0)))
            return DiscardShellInput(input); // No keys, wheels, other buttons or drag during activation.
        if (input.Kind is RemoteInputKind.KeyDown or RemoteInputKind.KeyUp)
        {
            if (input.Kind == RemoteInputKind.KeyUp && !_keys.Contains(input.Value)) return true;
            var up = input.Kind == RemoteInputKind.KeyUp;
            if (!KeyboardDestination(_screen, out var focus))
            {
                // A pressed key must never be silently forgotten when local focus moves.
                if (_keys.Count != 0) { _releasePending = true; _pause.ObserveInputPause(); return false; }
                return true; // Leave pointer input available so the viewer can select a window in scope.
            }
            if (!up && _keys.Count >= 16 && !_keys.Contains(input.Value)) return false;
            if (!Send(grant, Key(input.Value, up))) return TemporarilyDenied(focus);
            if (up) _keys.Remove(input.Value); else _keys.Add(input.Value);
            return true;
        }

        if (input.X >= _width || input.Y >= _height) return false;
        var x = _screen.Left + Scale(input.X, _width, _screen.Width);
        var y = _screen.Top + Scale(input.Y, _height, _screen.Height);
        var virtualBounds = SystemInformation.VirtualScreen;
        if (!virtualBounds.Contains(x, y)) return false;
        var point = new Point(x, y);
        var target = _shellPointerRoot != IntPtr.Zero ? ShellWindowAt(point) : WindowAt(point);
        // A hit outside the verified shell never receives input and is not a denied shell target.
        // If it is a release for our own held button, schedule a checked neutral release instead.
        if (_shellPointerRoot != IntPtr.Zero && (target == IntPtr.Zero || Root(target) != _shellPointerRoot))
            return DiscardShellInput(input);
        var targetReachable = DesktopIntegrity.CanReachWindow(target);
        if (!AcceptsPointer(_screen, point, targetReachable)) return TemporarilyDenied(target, point);
        if (_shellPointerRoot != IntPtr.Zero)
        {
            // In a shell-only state, do not inject into another window, even an ordinary application.
            if (!ShellPointerWindowMatches(_shellPointerRoot, Root(target), targetReachable)) return DiscardShellInput(input);
            if (VerifiedShellPointerRoot(GetForegroundWindow()) != _shellPointerRoot || ShellWindowAt(point) != target ||
                !DesktopIntegrity.CanReachWindow(target))
            { _pause.ObserveInputPause(); _releasePending = true; return false; }
        }
        else if (!SafeMouseCapture(_screen)) { _pause.ObserveInputPause(); _releasePending = true; return false; }
        var move = Move(point, virtualBounds);
        if (input.Kind == RemoteInputKind.PointerMove)
            return Send(grant, move) || TemporarilyDenied(target, point);
        if (input.Kind is RemoteInputKind.VerticalWheel or RemoteInputKind.HorizontalWheel)
        {
            // Depending on Windows settings, wheel input can be delivered to focus or hover.
            var targetRoot = Root(target);
            if (!WheelDestination(KeyboardDestination(_screen, out var focus),
                    targetRoot != IntPtr.Zero && targetRoot == Root(focus), WindowClientOnDisplay(_screen, targetRoot))) return true;
            return Send(grant, move, Mouse(input.Kind == RemoteInputKind.VerticalWheel ? 0x0800u : 0x1000u, unchecked((uint)input.Value))) ||
                TemporarilyDenied(target, point);
        }

        var button = input.Value;
        var released = input.Kind == RemoteInputKind.ButtonUp;
        if (released ? !_buttons.Contains(button) : _buttons.Contains(button)) return true;
        if (!Send(grant, move, Button(button, released))) return TemporarilyDenied(target, point);
        if (released) _buttons.Remove(button); else _buttons.Add(button);
        return true;
    }

    internal static bool ShellReleaseNeedsCleanup(RemoteInputKind kind, bool buttonHeld) =>
        kind == RemoteInputKind.ButtonUp && buttonHeld;

    private bool DiscardShellInput(RemoteInput input)
    {
        if (!ShellReleaseNeedsCleanup(input.Kind, _buttons.Contains(input.Value))) return true;
        // Do not pretend a held button was released on a different/unknown window; stop this batch
        // and let the unchanged neutral-release path verify a safe target before releasing it.
        _releasePending = true;
        _pause.ObserveInputPause();
        return false;
    }

    private bool Send(CancellationToken grant, params INPUT[] values)
    {
        return GdiScreenSource.IsOrdinaryInputDesktop() && !grant.IsCancellationRequested &&
            !_stop.IsCancellationRequested && _indicatorVisible() &&
            SendInput((uint)values.Length, values, NativeInputSize) == (uint)values.Length;
    }

    private bool TemporarilyDenied(IntPtr window, Point? point = null)
    {
        _releasePending = true;
        if (!GdiScreenSource.IsOrdinaryInputDesktop()) _pause.ScreenBlocked();
        else _pause.Denied(window, point);
        return false;
    }

    private static bool ReleaseIfPermitted(Rectangle screen, HashSet<int> heldKeys, HashSet<int> heldButtons)
    {
        if (heldKeys.Count == 0 && heldButtons.Count == 0) return true;
        if (!GdiScreenSource.IsOrdinaryInputDesktop() || !DesktopIntegrity.CanControl()) return false;
        var safeKeys = heldKeys.Count != 0 && KeyboardDestination(screen, out _);
        var keys = safeKeys ? heldKeys.Reverse().ToArray() : Array.Empty<int>();
        var safeCursor = false;
        if (heldButtons.Count != 0 && GetCursorPos(out var pointer))
        {
            var point = new Point(pointer.X, pointer.Y);
            var target = WindowAt(point);
            var reachable = DesktopIntegrity.CanReachWindow(target);
            if (AcceptsPointer(screen, point, reachable))
            {
                var normalCapture = SafeMouseCapture(screen);
                var shellTarget = ShellWindowAt(point);
                var shellCapture = !normalCapture && shellTarget != IntPtr.Zero && shellTarget == target &&
                    ShellPointerWindowMatches(VerifiedShellPointerRoot(GetForegroundWindow()), Root(shellTarget), reachable);
                // Only neutralize buttons already injected by this session. Never turn a failed shell hit test into a target.
                safeCursor = (normalCapture && WindowAt(point) == target || shellCapture && ShellWindowAt(point) == shellTarget) &&
                    DesktopIntegrity.CanReachWindow(target);
            }
        }
        var buttons = safeCursor ? heldButtons.ToArray() : Array.Empty<int>();
        var ups = keys.Select(scan => Key(scan, true)).Concat(buttons.Select(button => Button(button, true))).ToArray();
        if (ups.Length == 0 || !GdiScreenSource.IsOrdinaryInputDesktop()) return false;
        var released = (int)SendInput((uint)ups.Length, ups, NativeInputSize);
        RecordReleased(heldKeys, heldButtons, keys, buttons, released);
        return heldKeys.Count == 0 && heldButtons.Count == 0;
    }

    internal static void RecordReleased(HashSet<int> heldKeys, HashSet<int> heldButtons, int[] keys, int[] buttons, int released)
    {
        for (var i = 0; i < Math.Min(released, keys.Length + buttons.Length); i++)
        {
            if (i < keys.Length) heldKeys.Remove(keys[i]); else heldButtons.Remove(buttons[i - keys.Length]);
        }
    }

    private static bool SafeMouseCapture(Rectangle screen)
    {
        var info = new GUITHREADINFO { Size = Marshal.SizeOf(typeof(GUITHREADINFO)) };
        return GetGUIThreadInfo(0, ref info) && (info.Capture == IntPtr.Zero ||
            (WindowClientOnDisplay(screen, info.Capture) && DesktopIntegrity.CanReachWindow(info.Capture)));
    }

    private sealed record DeferredRelease(Rectangle Screen, string Device, IntPtr Monitor, HashSet<int> Keys, HashSet<int> Buttons);

    private static void TryReleaseDeferred()
    {
        if (_deferred is not { } pending) return;
        // Do not act on a different or rearranged display. Only local neutral key/button-up events are retained.
        var monitor = MonitorFromPoint(new POINT { X = pending.Screen.Left + pending.Screen.Width / 2,
            Y = pending.Screen.Top + pending.Screen.Height / 2 }, 0);
        if (monitor == pending.Monitor && Screen.AllScreens.Any(s => s.Bounds == pending.Screen &&
            string.Equals(s.DeviceName, pending.Device, StringComparison.OrdinalIgnoreCase)) &&
            ReleaseIfPermitted(pending.Screen, pending.Keys, pending.Buttons)) _deferred = null;
    }

    private void DeferRelease()
    {
        var pending = new DeferredRelease(_screen, _device, _monitor, new HashSet<int>(_keys), new HashSet<int>(_buttons));
        lock (DeferredGate) _deferred ??= pending;
        // The detached cleanup has no grant, connection, down events or screen capture.
        _ = Task.Run(async () =>
        {
            for (var i = 0; i < 25; i++)
            {
                lock (DeferredGate)
                {
                    if (!ReferenceEquals(_deferred, pending)) return;
                    TryReleaseDeferred();
                    if (_deferred is null) return;
                }
                await Task.Delay(200).ConfigureAwait(false);
            }
            // If still blocked, keep the exact neutral state for the next local start attempt.
        });
    }

    private void Revoke()
    {
        // Synchronize with any in-flight native dispatch, then release only keys/buttons we pressed.
        lock (_gate)
        {
            if (_disposed || _revoked.IsCancellationRequested) return;
            _revoked.Cancel();
            if (!ReleaseIfPermitted(_screen, _keys, _buttons)) DeferRelease();
            _keys.Clear();
            _buttons.Clear();
        }
    }

    public void Dispose()
    {
        Revoke();
        _abort.Dispose();
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _revoked.Dispose();
        }
    }

    private static int Scale(int coordinate, int source, int destination) =>
        source <= 1 ? 0 : (int)((long)coordinate * (destination - 1) / (source - 1));

    internal static Point Absolute(Point screen, Rectangle virtualScreen) => new(
        Normalize(screen.X, virtualScreen.Left, virtualScreen.Width), Normalize(screen.Y, virtualScreen.Top, virtualScreen.Height));
    private static int Normalize(int point, int start, int length) =>
        length <= 1 ? 0 : (int)Math.Min(65535, Math.Max(0L, ((long)point - start) * 65535 / (length - 1)));

    private static INPUT Move(Point screen, Rectangle virtualScreen)
    {
        var p = Absolute(screen, virtualScreen);
        var value = Mouse(0x0001 | 0x4000 | 0x8000, 0);
        value.Data.Mouse.X = p.X; value.Data.Mouse.Y = p.Y;
        return value;
    }

    private static INPUT Button(int button, bool release) => button switch
    {
        1 => Mouse(release ? 0x0004u : 0x0002u, 0),
        2 => Mouse(release ? 0x0010u : 0x0008u, 0),
        3 => Mouse(release ? 0x0040u : 0x0020u, 0),
        4 => Mouse(release ? 0x0100u : 0x0080u, 1),
        5 => Mouse(release ? 0x0100u : 0x0080u, 2),
        _ => throw new ArgumentOutOfRangeException(nameof(button))
    };

    private static INPUT Mouse(uint flags, uint data) => new() { Type = 0,
        Data = new UNION { Mouse = new MOUSE { Data = data, Flags = flags } } };
    private static INPUT Key(int scan, bool up) => new() { Type = 1,
        Data = new UNION { Key = new KEY { Scan = (ushort)(scan & 255), Flags = 0x0008u | (up ? 2u : 0u) | ((scan & 256) != 0 ? 1u : 0u) } } };

    [StructLayout(LayoutKind.Sequential)] private struct POINT { internal int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct RECT { internal int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct GUITHREADINFO
    {
        internal int Size;
        internal uint Flags;
        internal IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        internal RECT CaretBounds;
    }
    [StructLayout(LayoutKind.Sequential)] private struct INPUT { internal uint Type; internal UNION Data; }
    [StructLayout(LayoutKind.Explicit)] private struct UNION
    {
        [FieldOffset(0)] internal MOUSE Mouse;
        [FieldOffset(0)] internal KEY Key;
    }
    [StructLayout(LayoutKind.Sequential)] private struct MOUSE { internal int X, Y; internal uint Data, Flags, Time; internal UIntPtr Extra; }
    [StructLayout(LayoutKind.Sequential)] private struct KEY { internal ushort Virtual, Scan; internal uint Flags, Time; internal UIntPtr Extra; }
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, [In] INPUT[] inputs, int size);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(POINT point);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT point);
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref GUITHREADINFO info);
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr hwnd, out RECT bounds);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr hwnd, ref POINT point);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr GetDesktopWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(POINT point, uint flags);
}
