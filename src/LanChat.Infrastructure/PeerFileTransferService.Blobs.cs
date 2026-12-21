using System.Diagnostics;

namespace LanChat.Infrastructure;

public sealed partial class PeerFileTransferService
{
    private readonly KeyedGates<string> _blobDownloads = new(StringComparer.OrdinalIgnoreCase);
    private static readonly KeyedGates<string> BlobPublications = new(StringComparer.OrdinalIgnoreCase);

    private async Task PublishSnapshotAsync(string temp, string target, string hash, CancellationToken ct)
    {
        using var publication = await BlobPublications.EnterAsync(Path.GetFullPath(target), ct).ConfigureAwait(false);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            if (!File.Exists(target))
            {
                try { File.Move(temp, target); return; }
                catch (IOException) when (File.Exists(target)) { } // Another publisher won the initial move.
            }

            try
            {
                // Do not replace a valid immutable blob: Windows readers may briefly
                // lose its name during File.Replace even when both copies are identical.
                using var existing = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read, 65536,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                var actual = FrameworkIO.Hex(await FrameworkIO.HashAsync(existing, ct).ConfigureAwait(false));
                if (string.Equals(actual, hash, StringComparison.OrdinalIgnoreCase)) return;
            }
            catch (FileNotFoundException) when (attempt == 0) { continue; }

            ct.ThrowIfCancellationRequested();
            // Only a successfully read, incorrect blob reaches repair. An unreadable
            // blob is not evidence of corruption and must not be overwritten.
            try { File.Replace(temp, target, null); return; }
            catch (FileNotFoundException) when (attempt == 0 && File.Exists(temp)) { }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && File.Exists(target))
            {
                using var repaired = await OpenMatchingAsync(target, hash, ct).ConfigureAwait(false);
                if (repaired is not null) return;
                throw;
            }
        }
        throw new IOException("Bản lưu tệp đã thay đổi trong lúc xác minh.");
    }

    // Only in-flight keys are retained. A cancelled waiter cannot release a gate
    // it never acquired or remove an entry still used by another caller.
    private sealed class KeyedGates<TKey>(IEqualityComparer<TKey>? comparer = null) where TKey : notnull
    {
        private readonly Dictionary<TKey, Entry> _entries = new(comparer);

        internal int Count { get { lock (_entries) return _entries.Count; } }

        private sealed class Entry
        {
            internal SemaphoreSlim Gate { get; } = new(1, 1);
            internal int Users;
        }

        internal async Task<IDisposable> EnterAsync(TKey key, CancellationToken ct)
        {
            Entry entry;
            lock (_entries)
            {
                if (!_entries.TryGetValue(key, out entry!)) _entries.Add(key, entry = new());
                entry.Users++;
            }
            try { await entry.Gate.WaitAsync(ct).ConfigureAwait(false); }
            catch { Leave(key, entry, acquired: false); throw; }
            return new Lease(() => Leave(key, entry, acquired: true));
        }

        private void Leave(TKey key, Entry entry, bool acquired)
        {
            if (acquired) entry.Gate.Release();
            lock (_entries)
            {
                if (--entry.Users != 0) return;
                Debug.Assert(ReferenceEquals(_entries[key], entry));
                _entries.Remove(key);
                entry.Gate.Dispose();
            }
        }

        private sealed class Lease(Action release) : IDisposable
        {
            private Action? _release = release;
            public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
        }
    }
}
