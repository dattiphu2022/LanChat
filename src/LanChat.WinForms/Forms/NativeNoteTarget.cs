using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using LanChat.Application;

namespace LanChat.WinForms.Forms;

// First pilot target: a locally focused, ordinary Notepad edit control on the approved display.
// This uses only synchronous messages for that concrete control. No global input, activation,
// clipboard, application menu, program execution, hotkeys, modifier state or arbitrary HWND.
internal sealed class NativeNoteTarget : IRemoteInputTarget
{
    private const int GaRoot = 2, GwlStyle = -16, EditSecretOrReadOnly = 0x20 | 0x800;
    private const uint QueryAndSynchronize = 0x1000 | 0x100000;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _cancel = new();
    private readonly IntPtr _root, _edit;
    private readonly uint _pid, _tid;
    private readonly Rectangle _shared, _rootBounds, _editBounds;
    private readonly int _width, _height;
    private readonly string _class;
    private IntPtr _process;

    private NativeNoteTarget(IntPtr root, IntPtr edit, uint pid, uint tid, IntPtr process, Rectangle shared,
        Rectangle rootBounds, Rectangle editBounds, int width, int height, string editClass)
    {
        _root = root; _edit = edit; _pid = pid; _tid = tid; _process = process; _shared = shared;
        _rootBounds = rootBounds; _editBounds = editBounds; _width = width; _height = height; _class = editClass;
        Revoked = _cancel.Token;
    }

    public CancellationToken Revoked { get; }

