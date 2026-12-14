namespace LanChat.Application;

// Notepad has fixed semantic actions. The separate desktop session accepts a bounded keyboard/mouse vocabulary.
public enum RemoteInputKind : byte
{
    Click = 1, Scroll, Character, Backspace, Enter, Left, Right, Up, Down, Home, End, Delete,
    PointerMove = 20, ButtonDown, ButtonUp, VerticalWheel, HorizontalWheel, KeyDown, KeyUp, ReleaseAll
}
public readonly record struct RemoteInput(RemoteInputKind Kind, int X = 0, int Y = 0, int Value = 0)
{
    public bool IsPointer => Kind is RemoteInputKind.Click or RemoteInputKind.Scroll
        or >= RemoteInputKind.PointerMove and <= RemoteInputKind.HorizontalWheel;
    public bool Desktop => Kind >= RemoteInputKind.PointerMove;
    private bool PointerPosition => X is >= 0 and < 1920 && Y is >= 0 and < 1080;

    public bool Valid => Kind switch
    {
        RemoteInputKind.Click => X is >= 0 and < 1920 && Y is >= 0 and < 1080 && Value == 0,
        RemoteInputKind.Scroll => X is >= 0 and < 1920 && Y is >= 0 and < 1080 && Value is -1 or 1,
        RemoteInputKind.Character => X == 0 && Y == 0 && Value is >= 32 and <= char.MaxValue &&
            !char.IsControl((char)Value) && !char.IsSurrogate((char)Value),
        >= RemoteInputKind.Backspace and <= RemoteInputKind.Delete => X == 0 && Y == 0 && Value == 0,
        RemoteInputKind.PointerMove => PointerPosition && Value == 0,
        RemoteInputKind.ButtonDown or RemoteInputKind.ButtonUp => PointerPosition && Value is >= 1 and <= 5,
        RemoteInputKind.VerticalWheel or RemoteInputKind.HorizontalWheel => PointerPosition && Value is >= -480 and <= 480 and not 0,
        RemoteInputKind.KeyDown or RemoteInputKind.KeyUp => X == 0 && Y == 0 && ValidDesktopKey(Value),
        RemoteInputKind.ReleaseAll => X == 0 && Y == 0 && Value == 0,
        _ => false
    };

    // Scan code + explicit E0 flag. No command strings, script, or address-like data.
    internal static bool ValidDesktopKey(int key) => key is >= 1 and <= 511 && (key & 255) is >= 1 and <= 127;
}

public enum RemotePilotStatus : byte
{
    Unavailable, Available, Waiting, Granted, Ended, PausedInput, PausedDesktop, AwaitingLocalResume, Reconnecting
}
public enum RemotePilotOperation : byte { None, Ask, Stop, Input }
public readonly record struct RemotePilotReply(RemotePilotOperation Operation, Guid Grant, RemoteInput[] Inputs);
// Atomic view snapshot, local to the viewer; no protocol change or new authority.
public readonly record struct RemoteDesktopViewState(RemotePilotStatus Status, Guid Grant, long Revision, long HiddenRevision);

public interface IRemoteInputTarget : IDisposable
{
    CancellationToken Revoked { get; }
    // Called at most once at a time; must check the grant and target again at dispatch.
    Task<bool> DispatchAsync(RemoteInput input, CancellationToken grant);
}

/// <summary>Native target distinguishes temporary OS restrictions from terminal authorization loss.</summary>
public interface IRemoteDesktopInputTarget : IRemoteInputTarget
{
    RemoteDesktopAccess Probe();
    void OnScreenBlocked();
    void OnChannelPaused();
}

public enum RemoteDesktopAccess { Allowed, InputBlocked, ScreenBlocked, AwaitingLocalResume, Revoked }

// Per-view, bounded, deliberately not persisted or replayed. Core owns the private grant.
public sealed class RemoteInputViewer(bool desktop = false)
{
    public bool Desktop { get; } = desktop;
    public const int MaxBatch = 8;
    private static readonly long MaxAge = (long)(System.Diagnostics.Stopwatch.Frequency * 0.9);
    private readonly object _gate = new();
    private readonly List<(RemoteInput Value, long At)> _pending = new(MaxBatch * 2);
    private void EndLocked()
    {
        _requested = RemotePilotOperation.Stop;
        TrackDesktopStateLocked(RemotePilotStatus.Ended, Guid.Empty);
        _status = RemotePilotStatus.Ended;
        _pending.Clear();
        _releasePending = false;
        _grant = Guid.Empty;
    }
    private RemotePilotStatus _status;
    private RemotePilotOperation _requested;
    private Guid _grant;
    private bool _accepted, _releasePending;
    private long _desktopRevision, _hiddenRevision;

    private void TrackDesktopStateLocked(RemotePilotStatus status, Guid grant)
    {
        if (!Desktop || (status == _status && grant == _grant)) return;
        _desktopRevision++;
        if (status is RemotePilotStatus.PausedDesktop or RemotePilotStatus.AwaitingLocalResume or
            RemotePilotStatus.Reconnecting or RemotePilotStatus.Ended) _hiddenRevision = _desktopRevision;
    }

