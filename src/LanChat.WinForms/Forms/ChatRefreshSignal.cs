using System.ComponentModel;

namespace LanChat.WinForms.Forms;

// Producers may be on network/storage threads. Only the posted callback reads
// the UI's readiness or triggers refresh; one pending bit covers any burst.
internal sealed class ChatRefreshSignal(Action<Action> post, Func<bool> canRefresh, Action refresh)
{
    private int _pending, _posted, _stopped;

    internal void Request()
    {
        Volatile.Write(ref _pending, 1);
        PostIfPending();
    }

    internal void PostIfPending()
    {
        if (Volatile.Read(ref _stopped) != 0 || Volatile.Read(ref _pending) == 0 ||
            Interlocked.CompareExchange(ref _posted, 1, 0) != 0) return;
        try { post(Dispatch); }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidAsynchronousStateException)
        {
            // Dispatcher unavailable during teardown; the normal timer remains a fallback.
            Volatile.Write(ref _posted, 0);
        }
    }

    internal void Stop() => Volatile.Write(ref _stopped, 1);

    private void Dispatch()
    {
        if (Volatile.Read(ref _stopped) != 0 || !canRefresh())
        {
            // The refresh already in progress will call PostIfPending when it finishes.
            Volatile.Write(ref _posted, 0);
            return;
        }

        Interlocked.Exchange(ref _pending, 0);
        Volatile.Write(ref _posted, 0);
        refresh();
        // A commit could have landed after clearing pending but before releasing the post slot.
        PostIfPending();
    }
}
