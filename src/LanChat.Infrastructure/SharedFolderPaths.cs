using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace LanChat.Infrastructure;

// Every ancestor stays open without delete sharing until the final handle has been checked.
internal static class SharedFolderPaths
{
    private const uint ReadAttributes = 0x80, ReadData = 0x80000000, WriteData = 0x40000000, DeleteAccess = 0x10000;
    private const uint WriteAttributes = 0x100, ReadOnly = (uint)FileAttributes.ReadOnly;
    private const uint OpenExisting = 3, CreateNew = 1, NoFollow = 0x00200000, BackupSemantics = 0x02000000, Overlapped = 0x40000000;
    private const uint ShareRead = 1, ShareWrite = 2;

    internal static string LocalPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length < 3 || !IsDriveLetter(path[0]) || path[1] != ':' ||
            path[2] is not ('\\' or '/') || path.IndexOf(':', 2) >= 0)
            throw new InvalidDataException("Chỉ hỗ trợ thư mục trên ổ đĩa cục bộ.");
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full)!;
        if (new DriveInfo(root).DriveType is not (DriveType.Fixed or DriveType.Removable))
            throw new InvalidDataException("Chỉ hỗ trợ thư mục trên ổ đĩa cục bộ.");
        return full.Length == root.Length ? root : full.TrimEnd('\\');
    }

    private static bool IsDriveLetter(char c) => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z';

    internal static bool Within(string path, string parent) => path.Equals(parent, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(parent.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    internal static string Child(string root, string relative)
    {
        PeerFileTransferService.ValidateRelativePath(relative);
        var resolved = Path.GetFullPath(Path.Combine(root, relative.Replace('/', '\\')));
        if (!Within(resolved, root) || resolved.Equals(root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Đường dẫn thư mục chia sẻ không hợp lệ.");
        return resolved;
    }

    internal sealed class DirectoryLease : IDisposable
    {
        private readonly List<SafeFileHandle> _handles;
        internal string Identity { get; }
        internal DirectoryLease(List<SafeFileHandle> handles, string identity) { _handles = handles; Identity = identity; }
        public void Dispose()
        {
            for (var i = _handles.Count - 1; i >= 0; i--) _handles[i].Dispose();
        }
    }

    internal static DirectoryLease OpenDirectory(string path, bool create = false, string? identity = null)
    {
        var full = LocalPath(path);
        var root = Path.GetPathRoot(full)!;
        if (create && full == root) throw new InvalidDataException("Đường dẫn cache không hợp lệ.");
        var handles = new List<SafeFileHandle>();
        try
        {
            var current = root;
            var info = Hold(current);
            foreach (var segment in full.Substring(root.Length).Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, segment);
                if (create && !Directory.Exists(current)) Directory.CreateDirectory(current);
                info = Hold(current);
            }
            var actual = Identity(info);
            if (identity is not null && actual != identity) throw new IOException("Thư mục nguồn đã được thay thế.");
            return new(handles, actual);
        }
        catch
        {
            foreach (var handle in handles) handle.Dispose();
            throw;
        }

        FileInformation Hold(string current)
        {
            var handle = OpenChecked(current, directory: true, ReadAttributes, ShareRead | ShareWrite, OpenExisting, out var info);
            handles.Add(handle);
            return info;
        }
    }

    internal sealed class FileLease : IDisposable
    {
        private readonly DirectoryLease _parent;
        internal FileStream Stream { get; }
        internal string Stamp { get; }
        internal FileLease(DirectoryLease parent, FileStream stream, string stamp) { _parent = parent; Stream = stream; Stamp = stamp; }
        public void Dispose() { try { Stream.Dispose(); } finally { _parent.Dispose(); } }
    }

    internal static FileLease Read(string path)
    {
        var parent = OpenDirectory(Path.GetDirectoryName(path)!);
        SafeFileHandle? handle = null;
        try
        {
            handle = OpenChecked(path, directory: false, ReadData | ReadAttributes, ShareRead, OpenExisting, out var info, asynchronous: true);
            var stream = new FileStream(handle, FileAccess.Read, 65536, isAsync: true);
            handle = null;
            return new(parent, stream, $"{Identity(info)}/{info.WriteHigh:X8}{info.WriteLow:X8}/{info.SizeHigh:X8}{info.SizeLow:X8}");
        }
        catch { handle?.Dispose(); parent.Dispose(); throw; }
    }

    // The verified directory tree is private staging storage and every file must be new.
    internal static FileLease CreateFile(string path)
    {
        var parent = OpenDirectory(Path.GetDirectoryName(path)!);
        SafeFileHandle? handle = null;
        try
        {
            handle = OpenChecked(path, directory: false, WriteData | ReadAttributes, 0, CreateNew, out _, asynchronous: true);
            return new(parent, new FileStream(handle, FileAccess.Write, 65536, isAsync: true), "");
        }
        catch { handle?.Dispose(); parent.Dispose(); throw; }
    }

    // Only for a file in the private staging generation which was created by this operation.
    // Retain ancestor leases, no-follow and hard-link checks during deletion.
    internal static bool TryDeleteFile(string path)
    {
        try
        {
            using var parent = OpenDirectory(Path.GetDirectoryName(path)!);
            DeleteEntry(path, directory: false);
            return true;
        }
        catch (DirectoryNotFoundException) { return true; }
        catch (FileNotFoundException) { return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException) { return false; }
    }

    internal static bool TryDeleteTree(string path)
    {
        try
        {
            using var parent = OpenDirectory(Path.GetDirectoryName(path)!);
            DeleteEntry(path, directory: true);
            return true;
        }
        catch (DirectoryNotFoundException) { return true; }
        catch (FileNotFoundException) { return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException) { return false; }
    }

    internal static void MarkReadOnly(string path, bool directory)
    {
        using var parent = OpenDirectory(Path.GetDirectoryName(path)!);
        using var handle = OpenChecked(path, directory, ReadAttributes | WriteAttributes, ShareRead | ShareWrite, OpenExisting, out var info);
        if ((info.Attributes & ReadOnly) == 0) SetAttributes(handle, info.Attributes | ReadOnly);
    }

    private static void DeleteEntry(string path, bool directory)
    {
        using var handle = OpenChecked(path, directory, ReadAttributes | WriteAttributes | DeleteAccess, ShareRead | ShareWrite, OpenExisting, out var info);
        if (directory)
            foreach (var entry in new DirectoryInfo(path).EnumerateFileSystemInfos())
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Cache chứa liên kết hệ thống.");
                try { DeleteEntry(entry.FullName, entry is DirectoryInfo); }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
            }

        var disposition = new FileDisposition { Delete = true };
        var readOnly = (info.Attributes & ReadOnly) != 0;
        if (readOnly) SetAttributes(handle, info.Attributes & ~ReadOnly);
        if (SetFileInformationByHandle(handle, 4, ref disposition, 1)) return;
        var error = Marshal.GetLastWin32Error();
        if (readOnly) SetAttributes(handle, info.Attributes);
        throw FileError(error);
    }

    private static void SetAttributes(SafeFileHandle handle, uint value)
    {
        // Zero timestamps in FILE_BASIC_INFO preserve the original timestamps.
        var info = new BasicInformation { Attributes = value == 0 ? (uint)FileAttributes.Normal : value };
        if (!SetFileInformationByHandle(handle, 0, ref info, (uint)Marshal.SizeOf<BasicInformation>()))
            throw FileError(Marshal.GetLastWin32Error());
    }

    private static SafeFileHandle OpenChecked(string path, bool directory, uint access, uint sharing, uint creation,
        out FileInformation info, bool asynchronous = false)
    {
        var handle = OpenNative(path, access, sharing, IntPtr.Zero, creation, NoFollow | BackupSemantics | (asynchronous ? Overlapped : 0), IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw FileError(error);
        }
        try
        {
            if (!GetFileInformationByHandle(handle, out info)) throw FileError(Marshal.GetLastWin32Error());
            if ((info.Attributes & (uint)FileAttributes.ReparsePoint) != 0 ||
                ((info.Attributes & (uint)FileAttributes.Directory) != 0) != directory || (!directory && info.Links != 1))
                throw new IOException("Thư mục chia sẻ chứa liên kết hoặc mục không được hỗ trợ.");
            var resolved = new StringBuilder(32768);
            var count = GetFinalPathNameByHandle(handle, resolved, (uint)resolved.Capacity, 0);
            var expected = @"\\?\" + path;
            if (count == 0 || count >= resolved.Capacity ||
                !string.Equals(resolved.ToString().TrimEnd('\\'), expected.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                throw new IOException("Không xác minh được đường dẫn cục bộ.");
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    private static string Identity(FileInformation info) => $"{info.Serial:X8}:{info.IndexHigh:X8}{info.IndexLow:X8}";
    private static Exception FileError(int error) => error switch
    {
        2 => new FileNotFoundException("Không còn tệp."),
        3 => new DirectoryNotFoundException("Không còn thư mục."),
        5 => new UnauthorizedAccessException("Không truy cập được thư mục."),
        _ => new IOException($"Không thể kiểm tra tệp hoặc thư mục ({error}).")
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
        public uint Serial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileDisposition { [MarshalAs(UnmanagedType.U1)] public bool Delete; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInformation
    {
        public long Creation, Access, Write, Change;
        public uint Attributes;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle OpenNative(string name, uint access, uint sharing, IntPtr attributes, uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation info);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder name, uint length, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, ref FileDisposition disposition, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, ref BasicInformation attributes, uint size);
}
