using System.Text.Json;
using LanChat.Application;
using Microsoft.Extensions.Logging;

namespace LanChat.Infrastructure;

public sealed partial class PeerFileTransferService
{
    internal Action<string>? FolderReadCheckpoint { get; set; }
    internal const int MaxFolderEntries = 10_000;
    internal const int MaxManifestBytes = 16 * 1024 * 1024;
    internal const long MaxFolderBytes = 20L * 1024 * 1024 * 1024;

    public Task<AttachmentDto> ImportFolderAsync(string path, IProgress<string>? progress = null, CancellationToken ct = default) =>
        Task.Run(() => SnapshotFolderAsync(path, progress, ct), ct);

    private async Task<AttachmentDto> SnapshotFolderAsync(string path, IProgress<string>? progress, CancellationToken ct)
    {
        var root = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var name = Path.GetFileName(root);
        ValidateFolderSegment(name);
        RejectFolderPathLinks(root, null);
        var dataDirectory = Path.GetFullPath(options.DataDirectory).TrimEnd(Path.DirectorySeparatorChar);
        if (IsWithin(root, dataDirectory) || IsWithin(dataDirectory, root))
            throw new ArgumentException("Chọn thư mục bên ngoài thư mục dữ liệu LanChat.");

        var directories = new List<string>();
        var sources = new List<(string FullPath, string RelativePath)>();
        var pending = new Stack<(string FullPath, string RelativePath)>();
        pending.Push((root, ""));
        long size = 0;
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            RejectFolderLink(directory.FullPath);
            foreach (var entry in new DirectoryInfo(directory.FullPath).EnumerateFileSystemInfos())
            {
                ct.ThrowIfCancellationRequested();
                if (directories.Count + sources.Count >= MaxFolderEntries)
                    throw new ArgumentException($"Thư mục vượt quá {MaxFolderEntries:N0} mục.");
                RejectFolderLink(entry.FullName);
                ValidateFolderSegment(entry.Name);
                var relative = directory.RelativePath.Length == 0 ? entry.Name : directory.RelativePath + "/" + entry.Name;
                ValidateRelativePath(relative);
                if (entry is DirectoryInfo)
                {
                    directories.Add(relative);
                    pending.Push((entry.FullName, relative));
                }
                else
                {
                    size += ((FileInfo)entry).Length;
                    if (size > MaxFolderBytes) throw new ArgumentException("Thư mục vượt quá 20 GB.");
                    sources.Add((entry.FullName, relative));
                }
            }
        }

        var files = new FolderFile[sources.Count];
        long total = 0;
        for (var i = 0; i < sources.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var source = sources[i];
            RejectFolderLink(source.FullPath);
            RejectFolderPathLinks(Path.GetDirectoryName(source.FullPath)!, root);
            if (new FileInfo(source.FullPath).Length > MaxFolderBytes - total) throw new ArgumentException("Thư mục vượt quá 20 GB.");
            progress?.Report($"Đang chuẩn bị thư mục {name} · {i + 1:N0}/{sources.Count:N0} tệp");
            var file = await ImportSnapshotAsync(source.FullPath, null, null, ct, MaxFolderBytes - total).ConfigureAwait(false);
            total += file.FileSize;
            if (total > MaxFolderBytes) throw new ArgumentException("Thư mục vượt quá 20 GB.");
            files[i] = new FolderFile(source.RelativePath, file.FileSize, file.Sha256, file.FileKey);
        }

