using System.ComponentModel;
using System.Runtime.InteropServices;
using LanChat.Application;

namespace LanChat.WinForms.Forms;

/// <summary>GDI captures one explicitly approved physical display into a reusable top-down RGBX DIB.</summary>
internal sealed class GdiScreenSource : IRemoteScreenSource
{
    private const int SourceCopy = 0x00CC0020, CaptureLayered = 0x40000000, ColorOnColor = 3;
    // Include ordinary layered windows on the consented display. Desktop/indicator checks still gate each capture.
    internal const int CaptureRasterOperation = SourceCopy | CaptureLayered;
    private readonly Rectangle _source;
    private readonly string _device;
    private readonly int _width, _height;
    private readonly IntPtr _monitor;
    private readonly Func<bool>? _indicatorVisible;
    private IntPtr _memory, _bitmap, _oldBitmap, _pixels;

    internal static (int Width, int Height) Fit(Rectangle source)
    {
        if (source.Width <= 0 || source.Height <= 0) throw new ArgumentOutOfRangeException(nameof(source));
        var scale = Math.Min(1d, Math.Min(1920d / source.Width, 1080d / source.Height));
        return (Math.Max(1, (int)Math.Floor(source.Width * scale)), Math.Max(1, (int)Math.Floor(source.Height * scale)));
    }

    internal GdiScreenSource(Rectangle source, string device, int width, int height, Func<bool>? indicatorVisible = null)
    {
        _source = source; _device = device; _width = width; _height = height; _indicatorVisible = indicatorVisible;
        var middle = new POINT { X = source.Left + source.Width / 2, Y = source.Top + source.Height / 2 };
        _monitor = MonitorFromPoint(middle, 0);
        try
        {
            EnsureInputDesktop();
            EnsureDisplay();
            var desktop = GetDC(IntPtr.Zero);
            if (desktop == IntPtr.Zero) ThrowGdi();
            try { _memory = CreateCompatibleDC(desktop); }
            finally { ReleaseDC(IntPtr.Zero, desktop); }
            if (_memory == IntPtr.Zero) ThrowGdi();
            var info = new BITMAPINFO
            {
                Size = 40, Width = width, Height = -height, Planes = 1, BitCount = 32, Compression = 0,
                SizeImage = width * height * 4
            };
            _bitmap = CreateDIBSection(_memory, ref info, 0, out _pixels, IntPtr.Zero, 0);
            if (_bitmap == IntPtr.Zero || _pixels == IntPtr.Zero) ThrowGdi();
            _oldBitmap = SelectObject(_memory, _bitmap);
            if (_oldBitmap == IntPtr.Zero || _oldBitmap == new IntPtr(-1)) ThrowGdi();
            SetStretchBltMode(_memory, ColorOnColor);
        }
        catch { Dispose(); throw; }
    }

    public void Capture(byte[] target)
    {
        EnsureInputDesktop();
        EnsureDisplay();
        if (_indicatorVisible?.Invoke() == false) throw new IOException("Không còn nút dừng chia sẻ trên màn hình.");
        if (target.Length != _width * _height * 4) throw new ArgumentException("Invalid screen buffer.", nameof(target));
        var desktop = GetDC(IntPtr.Zero);
        if (desktop == IntPtr.Zero) ThrowGdi();
        try
        {
            var copied = _width == _source.Width && _height == _source.Height
                ? BitBlt(_memory, 0, 0, _width, _height, desktop, _source.X, _source.Y, CaptureRasterOperation)
                : StretchBlt(_memory, 0, 0, _width, _height, desktop, _source.X, _source.Y, _source.Width, _source.Height, CaptureRasterOperation);
            if (!copied || !GdiFlush()) ThrowGdi();
        }
        finally { ReleaseDC(IntPtr.Zero, desktop); }
        EnsureInputDesktop();
        EnsureDisplay();
        if (_indicatorVisible?.Invoke() == false) throw new IOException("Màn hình chia sẻ không còn báo trạng thái.");
        Marshal.Copy(_pixels, target, 0, target.Length);
    }

    internal static void EnsureInputDesktop()
    {
        if (!IsOrdinaryInputDesktop()) throw new RemoteDesktopUnavailableException();
    }

    internal static bool IsOrdinaryInputDesktop()
    {
        var desktop = OpenInputDesktop(0, false, 0x0001);
        if (desktop == IntPtr.Zero) return false;
        try
        {
            var name = new char[32];
            return GetUserObjectInformationW(desktop, 2, name, name.Length * 2, out _) &&
                string.Equals(new string(name).TrimEnd('\0'), "Default", StringComparison.OrdinalIgnoreCase);
        }
        finally { CloseDesktop(desktop); }
    }

    private void EnsureDisplay()
    {
        var info = new MONITORINFOEX { Size = Marshal.SizeOf(typeof(MONITORINFOEX)), Device = "" };
        if (_monitor == IntPtr.Zero || !GetMonitorInfoW(_monitor, ref info) ||
            !string.Equals(info.Device, _device, StringComparison.OrdinalIgnoreCase) ||
            Rectangle.FromLTRB(info.Monitor.Left, info.Monitor.Top, info.Monitor.Right, info.Monitor.Bottom) != _source)
            throw new IOException("Màn hình đã thay đổi. Cần xác nhận phiên mới.");
    }

    private static void ThrowGdi()
    {
        var error = Marshal.GetLastWin32Error();
        // Windows can switch desktops after the precheck but before the native copy finishes.
        throw CaptureFailure(IsOrdinaryInputDesktop(), error);
    }

    internal static IOException CaptureFailure(bool ordinaryDesktop, int error) => ordinaryDesktop
        ? new IOException("Windows không thể đọc màn hình đã chọn.", new Win32Exception(error))
        : new RemoteDesktopUnavailableException();

    public void Dispose()
    {
        if (_memory != IntPtr.Zero && _oldBitmap != IntPtr.Zero && _oldBitmap != new IntPtr(-1)) SelectObject(_memory, _oldBitmap);
        if (_bitmap != IntPtr.Zero) DeleteObject(_bitmap);
        if (_memory != IntPtr.Zero) DeleteDC(_memory);
        _memory = _bitmap = _oldBitmap = _pixels = IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential)] private struct POINT { internal int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct RECT { internal int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEX { internal int Size; internal RECT Monitor, Work; internal int Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] internal string Device; }
    [StructLayout(LayoutKind.Sequential)] private struct BITMAPINFO
    {
        internal int Size, Width, Height; internal ushort Planes, BitCount; internal int Compression, SizeImage, XPels, YPels, ClrUsed, ClrImportant, Color;
    }

    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr GetDC(IntPtr window);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr window, IntPtr dc);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(POINT point, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern bool GetMonitorInfoW(IntPtr monitor, ref MONITORINFOEX info);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] private static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern bool GetUserObjectInformationW(IntPtr handle, int index, [Out] char[] result, int length, out int actual);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr value);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern IntPtr SelectObject(IntPtr dc, IntPtr value);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFO info, uint usage, out IntPtr pixels, IntPtr section, uint offset);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern bool BitBlt(IntPtr dst, int x, int y, int width, int height, IntPtr src, int sx, int sy, int rop);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern bool StretchBlt(IntPtr dst, int x, int y, int width, int height, IntPtr src, int sx, int sy, int sw, int sh, int rop);
    [DllImport("gdi32.dll")] private static extern int SetStretchBltMode(IntPtr dc, int mode);
    [DllImport("gdi32.dll")] private static extern bool GdiFlush();
}
