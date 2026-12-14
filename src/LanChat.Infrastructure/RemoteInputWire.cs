using System.Buffers.Binary;
using System.Diagnostics;
using LanChat.Application;

namespace LanChat.Infrastructure;

internal static class RemoteInputWire
{
    private const int Size = 7;
    internal const int Maximum = RemoteInputViewer.MaxBatch * Size;
    internal static ArraySegment<byte> Encode(RemotePilotReply reply)
    {
        if (reply.Operation != RemotePilotOperation.Input) return new(Array.Empty<byte>());
        var values = reply.Inputs;
        var data = new byte[values.Length * Size];
        for (var i = 0; i < values.Length; i++)
        {
            var value = values[i];
            var at = i * Size;
            data[at] = (byte)value.Kind;
            BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(at + 1, 2), checked((ushort)value.X));
            BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(at + 3, 2), checked((ushort)value.Y));
            BinaryPrimitives.WriteInt16BigEndian(data.AsSpan(at + 5, 2), unchecked((short)value.Value));
        }
        return new(data);
    }

    internal static RemoteInput[] Decode(ArraySegment<byte> data)
    {
        if (data.Count == 0 || data.Count > Maximum || data.Count % Size != 0)
            throw new InvalidDataException("Invalid input batch.");
        var values = new RemoteInput[data.Count / Size];
        var bytes = data.Array!.AsSpan(data.Offset, data.Count);
        for (var i = 0; i < values.Length; i++)
        {
            var at = i * Size;
            var kind = (RemoteInputKind)bytes[at];
            var slot = bytes.Slice(at + 5, 2);
            var value = new RemoteInput(kind, BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(at + 1, 2)),
                BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(at + 3, 2)),
                kind == RemoteInputKind.Character ? (int)BinaryPrimitives.ReadUInt16BigEndian(slot) : BinaryPrimitives.ReadInt16BigEndian(slot));
            if (!value.Valid) throw new InvalidDataException("Invalid input operation.");
            values[i] = value;
        }
        return values;
    }
}

internal sealed class RemoteInputOwner : IDisposable
{
    private readonly object _gate = new();
    private readonly Func<CancellationToken, Task<IRemoteInputTarget?>>? _ask;
    private readonly bool _desktop;
    // One lease per view, never automatically re-granted or transplanted across channels.
    private readonly CancellationTokenSource _end;
    private CancellationTokenSource? _lease;
    private IRemoteInputTarget? _target;
    private Guid _grant;
    private RemotePilotStatus _status;
    private long _tick = Stopwatch.GetTimestamp();
    private double _credit = 12;
    private bool _disposed, _waitingForChannel;

    internal RemoteInputOwner(Func<CancellationToken, Task<IRemoteInputTarget?>>? ask, CancellationToken stop)
    {
        _ask = ask;
        _end = CancellationTokenSource.CreateLinkedTokenSource(stop);
        _status = ask is null ? RemotePilotStatus.Unavailable : RemotePilotStatus.Available;
    }

    internal RemoteInputOwner(IRemoteInputTarget target, CancellationToken stop)
    {
        _desktop = true;
        _target = target;
        _end = CancellationTokenSource.CreateLinkedTokenSource(stop);
        _lease = CancellationTokenSource.CreateLinkedTokenSource(_end.Token, target.Revoked);
        _grant = Guid.NewGuid();
        _status = RemotePilotStatus.Granted;
    }

    internal RemoteScreenPackets.Meta Status()
    {
        lock (_gate)
        {
            if (_lease?.IsCancellationRequested == true || _end.IsCancellationRequested)
                RevokeLocked();
            else if (_desktop && _status != RemotePilotStatus.Ended)
                UpdateDesktopAccessLocked();
            return new((byte)_status, _grant);
        }
    }

    internal void ChannelInterrupted()
    {
        lock (_gate)
        {
            if (!_desktop || _status == RemotePilotStatus.Ended) return;
            _waitingForChannel = true;
            _grant = Guid.Empty;
            _status = RemotePilotStatus.Reconnecting;
            (_target as IRemoteDesktopInputTarget)?.OnChannelPaused();
        }
    }

    internal void ChannelRestored()
    {
        lock (_gate)
        {
            if (!_desktop || _status == RemotePilotStatus.Ended || _lease?.IsCancellationRequested != false) return;
            _waitingForChannel = false;
            UpdateDesktopAccessLocked();
        }
    }

    internal RemoteScreenPackets.Meta ScreenBlocked()
    {
        lock (_gate)
        {
            if (_status == RemotePilotStatus.Ended || _lease?.IsCancellationRequested != false) RevokeLocked();
            else
            {
                (_target as IRemoteDesktopInputTarget)?.OnScreenBlocked();
                _grant = Guid.Empty;
                _status = RemotePilotStatus.PausedDesktop;
            }
            return new((byte)_status, _grant);
        }
    }

    private void UpdateDesktopAccessLocked()
    {
        var access = (_target as IRemoteDesktopInputTarget)?.Probe() ?? RemoteDesktopAccess.Allowed;
        if (access == RemoteDesktopAccess.Revoked) { RevokeLocked(); return; }
        var next = _waitingForChannel ? RemotePilotStatus.Reconnecting : access switch
        {
            RemoteDesktopAccess.Allowed => RemotePilotStatus.Granted,
            RemoteDesktopAccess.InputBlocked => RemotePilotStatus.PausedInput,
            RemoteDesktopAccess.ScreenBlocked => RemotePilotStatus.PausedDesktop,
            RemoteDesktopAccess.AwaitingLocalResume => RemotePilotStatus.AwaitingLocalResume,
            _ => RemotePilotStatus.Ended
        };
        if (next == RemotePilotStatus.Ended) { RevokeLocked(); return; }
        if (next != _status)
        {
            _status = next;
            _grant = next == RemotePilotStatus.Granted ? Guid.NewGuid() : Guid.Empty;
        }
    }

