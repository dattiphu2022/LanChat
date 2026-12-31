using System.Diagnostics;
using LanChat.Application;

namespace LanChat.WinForms.Controls;

// Only a display adapter. Internal transport progress, cancellation and the final
// result are untouched. Never enqueue one WinForms message per encrypted block.
internal sealed class AttachmentDisplayProgress(Action<FileProgress> show, SynchronizationContext? dispatcher = null,
    Func<long>? now = null) : BoundedDisplayProgress<FileProgress>(show, IsBoundary, dispatcher, now)
{
    internal static bool IsBoundary(FileProgress? old, FileProgress? value) =>
        old is null || value is null ? old != value :
        value.Phase != old.Phase || value.Total != old.Total || value.Completed < old.Completed ||
        (value.Completed == value.Total && value.Completed != old.Completed);
}

internal sealed class AttachmentSaveDisplayProgress(Action<AttachmentSaveProgress> show, SynchronizationContext? dispatcher = null,
    Func<long>? now = null) : BoundedDisplayProgress<AttachmentSaveProgress>(show,
        (old, value) => value.Index != old.Index || value.Count != old.Count || value.FileName != old.FileName ||
            AttachmentDisplayProgress.IsBoundary(old.Bytes, value.Bytes), dispatcher, now);

internal sealed class AttachmentForwardDisplayProgress(Action<ForwardProgress> show, SynchronizationContext? dispatcher = null,
    Func<long>? now = null) : BoundedDisplayProgress<ForwardProgress>(show,
        (old, value) => value.Completed != old.Completed || value.Total != old.Total || value.Destination != old.Destination ||
            AttachmentDisplayProgress.IsBoundary(old.File, value.File), dispatcher, now);

internal abstract class BoundedDisplayProgress<T>(Action<T> show, Func<T,T,bool> isBoundary,
    SynchronizationContext? dispatcher, Func<long>? now) : IProgress<T>, IDisposable where T : class
{
    private readonly SynchronizationContext _ui = dispatcher ?? SynchronizationContext.Current ?? new SynchronizationContext();
    private readonly Func<long> _now = now ?? Stopwatch.GetTimestamp;
    private readonly object _gate = new();
    private static readonly long Interval = Math.Max(1, Stopwatch.Frequency / 10);
    private sealed class Sample(T value) { internal T Value = value; }
    // Limit both the WinForms message queue and this buffer, even when a large folder
    // produces thousands of distinct progress phases while the UI is temporarily busy.
    internal const int MaxBufferedSamples = 16;
    private readonly Queue<Sample> _buffer = new();
    private Sample? _pending;
    private T? _last;
    private long _postedAt;
    private bool _scheduled, _disposed;

    public void Report(T value)
    {
        bool post;
        lock (_gate)
        {
            if (_disposed) return;
            var stamp = _now();
            var important = _last is null || isBoundary(_last, value);
            _last = value;
            if (!important && _pending is not null) { _pending.Value = value; return; }
            if (!important && stamp - _postedAt < Interval) return;
            var sample = new Sample(value);
            if (_buffer.Count >= MaxBufferedSamples) _buffer.Dequeue();
            _pending = important ? null : sample;
            _postedAt = stamp;
            _buffer.Enqueue(sample);
            post = !_scheduled;
            if (post) _scheduled = true;
        }
        if (post) Post();
    }

    private void Post()
    {
        // A closing WinForms message loop may refuse a post. Display is best-effort;
        // it must not fail a file transfer or leave references to queued UI callbacks.
        try { _ui.Post(Deliver, null); }
        catch (ObjectDisposedException) { Dispose(); }
        catch (InvalidOperationException) { Dispose(); }
        catch (System.ComponentModel.InvalidAsynchronousStateException) { Dispose(); }
    }

    private void Deliver(object? state)
    {
        Sample[] samples;
        lock (_gate)
        {
            if (_disposed) return;
            samples = _buffer.ToArray();
            _buffer.Clear();
            _pending = null;
        }
        try
        {
            foreach (var sample in samples)
            {
                lock (_gate) if (_disposed) return;
                show(sample.Value);
            }
        }
        catch (ObjectDisposedException) { Dispose(); }
        catch (System.ComponentModel.InvalidAsynchronousStateException) { Dispose(); }
        finally
        {
            bool again;
            lock (_gate)
            {
                again = !_disposed && _buffer.Count != 0;
                if (!again) _scheduled = false;
            }
            if (again) Post();
        }
    }

    public void Dispose()
    {
        lock (_gate) { _disposed = true; _pending = null; _last = null; _buffer.Clear(); }
    }
}