    public RemoteDesktopViewState DesktopViewState
    {
        get
        {
            lock (_gate) return new(_status, Desktop && _status == RemotePilotStatus.Granted ? _grant : Guid.Empty,
                _desktopRevision, _hiddenRevision);
        }
    }
    public bool Accepted { get { lock (_gate) return _accepted; } }
    public Guid CurrentDesktopGrant { get { lock (_gate) return Desktop && _status == RemotePilotStatus.Granted ? _grant : Guid.Empty; } }
    public event Action<RemotePilotStatus>? DesktopStatusChanged;

    public RemotePilotStatus Status { get { lock (_gate) return _status; } }
    public void Ask()
    {
        lock (_gate)
        {
            if (_status != RemotePilotStatus.Available) return;
            _status = RemotePilotStatus.Waiting;
            _requested = RemotePilotOperation.Ask;
        }
    }

    public void Stop()
    {
        Action<RemotePilotStatus>? notify = null;
        lock (_gate)
        {
            if (_status is not (RemotePilotStatus.Waiting or RemotePilotStatus.Granted or RemotePilotStatus.PausedInput
                or RemotePilotStatus.PausedDesktop or RemotePilotStatus.AwaitingLocalResume or RemotePilotStatus.Reconnecting)) return;
            EndLocked();
            if (Desktop) notify = DesktopStatusChanged;
        }
        notify?.Invoke(RemotePilotStatus.Ended);
    }

    public void Queue(RemoteInput value, Guid? paintedGrant = null) => TryQueue(value, paintedGrant);

    // Lets the UI reflect acceptance of a pointer event, not merely an attempted enqueue.
    // Existing bounds, stale-grant checks and release barrier remain unchanged.
    public bool TryQueue(RemoteInput value, Guid? paintedGrant = null)
    {
        lock (_gate)
        {
            if (_status != RemotePilotStatus.Granted || !value.Valid || value.Desktop != Desktop ||
                (Desktop && paintedGrant.HasValue && (paintedGrant == Guid.Empty || paintedGrant != _grant))) return false;
            if (Desktop && value.Kind == RemoteInputKind.ReleaseAll)
            {
                RequireReleaseLocked();
                return true;
            }
            if (_releasePending) return false; // An ordered release barrier precedes any later input.
            var entry = (value, System.Diagnostics.Stopwatch.GetTimestamp());
            if (Desktop && value.Kind == RemoteInputKind.PointerMove && _pending.Count != 0 &&
                _pending[_pending.Count - 1].Value.Kind == RemoteInputKind.PointerMove)
                _pending[_pending.Count - 1] = entry;
            else if (_pending.Count < MaxBatch * 2) _pending.Add(entry);
            else
            {
                if (Desktop) RequireReleaseLocked();
                return false;
            }
            return true;
        }
    }

    public void Mark(RemotePilotStatus status, Guid grant)
    {
        Action<RemotePilotStatus>? notify = null;
        lock (_gate)
        {
            if (_status == RemotePilotStatus.Ended || (_status == RemotePilotStatus.Waiting && status == RemotePilotStatus.Available))
                return;
            if (status != RemotePilotStatus.Granted || grant != _grant)
            {
                _pending.Clear();
                _releasePending = false; // The owner neutralizes injected input on loss or grant change.
            }
            if (status is RemotePilotStatus.Granted or RemotePilotStatus.PausedInput or RemotePilotStatus.PausedDesktop or RemotePilotStatus.AwaitingLocalResume)
                _accepted = true;
            if (Desktop && (_status != status || _grant != grant)) notify = DesktopStatusChanged;
            TrackDesktopStateLocked(status, grant);
            _status = status;
            _grant = grant;
        }
        notify?.Invoke(status);
    }

    private void RequireReleaseLocked()
    {
        _pending.Clear();
        _releasePending = true;
    }

    public RemotePilotReply Take()
    {
        lock (_gate)
        {
            if (_requested != RemotePilotOperation.None)
            {
                var op = _requested;
                _requested = RemotePilotOperation.None;
                return new(op, Guid.Empty, Array.Empty<RemoteInput>());
            }
            if (_status != RemotePilotStatus.Granted) return default;
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            while (_pending.Count != 0 && now - _pending[0].At > MaxAge)
            {
                if (Desktop)
                {
                    RequireReleaseLocked();
                    break;
                }
                _pending.RemoveAt(0);
            }
            if (_releasePending)
            {
                _releasePending = false;
                return new(RemotePilotOperation.Input, _grant, [new(RemoteInputKind.ReleaseAll)]);
            }
            if (_pending.Count == 0) return default;
            var values = new RemoteInput[Math.Min(_pending.Count, MaxBatch)];
            for (var i = 0; i < values.Length; i++) values[i] = _pending[i].Value;
            _pending.RemoveRange(0, values.Length);
            return new(RemotePilotOperation.Input, _grant, values);
        }
    }
}
