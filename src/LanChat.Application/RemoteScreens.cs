namespace LanChat.Application;

public interface IRemoteScreenService
{
    // The optional admission check must use thread-safe state; consent still rechecks on the owner UI.
    IDisposable Listen(Func<RemoteScreenOffer, CancellationToken, Task<RemoteScreenApproval?>> consent,
        Func<RemoteScreenOffer, bool>? mayOffer = null);
    Task ViewAsync(Guid conversationId, Func<RemoteScreenFrame, CancellationToken, Task> render, CancellationToken cancellationToken);
    Task ViewPilotAsync(Guid conversationId, Func<RemoteScreenFrame, CancellationToken, Task> render, RemoteInputViewer input, CancellationToken cancellationToken);
    Task<RemoteDesktopPeer> GetDesktopPeerAsync(Guid conversationId, CancellationToken cancellationToken);
    Task ViewDesktopAsync(Guid conversationId, Func<RemoteScreenFrame, CancellationToken, Task> render, RemoteInputViewer input,
        byte[]? password, CancellationToken cancellationToken);
}
public sealed record RemoteScreenOffer(Guid ConversationId, Guid ViewerNodeId, string ViewerName, bool InputPilot = false, bool Desktop = false, string? DesktopBinding = null);
public sealed record RemoteDesktopPeer(Guid Node, string Binding);

public static class RemoteDesktopSession
{
    public const int MaximumPasswordBytes = 128;
    public const int SaltBytes = 16, VerifierBytes = 32, Iterations = 600_000;
    public const int OneDayMinutes = 24 * 60;
    public static bool ValidDuration(int minutes) => minutes is 0 or 5 or 10 or 15 or 20 or 30 or 40 or 60 or 120 or 180 or 240 or OneDayMinutes;
    public static bool ValidPassword(byte[]? password) => password is null || password.Length is >= 8 and <= MaximumPasswordBytes;
}
// The pixels are borrowed, not owned by the receiver. Consume them before completing the render callback.
public sealed record RemoteScreenFrame(int Width, int Height, byte[] Pixels);
public interface IRemoteScreenSource : IDisposable
{
    void Capture(byte[] target);
}
/// <summary>Current Windows input desktop is not safe to capture; don't treat it as a dropped socket.</summary>
public sealed class RemoteDesktopUnavailableException() : IOException("Windows đang ở màn hình bảo mật hoặc chưa cho phép đọc màn hình.");

public sealed class RemoteScreenApproval(int width, int height, Func<IRemoteScreenSource> open, CancellationToken stop, Action close) : IDisposable
{
    public int Width { get; } = width;
    public int Height { get; } = height;
    public Func<IRemoteScreenSource> Open { get; } = open;
    public CancellationToken Stop { get; } = stop;
    public Func<CancellationToken, Task<IRemoteInputTarget?>>? AskToControl { get; init; }
    public byte[]? DesktopSalt { get; init; }
    public byte[]? DesktopVerifier { get; init; }
    public int DesktopMinutes { get; init; }
    public Func<IRemoteInputTarget>? OpenDesktop { get; init; }
    public Action<RemotePilotStatus>? DesktopStatusChanged { get; init; }
    private Action? _close = close;
    public void Dispose()
    {
        var end = Interlocked.Exchange(ref _close, null);
        if (end is null) return;
        if (DesktopVerifier is { } verifier) Array.Clear(verifier, 0, verifier.Length);
        end();
    }
}