        var manifest = new FolderManifest(name, directories.ToArray(), files);
        ValidateManifest(manifest, name);
        var payload = JsonSerializer.SerializeToUtf8Bytes(manifest);
        if (payload.Length > MaxManifestBytes) throw new ArgumentException("Danh sách nội dung thư mục quá lớn.");
        var tempRoot = Path.Combine(options.DataDirectory, "Attachments", ".temp");
        Directory.CreateDirectory(tempRoot);
        var temp = Path.Combine(tempRoot, Guid.NewGuid().ToString("N") + ".part");
        try
        {
            await FrameworkIO.WriteBytesAsync(temp, payload, ct).ConfigureAwait(false);
            return await ImportSnapshotAsync(temp, name, FolderAttachment.MimeType, ct).ConfigureAwait(false);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private string FolderWorkingPath(AttachmentDto file)
    {
        ValidateFolderSegment(file.FileName);
        return Path.Combine(options.DataDirectory, "Attachments", "Open", file.Id.ToString("N"), file.FileName);
    }

    private string FolderRollbackPath(AttachmentDto file) =>
        Path.Combine(options.DataDirectory, "Attachments", "RestoreRollback", file.Id.ToString("N"));

    private async Task<string> PrepareFolderAsync(AttachmentDto attachment, IProgress<FileProgress>? progress, CancellationToken ct,
        bool force = false)
    {
        if (attachment.FileSize is < 1 or > MaxManifestBytes) throw new InvalidDataException("Danh sách nội dung thư mục không hợp lệ.");
        var target = FolderWorkingPath(attachment);
        var parent = Path.GetDirectoryName(target)!;
        if (!force && Directory.Exists(target))
        {
            RejectFolderPathLinks(target, options.DataDirectory);
            return target;
        }

        var manifest = await ReadFolderManifestAsync(attachment, ct).ConfigureAwait(false);

        RejectFolderPathLinks(parent, options.DataDirectory);
        Directory.CreateDirectory(parent);
        RejectFolderPathLinks(parent, options.DataDirectory);
        var temporary = Path.Combine(parent, "." + Guid.NewGuid().ToString("N") + ".part");
        Directory.CreateDirectory(temporary);
        try
        {
            foreach (var directory in manifest.Directories)
            {
                ct.ThrowIfCancellationRequested();
                Directory.CreateDirectory(Path.Combine(temporary, ToLocalPath(directory)));
            }
            var total = manifest.Files.Sum(f => f.FileSize);
            long completed = 0;
            foreach (var file in manifest.Files)
            {
                ct.ThrowIfCancellationRequested();
                var destination = Path.Combine(temporary, ToLocalPath(file.RelativePath));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                var item = new AttachmentDto(Guid.Empty, attachment.MessageId, Path.GetFileName(destination),
                    "application/octet-stream", file.FileSize, file.Sha256, file.FileKey);
                var offset = completed;
                var report = progress is null ? null : new FolderProgress(progress, offset, total);
                var blob = await DownloadAsync(item, report, ct).ConfigureAwait(false);
                FolderReadCheckpoint?.Invoke(blob);
                using (var source = new FileStream(blob, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous))
                using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous))
                {
                    // Match the standalone-file preparation rule. The canonical
                    // path may have changed since DownloadAsync returned.
                    if (source.Length != file.FileSize ||
                        !string.Equals(FrameworkIO.Hex(await FrameworkIO.CopyAndHashAsync(source, output, ct).ConfigureAwait(false)),
                            file.Sha256, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("Bản lưu tệp trong thư mục đã thay đổi trong lúc mở.");
                }
                completed += file.FileSize;
                progress?.Report(new(completed, total));
            }
            ct.ThrowIfCancellationRequested();
            if (force && Directory.Exists(target))
            {
                RejectFolderPathLinks(target, options.DataDirectory);
                if (!IsWithin(Path.GetFullPath(target), Path.GetFullPath(parent))) throw new IOException("Đường dẫn khôi phục không hợp lệ.");
                await ReplaceWorkingFolderAsync(attachment, temporary, target, ct).ConfigureAwait(false);
            }
            else
            {
                try { Directory.Move(temporary, target); }
                catch (IOException) when (!force && Directory.Exists(target)) { RejectFolderPathLinks(target, options.DataDirectory); }
                if (force)
                    await WriteLocationAsync(attachment, new(target, false, attachment.Sha256), CancellationToken.None).ConfigureAwait(false);
            }
            return target;
        }
        finally { if (Directory.Exists(temporary)) Directory.Delete(temporary, true); }
    }

    private async Task<string?> RecoverInterruptedFolderRestoreAsync(AttachmentDto file, LocationRecord? record, CancellationToken ct)
    {
        var rollback = FolderRollbackPath(file);
        if (!Directory.Exists(rollback)) return null;
        ct.ThrowIfCancellationRequested();
        var target = FolderWorkingPath(file);
        CheckManagedRestorePath(rollback);
        CheckManagedRestorePath(target);

        async Task RecoverPreviousAsync()
        {
            if (record is { UserSelected: true })
            {
                if (Directory.Exists(record.Path))
                    throw new IOException("Bản lưu đã xuất hiện lại. Hãy mở lại tệp để dùng bản đó.");
                if (File.Exists(target))
                    throw new IOException("Đường dẫn khôi phục đang được dùng. Bản làm việc trước vẫn ở " + rollback + ".");
                // Commit the corrected mapping while the rollback is still available. A
                // stopped or failed write cannot consume the only evidence for the next open.
                await WriteLocationAsync(file, new(target, false, file.Sha256), CancellationToken.None).ConfigureAwait(false);
            }
            RecoverMovedWorkingFolder(target, rollback);
        }

        if (Directory.Exists(target))
        {
            // Only the exact token committed with the location proves this stage finished.
            // The legacy two-directory shape has no token: keep both trees and reopen
            // the old working copy. Either tree can contain work from before this restart.
            var commitMatches = record is { UserSelected: false, PendingDestination: null, FolderRestoreId: { } token } &&
                SamePath(record.Path, target) && ReadFolderRestoreIntent(rollback) == token;
            if (commitMatches)
            {
                ArchiveRestoreTree(file, rollback);
                ClearFolderRestoreIntent(rollback);
                return null;
            }

            var archived = ArchiveRestoreTree(file, target);
            try { await RecoverPreviousAsync().ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Keep both complete trees if the namespace changed while we recovered.
                if (!Directory.Exists(target) && !File.Exists(target))
                    try { Directory.Move(archived, target); }
                    catch (Exception restore) when (restore is IOException or UnauthorizedAccessException)
                    { throw new IOException("Không mở lại được thư mục. Hai bản được giữ ở " + rollback + " và " + archived + ".", new AggregateException(ex, restore)); }
                throw new IOException("Không mở lại được thư mục. Bản làm việc trước vẫn ở " + rollback + ".", ex);
            }
        }
        else await RecoverPreviousAsync().ConfigureAwait(false);
        if (Directory.Exists(rollback))
            throw new IOException("Chưa mở lại được thư mục. Bản làm việc trước vẫn ở " + rollback + ".");
        ClearFolderRestoreIntent(rollback);
        return target;
    }

    private string ArchiveRestoreTree(AttachmentDto file, string source)
    {
        CheckManagedRestorePath(source);
        var parent = Path.Combine(options.DataDirectory, "Attachments", "RestoreArchive", file.Id.ToString("N"));
        CheckManagedRestorePath(parent);
        Directory.CreateDirectory(parent);
        var archive = Path.Combine(parent, Guid.NewGuid().ToString("N"));
        CheckManagedRestorePath(archive);
        Directory.Move(source, archive);
        return archive;
    }

    private void CheckManagedRestorePath(string path)
    {
        var root = Path.GetFullPath(options.DataDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var full = Path.GetFullPath(path);
        if (SamePath(root, full) || !IsWithin(full, root)) throw new IOException("Đường dẫn khôi phục không hợp lệ.");
        RejectFolderPathLinks(full, root);
    }

    private static Guid? ReadFolderRestoreIntent(string rollback)
    {
        try
        {
            var intent = rollback + ".json";
            if (File.Exists(intent)) return ReadLocalJson<Guid>(intent);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { /* No trustworthy token: preserve both copies and do not choose the new one. */ }
        return null;
    }

    private void ClearFolderRestoreIntent(string rollback)
    {
        try { File.Delete(rollback + ".json"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { logger.LogDebug("Folder restore intent cleanup deferred: {Type}", ex.GetType().Name); }
    }

    private void RecoverMovedWorkingFolder(string target, string rollback)
    {
        if (Directory.Exists(target) || File.Exists(target) || !Directory.Exists(rollback)) return;
        CheckManagedRestorePath(target);
        CheckManagedRestorePath(rollback);
        Directory.Move(rollback, target);
    }

    private async Task ReplaceWorkingFolderAsync(AttachmentDto file, string temporary, string target, CancellationToken ct)
    {
        // Rename the complete working tree first. Recursive deletion of the live path can
        // remove unlocked files and then fail on an open file, destroying edits on a failed restore.
        CheckManagedRestorePath(target);
        CheckManagedRestorePath(temporary);
        CheckWorkingCopy(target, folder: true);
        var rollback = FolderRollbackPath(file);
        CheckManagedRestorePath(rollback);
        Directory.CreateDirectory(Path.GetDirectoryName(rollback)!);
        CheckManagedRestorePath(rollback);
        if (Directory.Exists(rollback) || File.Exists(rollback))
            throw new IOException("Không thể thay thế thư mục. Bản làm việc trước còn được giữ tại " + rollback + ".");
        var token = Guid.NewGuid();
        await WriteLocalJsonAsync(rollback + ".json", token, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        Directory.Move(target, rollback);
        var published = false;
        try
        {
            BeforeRestoredFolderPublish?.Invoke();
            ct.ThrowIfCancellationRequested();
            Directory.Move(temporary, target);
            published = true;
            await WriteLocationAsync(file, new(target, false, file.Sha256, FolderRestoreId: token), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            try
            {
                // A published folder can already have been opened or edited outside
                // LanChat. Keep it in the archive when restoring the old working tree.
                if (published) ArchiveRestoreTree(file, target);
                RecoverMovedWorkingFolder(target, rollback);
            }
            catch (Exception restore) when (restore is IOException or UnauthorizedAccessException)
            {
                throw new IOException("Chưa thay thế được thư mục. Bản làm việc trước còn ở " + rollback + ".", new AggregateException(ex, restore));
            }
            if (Directory.Exists(rollback))
                throw new IOException("Chưa thay thế được thư mục. Bản làm việc trước còn ở " + rollback + ".", ex);
            ClearFolderRestoreIntent(rollback);
            throw;
        }

        // The new directory and its location are committed. Never clean a stale rollback which
        // might belong to an interrupted or different operation.
        try
        {
            CheckManagedRestorePath(rollback);
            CheckWorkingCopy(rollback, folder: true);
            Directory.Delete(rollback, true);
            ClearFolderRestoreIntent(rollback);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { logger.LogWarning("Restored folder was published; previous working copy could not be removed: {Type}", ex.GetType().Name); }
    }

    // Read only the local immutable manifest, through the same handle used to verify its hash.
    public async Task<(long TotalBytes, int FileCount)?> ReadLocalFolderSummaryAsync(AttachmentDto attachment, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (attachment.MimeType != FolderAttachment.MimeType || attachment.FileSize is < 1 or > MaxManifestBytes)
            return null;

        var path = BlobPath(attachment.Sha256);
        var info = new FileInfo(path);
        if (!info.Exists || info.Length != attachment.FileSize) return null;
        using var stream = await OpenMatchingAsync(path, attachment.Sha256, ct, attachment.FileSize).ConfigureAwait(false);
        if (stream is null || stream.Length != attachment.FileSize) return null;

        var manifest = await JsonSerializer.DeserializeAsync<FolderManifest>(stream, cancellationToken: ct).ConfigureAwait(false);
        if (manifest is null) return null;
        ct.ThrowIfCancellationRequested();
        ValidateManifest(manifest, attachment.FileName);
        return (manifest.Files.Sum(file => file.FileSize), manifest.Files.Length);
    }

    private async Task<FolderManifest> ReadFolderManifestAsync(AttachmentDto attachment, CancellationToken ct)
    {
        ValidateFolderSegment(attachment.FileName);
        if (attachment.FileSize is < 1 or > MaxManifestBytes) throw new InvalidDataException("Danh sách nội dung thư mục không hợp lệ.");
        var path = await DownloadAsync(attachment, ct: ct).ConfigureAwait(false);
        FolderReadCheckpoint?.Invoke(path);
        // Parse through the exact verified, size-bounded handle. Never read an
        // arbitrary replacement path into an unbounded byte array.
        using var stream = await OpenMatchingAsync(path, attachment.Sha256, ct, attachment.FileSize).ConfigureAwait(false)
            ?? throw new IOException("Bản lưu danh sách thư mục đã thay đổi.");
        var manifest = await JsonSerializer.DeserializeAsync<FolderManifest>(stream, cancellationToken: ct).ConfigureAwait(false)
            ?? throw new InvalidDataException("Thiếu nội dung thư mục.");
        ValidateManifest(manifest, attachment.FileName);
        return manifest;
    }

    internal static void ValidateManifest(FolderManifest manifest, string expectedName)
    {
        ValidateFolderSegment(manifest.Name);
        if (!string.Equals(manifest.Name, expectedName, StringComparison.Ordinal) || manifest.Files is null || manifest.Directories is null ||
            (long)manifest.Files.Length + manifest.Directories.Length > MaxFolderEntries)
            throw new InvalidDataException("Danh sách nội dung thư mục không hợp lệ.");

        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var directory in manifest.Directories)
        {
            ValidateRelativePath(directory);
            if (!directories.Add(directory)) throw new InvalidDataException("Thư mục chứa đường dẫn trùng.");
        }
        paths.UnionWith(directories);
        foreach (var directory in directories) RequireParent(directory, directories);
        long bytes = 0;
        foreach (var file in manifest.Files)
        {
            if (file is null || file.FileSize < 0 || file.FileSize > MaxFolderBytes - bytes ||
                file.Sha256 is not { Length: 64 } || !file.Sha256.All(Uri.IsHexDigit))
                throw new InvalidDataException("Tệp trong thư mục không hợp lệ.");
            ValidateRelativePath(file.RelativePath);
            if (!paths.Add(file.RelativePath)) throw new InvalidDataException("Thư mục chứa đường dẫn trùng.");
            RequireParent(file.RelativePath, directories);
            bytes += file.FileSize;
        }
    }

    private static void RequireParent(string path, HashSet<string> directories)
    {
        var separator = path.LastIndexOf('/');
        if (separator >= 0 && !directories.Contains(path.Substring(0, separator)))
            throw new InvalidDataException("Thiếu đường dẫn thư mục cha.");
    }

    internal static void ValidateRelativePath(string path)
    {
        if (string.IsNullOrEmpty(path) || path.Length > 1024)
            throw new InvalidDataException("Đường dẫn trong thư mục không hợp lệ.");
        foreach (var segment in path.Split('/')) ValidateFolderSegment(segment);
    }

    internal static void ValidateFolderSegment(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 255 || name.EndsWith(".", StringComparison.Ordinal) ||
            name.EndsWith(" ", StringComparison.Ordinal) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Contains('/') || name.Contains('\\'))
            throw new InvalidDataException("Tên tệp hoặc thư mục không hợp lệ.");
        var stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
             (char.IsDigit(stem[3]) || "¹²³".Contains(stem[3]))))
            throw new InvalidDataException("Tên tệp hoặc thư mục được Windows dành riêng.");
    }

    private static bool IsWithin(string path, string parent) => path.Equals(parent, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static void RejectFolderLink(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Không thể gửi hoặc mở thư mục chứa liên kết hệ thống.");
    }

    private static void RejectFolderPathLinks(string path, string? stop)
    {
        var root = stop is null ? null : Path.GetFullPath(stop).TrimEnd(Path.DirectorySeparatorChar);
        for (var current = new DirectoryInfo(path); current is not null && (root is null || IsWithin(current.FullName, root)); current = current.Parent)
            if (current.Exists) RejectFolderLink(current.FullName);
    }

    private static string ToLocalPath(string relativePath) => relativePath.Replace('/', Path.DirectorySeparatorChar);

    private sealed class FolderProgress(IProgress<FileProgress> progress, long offset, long total) : IProgress<FileProgress>
    {
        public void Report(FileProgress value) => progress.Report(new(offset + value.Completed, total, value.Phase));
    }
}
