namespace LanChat.Infrastructure;

// SslStream on .NET Framework can wrap an actual transport EOF in IOException or
// AuthenticationException. Observe the underlying read, never its localized error text.
internal sealed class TlsSocketEofException(Exception cause) : IOException("TLS transport closed unexpectedly.", cause);

internal sealed class TlsReadTrackingStream(Stream transport) : Stream
{
    private int _eof, _apmReadCount;
    internal bool Eof => Volatile.Read(ref _eof) != 0;
    private int Mark(int count)
    {
        if (count == 0) Interlocked.Exchange(ref _eof, 1);
        return count;
    }

    public override bool CanRead => transport.CanRead;
    public override bool CanSeek => transport.CanSeek;
    public override bool CanWrite => transport.CanWrite;
    public override bool CanTimeout => transport.CanTimeout;
    public override long Length => transport.Length;
    public override long Position { get => transport.Position; set => transport.Position = value; }
    public override int ReadTimeout { get => transport.ReadTimeout; set => transport.ReadTimeout = value; }
    public override int WriteTimeout { get => transport.WriteTimeout; set => transport.WriteTimeout = value; }
    public override void Flush() => transport.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => transport.FlushAsync(cancellationToken);
    public override long Seek(long offset, SeekOrigin origin) => transport.Seek(offset, origin);
    public override void SetLength(long value) => transport.SetLength(value);
    public override int Read(byte[] buffer, int offset, int count) =>
        count == 0 ? transport.Read(buffer, offset, count) : Mark(transport.Read(buffer, offset, count));
    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        var read = await transport.ReadAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
        return count == 0 ? read : Mark(read);
    }

    // SslStream's TLS record reader uses this asynchronous path on .NET Framework.
    public override IAsyncResult BeginRead(byte[] buffer, int offset, int count, AsyncCallback? callback, object? state)
    {
        // The wrapped TLS stream serializes its transport reads.
        Volatile.Write(ref _apmReadCount, count);
        return transport.BeginRead(buffer, offset, count, callback, state);
    }
    public override int EndRead(IAsyncResult asyncResult)
    {
        var requested = Volatile.Read(ref _apmReadCount);
        var read = transport.EndRead(asyncResult);
        return requested == 0 ? read : Mark(read);
    }
    public override void Write(byte[] buffer, int offset, int count) => transport.Write(buffer, offset, count);
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        transport.WriteAsync(buffer, offset, count, cancellationToken);
    public override IAsyncResult BeginWrite(byte[] buffer, int offset, int count, AsyncCallback? callback, object? state) =>
        transport.BeginWrite(buffer, offset, count, callback, state);
    public override void EndWrite(IAsyncResult asyncResult) => transport.EndWrite(asyncResult);
    protected override void Dispose(bool disposing)
    {
        if (disposing) transport.Dispose();
        base.Dispose(disposing);
    }
}
