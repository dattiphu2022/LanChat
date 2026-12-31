namespace LanChat.Infrastructure;

// One timer per transfer, armed ONLY while waiting for network input. Slow but useful
// partial reads renew the deadline. Cancellation closes the socket because some net48
// streams do not interrupt an in-flight ReadAsync when their token is cancelled.
internal sealed class TransferIdleReader : IDisposable
{
    private readonly TimeSpan _idle;
    private readonly CancellationTokenSource _deadline;
    private readonly CancellationTokenRegistration _abort;

    internal TransferIdleReader(CancellationToken caller, Action abort, TimeSpan idle)
    {
        if (idle <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(idle));
        _idle = idle;
        _deadline = CancellationTokenSource.CreateLinkedTokenSource(caller);
        _abort = _deadline.Token.Register(abort);
    }

    internal async Task<int> ReadSomeAsync(Stream input, byte[] buffer, int offset, int count)
    {
        var token = _deadline.Token;
        try
        {
            token.ThrowIfCancellationRequested();
            _deadline.CancelAfter(_idle);
            var n = await input.ReadAsync(buffer, offset, count, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (n == 0) throw new EndOfStreamException("Tệp bị ngắt giữa chừng.");
            return n;
        }
        finally { _deadline.CancelAfter(Timeout.InfiniteTimeSpan); }
    }

    internal async Task FillAsync(Stream input, byte[] buffer, int length)
    {
        for (var offset = 0; offset < length;)
            offset += await ReadSomeAsync(input, buffer, offset, length - offset).ConfigureAwait(false);
    }

    public void Dispose() { _abort.Dispose(); _deadline.Dispose(); }
}