    internal static NativeNoteTarget? Pick(Rectangle shared, int width, int height)
    {
        GdiScreenSource.EnsureInputDesktop();
        var root = GetForegroundWindow();
        if (root == IntPtr.Zero || GetAncestor(root, GaRoot) != root || !IsWindowVisible(root) || !IsWindowEnabled(root) || IsIconic(root)) return null;
        var thread = GetWindowThreadProcessId(root, out var pid);
        if (thread == 0 || pid == 0 || !ProcessIdToSessionId(pid, out var session)) return null;
        using var own = Process.GetCurrentProcess();
        if (session != (uint)own.SessionId || pid == (uint)own.Id || !MediumNonElevated(GetCurrentProcess())) return null;
        var gui = new GuiInfo { Size = Marshal.SizeOf(typeof(GuiInfo)) };
        if (!GetGUIThreadInfo(thread, ref gui) || gui.Active != root || gui.Focus == IntPtr.Zero || gui.Focus == root ||
            (gui.Flags & 30) != 0 || GetWindowThreadProcessId(gui.Focus, out var editPid) != thread || editPid != pid ||
            GetAncestor(gui.Focus, GaRoot) != root || !ReadBounds(root, out var rootBounds) ||
            !ReadBounds(gui.Focus, out var editBounds) || !shared.Contains(editBounds) || !rootBounds.Contains(editBounds))
            return null;
        var kind = ReadClass(gui.Focus);
        if (!IsAllowedEditClass(kind)) return null;
        var process = OpenProcess(QueryAndSynchronize, false, pid);
        if (process == IntPtr.Zero) return null;
        try
        {
            var path = new StringBuilder(1024);
            var size = path.Capacity;
            if (!QueryFullProcessImageNameW(process, 0, path, ref size) ||
                !IsInboxNotepad(path.ToString(), Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)) || !MediumNonElevated(process)) return null;
            var target = new NativeNoteTarget(root, gui.Focus, pid, thread, process, shared, rootBounds, editBounds, width, height, kind);
            process = IntPtr.Zero;
            if (target.IsEligible()) return target;
            target.Dispose();
            return null;
        }
        finally { if (process != IntPtr.Zero) CloseHandle(process); }
    }

    internal static bool IsAllowedEditClass(string kind) =>
        kind is "Edit" or "RichEditD2DPT" or "RichEditD2DPT2" or "RICHEDIT50W";

    internal static bool IsInboxNotepad(string image, string windows, string programFiles)
    {
        if (windows.Length != 0 && (string.Equals(image, Path.Combine(windows, "notepad.exe"), StringComparison.OrdinalIgnoreCase) ||
            string.Equals(image, Path.Combine(windows, "System32", "notepad.exe"), StringComparison.OrdinalIgnoreCase) ||
            string.Equals(image, Path.Combine(windows, "SysWOW64", "notepad.exe"), StringComparison.OrdinalIgnoreCase))) return true;
        if (programFiles.Length == 0) return false;
        var prefix = Path.Combine(programFiles, "WindowsApps") + @"\";
        if (!image.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        var parts = image.Substring(prefix.Length).Split('\\');
        return parts.Length == 3 && parts[0].StartsWith("Microsoft.WindowsNotepad_", StringComparison.OrdinalIgnoreCase) &&
            parts[0].EndsWith("_8wekyb3d8bbwe", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(parts[1], "Notepad", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(parts[2], "Notepad.exe", StringComparison.OrdinalIgnoreCase);
    }

    internal bool IsEligible()
    {
        lock (_gate)
        {
            try { GdiScreenSource.EnsureInputDesktop(); }
            catch (IOException) { return false; }
            return EligibleLocked();
        }
    }

    private bool EligibleLocked()
    {
        if (Revoked.IsCancellationRequested || _process == IntPtr.Zero || WaitForSingleObject(_process, 0) != 258 ||
            GetForegroundWindow() != _root || IsIconic(_root) || !IsWindowVisible(_root) || !IsWindowVisible(_edit) ||
            !IsWindowEnabled(_root) || !IsWindowEnabled(_edit) || GetAncestor(_edit, GaRoot) != _root ||
            GetWindowThreadProcessId(_root, out var rootPid) != _tid || rootPid != _pid ||
            GetWindowThreadProcessId(_edit, out var editPid) != _tid || editPid != _pid ||
            (GetWindowLongW(_edit, GwlStyle) & EditSecretOrReadOnly) != 0 || ReadClass(_edit) != _class ||
            !ReadBounds(_root, out var rootBounds) || rootBounds != _rootBounds ||
            !ReadBounds(_edit, out var editBounds) || editBounds != _editBounds) return false;
        var info = new GuiInfo { Size = Marshal.SizeOf(typeof(GuiInfo)) };
        return GetGUIThreadInfo(_tid, ref info) && info.Active == _root && info.Focus == _edit && (info.Flags & 30) == 0;
    }

    public Task<bool> DispatchAsync(RemoteInput input, CancellationToken grant)
    {
        lock (_gate)
        {
            if (grant.IsCancellationRequested || !input.Valid || !IsEligible()) return Task.FromResult(false);
            // A local modifier press wins; do not reinterpret text/clicks as OS or application shortcuts.
            if (ModifierHeld(0x10) || ModifierHeld(0x11) || ModifierHeld(0x12) || ModifierHeld(0x5b) || ModifierHeld(0x5c))
                return Task.FromResult(true);
            if (input.Kind is RemoteInputKind.Click or RemoteInputKind.Scroll)
            {
                if (input.X >= _width || input.Y >= _height) return Task.FromResult(false);
                var point = new Point32
                {
                    X = _shared.Left + input.X * _shared.Width / _width,
                    Y = _shared.Top + input.Y * _shared.Height / _height
                };
                if (!_editBounds.Contains(point.X, point.Y) || WindowFromPoint(point) != _edit)
                    return Task.FromResult(true); // Outside the selected edit control: never a menu or another surface.
                if (input.Kind == RemoteInputKind.Scroll)
                    return Task.FromResult(Send(0x020A, (input.Value * 120 & 0xffff) << 16, Pack(point), grant));
                if (!ScreenToClient(_edit, ref point)) return Task.FromResult(false);
                var xy = Pack(point);
                if (grant.IsCancellationRequested || !IsEligible()) return Task.FromResult(false);
                var down = Call(0x0201, 1, xy);
                // Complete only the same bounded gesture before local revoke can finish; never leave a held input.
                var up = Send(0x0202, 0, xy, CancellationToken.None);
                return Task.FromResult(down && up);
            }
            if (input.Kind is RemoteInputKind.Character or RemoteInputKind.Backspace or RemoteInputKind.Enter)
                return Task.FromResult(Send(0x0102, input.Kind == RemoteInputKind.Character ? input.Value :
                    input.Kind == RemoteInputKind.Backspace ? 8 : 13, 1, grant));
            var code = input.Kind switch
            {
                RemoteInputKind.Left => 0x25, RemoteInputKind.Up => 0x26,
                RemoteInputKind.Right => 0x27, RemoteInputKind.Down => 0x28,
                RemoteInputKind.Home => 0x24, RemoteInputKind.End => 0x23, RemoteInputKind.Delete => 0x2E,
                _ => 0
            };
            if (code == 0) return Task.FromResult(false);
            if (grant.IsCancellationRequested || !IsEligible()) return Task.FromResult(false);
            var first = Call(0x0100, code, 1);
            var last = Send(0x0101, code, unchecked((int)0xc0000001), CancellationToken.None);
            return Task.FromResult(first && last);
        }
    }

    internal void Stop()
    {
        lock (_gate) { if (_process != IntPtr.Zero) _cancel.Cancel(); }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_process == IntPtr.Zero) return;
            _cancel.Cancel();
            CloseHandle(_process);
            _process = IntPtr.Zero;
            _cancel.Dispose();
        }
    }

    private bool Send(uint message, int parameter, int data, CancellationToken token) =>
        !token.IsCancellationRequested && IsEligible() && Call(message, parameter, data);

    private bool Call(uint message, int parameter, int data) => SendMessageTimeoutW(_edit, message, new IntPtr(parameter), new IntPtr(data), 0x23, 60, out _) != IntPtr.Zero;

    private static bool ModifierHeld(int key) => GetAsyncKeyState(key) < 0;
    private static int Pack(Point32 point) => ((point.Y & 0xffff) << 16) | (point.X & 0xffff);
    private static string ReadClass(IntPtr value)
    {
        var text = new StringBuilder(64);
        return GetClassNameW(value, text, text.Capacity) == 0 ? "" : text.ToString();
    }

    private static bool ReadBounds(IntPtr value, out Rectangle bounds)
    {
        bounds = Rectangle.Empty;
        if (!GetWindowRect(value, out var r)) return false;
        bounds = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
        return bounds.Width > 0 && bounds.Height > 0;
    }

    private static bool MediumNonElevated(IntPtr process)
    {
        if (!OpenProcessToken(process, 8, out var token)) return false;
        var data = Marshal.AllocHGlobal(256);
        try
        {
            if (!GetTokenInformation(token, 20, data, 256, out _) || Marshal.ReadInt32(data) != 0 ||
                !GetTokenInformation(token, 25, data, 256, out _)) return false;
            var sid = Marshal.ReadIntPtr(data);
            if (sid == IntPtr.Zero) return false;
            var subAuthorities = GetSidSubAuthorityCount(sid);
            if (subAuthorities == IntPtr.Zero) return false;
            var count = Marshal.ReadByte(subAuthorities);
            if (count == 0) return false;
            var rid = GetSidSubAuthority(sid, (uint)count - 1);
            return rid != IntPtr.Zero && Marshal.ReadInt32(rid) == 0x2000;
        }
        finally { Marshal.FreeHGlobal(data); CloseHandle(token); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect32 { internal int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Point32 { internal int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct GuiInfo
    {
        internal int Size, Flags;
        internal IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        internal Rect32 CaretRect;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, int flags);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out Rect32 bounds);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref GuiInfo info);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern int GetWindowLongW(IntPtr window, int index);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern int GetClassNameW(IntPtr window, StringBuilder name, int capacity);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point32 point);
    [DllImport("user32.dll")] private static extern bool ScreenToClient(IntPtr window, ref Point32 point);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern IntPtr SendMessageTimeoutW(IntPtr window, uint message, IntPtr wp, IntPtr lp, uint flags, uint time, out IntPtr result);
    [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(uint access, bool inherit, uint id);
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] private static extern bool ProcessIdToSessionId(uint process, out uint session);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool QueryFullProcessImageNameW(IntPtr process, int flags, StringBuilder name, ref int length);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(IntPtr handle, int milliseconds);
    [DllImport("advapi32.dll")] private static extern bool OpenProcessToken(IntPtr process, int access, out IntPtr token);
    [DllImport("advapi32.dll")] private static extern bool GetTokenInformation(IntPtr token, int info, IntPtr data, int size, out int returnLength);
    [DllImport("advapi32.dll")] private static extern IntPtr GetSidSubAuthorityCount(IntPtr sid);
    [DllImport("advapi32.dll")] private static extern IntPtr GetSidSubAuthority(IntPtr sid, uint index);
}
