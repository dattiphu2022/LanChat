using System.Net;
using System.Net.Sockets;
using LanChat.Application;
using LanChat.Infrastructure;
using Xunit;

namespace LanChat.Tests;

public sealed class RemoteTransportSafetyTests
{
    [Fact]
    public async Task StaleInputNeutralizationIsABarrierNotAStop()
    {
        var viewer = new RemoteInputViewer(desktop: true);
        var grant = Guid.NewGuid();
        viewer.Mark(RemotePilotStatus.Granted, grant);
        viewer.Queue(new(RemoteInputKind.ButtonDown, 2, 2, 1));
        await Task.Delay(1050);
        var release = viewer.Take();
        Assert.Equal(RemotePilotStatus.Granted, viewer.Status);
        Assert.Equal(RemotePilotOperation.Input, release.Operation);
        Assert.Equal(grant, release.Grant);
        Assert.Equal(RemoteInputKind.ReleaseAll, Assert.Single(release.Inputs).Kind);
        Assert.Equal(RemotePilotOperation.None, viewer.Take().Operation);
        viewer.Queue(new(RemoteInputKind.KeyDown, Value: 29));
        Assert.Equal(29, Assert.Single(viewer.Take().Inputs).Value);
    }

    [Fact]
    public async Task TlsHandshakeEofIsObservedWithoutTreatingCertificateMismatchAsEof()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        var pfx = ClusterTls.CreateCertificate(Guid.NewGuid());
        using var expected = new ClusterTls(new NodeOptions { TlsCertificatePfx = pfx });
        using var other = new ClusterTls(new NodeOptions { TlsCertificatePfx = ClusterTls.CreateCertificate(Guid.NewGuid()) });
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var endpoint = (IPEndPoint)listener.LocalEndpoint;
            using (var dial = await DialLoopback(endpoint, ct))
            using (var server = await listener.AcceptTcpClientAsync())
            {
                server.Client.Shutdown(SocketShutdown.Send);
                await Assert.ThrowsAsync<TlsSocketEofException>(async () =>
                {
                    using var unexpected = await expected.ConnectObservedAsync(dial.GetStream(), ct);
                });
            }
            using var mismatchDial = await DialLoopback(endpoint, ct);
            using var mismatchServer = await listener.AcceptTcpClientAsync();
            var serve = other.AcceptAsync(mismatchServer.GetStream(), ct);
            var failure = await Record.ExceptionAsync(async () =>
            {
                using var unexpected = await expected.ConnectObservedAsync(mismatchDial.GetStream(), ct);
            });
            Assert.NotNull(failure);
            Assert.IsNotType<TlsSocketEofException>(failure);
            mismatchDial.Close();
            try { using var server = await serve; }
            catch (Exception ex) when (ex is IOException or System.Security.Authentication.AuthenticationException or OperationCanceledException) { }
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public async Task MidTlsRecordEofIsObservedOnEstablishedStreamWithoutTrustingExceptionText()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        var pfx = ClusterTls.CreateCertificate(Guid.NewGuid());
        using var tls = new ClusterTls(new NodeOptions { TlsCertificatePfx = pfx });
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            using var dial = await DialLoopback((IPEndPoint)listener.LocalEndpoint, ct);
            using var server = await listener.AcceptTcpClientAsync();
            using var truncated = new RecordCutStream(server);
            var accept = tls.AcceptAsync(truncated, ct);
            using var input = await tls.ConnectObservedAsync(dial.GetStream(), ct);
            using var output = await accept;
            var bytes = new byte[128];
            Assert.False(ClusterTls.ObservedTransportEof(input));
            Assert.False(RemoteScreenService.IsObservedTlsEof(input, new IOException("ordinary failure")));
            truncated.CutNextRecord();
            await output.WriteAsync(bytes, 0, bytes.Length, ct);
            var readError = await Record.ExceptionAsync(async () =>
            {
                // .NET Framework reports EOF mid-record from SslStream rather than the application frame parser.
                _ = await input.ReadAsync(bytes, 0, bytes.Length, ct);
            });
            Assert.IsAssignableFrom<IOException>(readError);
            Assert.True(ClusterTls.ObservedTransportEof(input));
            Assert.True(RemoteScreenService.IsObservedTlsEof(input, readError!));
            Assert.False(RemoteScreenService.IsObservedTlsEof(input, new InvalidDataException("invalid frame")));
        }
        finally { listener.Stop(); }
    }

    private static async Task<TcpClient> DialLoopback(IPEndPoint endpoint, CancellationToken ct)
    {
        var client = new TcpClient(AddressFamily.InterNetwork);
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, endpoint.Port, ct);
            return client;
        }
        catch { client.Dispose(); throw; }
    }

    private sealed class RecordCutStream(TcpClient socket) : Stream
    {
        private readonly Stream _inner = socket.GetStream();
        private int _cut;
        internal void CutNextRecord() => Volatile.Write(ref _cut, 1);

        public override void Write(byte[] buffer, int offset, int count)
        {
            switch (Volatile.Read(ref _cut))
            {
                case 0: _inner.Write(buffer, offset, count); return;
                case 1:
                    Volatile.Write(ref _cut, 2);
                    _inner.Write(buffer, offset, Math.Min(8, count));
                    socket.Client.Shutdown(SocketShutdown.Send);
                    break;
            }
        }
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override IAsyncResult BeginRead(byte[] buffer, int offset, int count, AsyncCallback? callback, object? state) =>
            _inner.BeginRead(buffer, offset, count, callback, state);
        public override int EndRead(IAsyncResult asyncResult) => _inner.EndRead(asyncResult);
        public override void Flush() => _inner.Flush();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        protected override void Dispose(bool disposing) { if (disposing) _inner.Dispose(); base.Dispose(disposing); }
    }
}