    internal async Task ReceiveAsync(RemoteScreenPackets.Meta meta, ArraySegment<byte> body, int width, int height, CancellationToken ct)
    {
        var operation = (RemotePilotOperation)meta.Kind;
        if (operation > RemotePilotOperation.Input ||
            (operation != RemotePilotOperation.Input && (meta.Id != Guid.Empty || body.Count != 0)) ||
            (operation == RemotePilotOperation.Input && meta.Id == Guid.Empty))
            throw new InvalidDataException("Invalid control request.");
        if (operation == RemotePilotOperation.None) return;
        if (operation == RemotePilotOperation.Stop)
        {
            lock (_gate) RevokeLocked();
            _end.Cancel();
            return;
        }
        if (operation == RemotePilotOperation.Ask)
        {
            if (_desktop) throw new InvalidDataException("Invalid desktop grant operation.");
            lock (_gate)
            {
                if (_status != RemotePilotStatus.Available || _end.IsCancellationRequested) return;
                _status = RemotePilotStatus.Waiting;
                _ = Task.Run(ConfirmAsync);
            }
            return;
        }

        var values = RemoteInputWire.Decode(body);
        if (values.Any(value => value.Desktop != _desktop)) throw new InvalidDataException("Unexpected input mode.");
        IRemoteInputTarget target;
        CancellationToken token;
        lock (_gate)
        {
            if (_status != RemotePilotStatus.Granted || _lease!.IsCancellationRequested) return;
            if (meta.Id != _grant)
            {
                if (_desktop) RevokeLocked();
                return;
            }
            var now = Stopwatch.GetTimestamp();
            _credit = Math.Min(_desktop ? 16d : 12d, _credit + (now - _tick) * (_desktop ? 60d : 32d) / Stopwatch.Frequency);
            _tick = now;
            var releasing = _desktop && values.Length == 1 && values[0].Kind == RemoteInputKind.ReleaseAll;
            // A sole neutralizing operation is needed even when ordinary input has exhausted its credit.
            if (!releasing && values.Length > _credit)
            {
                if (_desktop) RevokeLocked();
                return;
            }
            if (!releasing) _credit -= values.Length;
            target = _target!;
            token = _lease.Token;
        }
        using var batch = CancellationTokenSource.CreateLinkedTokenSource(token, ct);
        // Do not dispatch input to a delayed/hung local UI.
        batch.CancelAfter(TimeSpan.FromMilliseconds(450));
        foreach (var value in values)
        {
            if (batch.IsCancellationRequested)
            {
                if (_desktop) lock (_gate) RevokeLocked();
                return;
            }
            if (value.IsPointer && (value.X >= width || value.Y >= height))
                throw new InvalidDataException("Input outside the shared image.");
            bool sent;
            try { sent = await target.DispatchAsync(value, batch.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (batch.IsCancellationRequested)
            {
                if (_desktop) lock (_gate) RevokeLocked();
                return;
            }
            if (!sent)
            {
                lock (_gate)
                {
                    if (_desktop && _status != RemotePilotStatus.Ended && !batch.IsCancellationRequested &&
                        target is IRemoteDesktopInputTarget)
                    {
                        UpdateDesktopAccessLocked();
                        // Non-allowed can be a temporary OS condition. An unexplained failure on an
                        // otherwise allowed target is not safe to recover automatically.
                        if (_status == RemotePilotStatus.Granted) RevokeLocked();
                    }
                    else RevokeLocked();
                }
                return;
            }
        }
        // One processed batch per displayed frame; excess or expired input is never retried.
    }

    private async Task ConfirmAsync()
    {
        IRemoteInputTarget? target = null;
        try
        {
            using var consent = CancellationTokenSource.CreateLinkedTokenSource(_end.Token);
            consent.CancelAfter(TimeSpan.FromSeconds(20));
            target = await _ask!(consent.Token).ConfigureAwait(false);
            lock (_gate)
            {
                if (target is null || _disposed || _status != RemotePilotStatus.Waiting || consent.IsCancellationRequested ||
                    target.Revoked.IsCancellationRequested)
                {
                    RevokeLocked();
                    return;
                }
                _lease = CancellationTokenSource.CreateLinkedTokenSource(_end.Token, target.Revoked);
                _lease.CancelAfter(TimeSpan.FromMinutes(2));
                _grant = Guid.NewGuid();
                _target = target;
                target = null;
                _status = RemotePilotStatus.Granted;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or InvalidOperationException or IOException)
        {
            lock (_gate) RevokeLocked();
        }
        finally { target?.Dispose(); }
    }

    private void RevokeLocked()
    {
        _grant = Guid.Empty;
        _status = RemotePilotStatus.Ended;
        _lease?.Cancel();
        _target?.Dispose();
        _target = null;
    }

    public void Dispose()
    {
        lock (_gate) { if (_disposed) return; _disposed = true; RevokeLocked(); }
        _end.Cancel();
        _lease?.Dispose();
        _end.Dispose();
    }
}
