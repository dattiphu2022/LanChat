using System.Runtime.InteropServices;
using System.Security.Principal;

namespace LanChat.WinForms.Forms;

internal static class DesktopIntegrity
{
    internal static bool CanControl()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return AllowsToken(identity.Token, allowLow: false);
        }
        catch (System.Security.SecurityException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    internal static bool CanReachWindow(IntPtr window)
    {
        if (window == IntPtr.Zero || GetWindowThreadProcessId(window, out var id) == 0 || id == 0) return false;
        var process = OpenProcess(0x1000, false, id); // Query limited information only.
        if (process == IntPtr.Zero) return false;
        try
        {
            if (!OpenProcessToken(process, 8, out var token)) return false;
            try { return AllowsToken(token, allowLow: true); }
            finally { CloseHandle(token); }
        }
        finally { CloseHandle(process); }
    }

    private static bool AllowsToken(IntPtr token, bool allowLow)
    {
        if (!ReadNumber(token, 20, out var elevated) || !ReadNumber(token, 26, out var uiAccess)) return false;
            GetTokenInformation(token, 25, IntPtr.Zero, 0, out var size);
            if (size < IntPtr.Size + sizeof(int) || size > 1024) return false;
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (!GetTokenInformation(token, 25, buffer, size, out _)) return false;
                var sid = Marshal.ReadIntPtr(buffer); // TOKEN_MANDATORY_LABEL.Label.Sid
                if (sid == IntPtr.Zero || !IsValidSid(sid)) return false;
                var count = Marshal.ReadByte(GetSidSubAuthorityCount(sid));
                if (count == 0) return false;
                var rid = Marshal.ReadInt32(GetSidSubAuthority(sid, (uint)(count - 1)));
                return AllowsIntegrity(elevated != 0, uiAccess != 0, rid, allowLow);
            }
            finally { Marshal.FreeHGlobal(buffer); }
    }

    internal static bool IsOrdinary(bool elevated, bool uiAccess, int integrityRid) =>
        AllowsIntegrity(elevated, uiAccess, integrityRid, allowLow: false);

    internal static bool AllowsIntegrity(bool elevated, bool uiAccess, int integrityRid, bool allowLow) =>
        !elevated && !uiAccess && integrityRid >= (allowLow ? 0x1000 : 0x2000) && integrityRid < 0x3000;

    private static bool ReadNumber(IntPtr token, int kind, out int value)
    {
        var item = Marshal.AllocHGlobal(sizeof(int));
        try
        {
            if (!GetTokenInformation(token, kind, item, sizeof(int), out var bytes) || bytes != sizeof(int)) { value = 0; return false; }
            value = Marshal.ReadInt32(item);
            return true;
        }
        finally { Marshal.FreeHGlobal(item); }
    }

    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, uint processId);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool GetTokenInformation(IntPtr token, int kind, IntPtr result, int size, out int needed);
    [DllImport("advapi32.dll")] private static extern bool IsValidSid(IntPtr sid);
    [DllImport("advapi32.dll")] private static extern IntPtr GetSidSubAuthorityCount(IntPtr sid);
    [DllImport("advapi32.dll")] private static extern IntPtr GetSidSubAuthority(IntPtr sid, uint index);
}
