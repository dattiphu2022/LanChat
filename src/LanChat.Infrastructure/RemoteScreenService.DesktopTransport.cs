using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LanChat.Application;

namespace LanChat.Infrastructure;

internal sealed partial class RemoteScreenService
{
    internal const string DesktopResumeType = "ScreenDesktopResumeV2";
    private const string ResumeChallengeType = "ScreenDesktopResumeChallengeV2", ResumeProofType = "ScreenDesktopResumeProofV2",
        ResumeResultType = "ScreenDesktopResumeResultV2";
    private const byte ResumeDenied = 0, ResumeBusy = 1, ResumeAllowed = 2;
    private static readonly byte[] ResumeDomain = Encoding.ASCII.GetBytes("LanChat/ScreenDesktopPilotV2/reconnect");
    private readonly object _desktopGate = new();
    private DesktopOwnerSession? _desktopOwner;
    internal static readonly TimeSpan DefaultDesktopReconnectGrace = TimeSpan.FromSeconds(60);
    internal TimeSpan DesktopReconnectGraceForTests { get; set; } = DefaultDesktopReconnectGrace;
    internal Action<TcpClient>? DesktopChannelForTests { get; set; }
    internal Action<TcpClient>? DesktopAcceptedSocketForTests { get; set; }
    internal Func<bool>? PermitDesktopResumeForTests { get; set; }

    private TimeSpan DesktopReconnectGrace => AllowLoopbackForTests ? DesktopReconnectGraceForTests : DefaultDesktopReconnectGrace;
    private sealed record DesktopRoute(IPAddress Local, IPAddress Remote)
    {
        internal static DesktopRoute Read(TcpClient client)
        {
            if (client.Client.LocalEndPoint is not IPEndPoint local || client.Client.RemoteEndPoint is not IPEndPoint remote)
                throw new InvalidDataException("Kết nối không còn thuộc đường LAN đã duyệt.");
            return new(local.Address, remote.Address);
        }
    }
    private sealed record ResumeHello(Hello Route, Guid SessionId, bool Stop);
    private sealed record ResumeChallenge(ResumeHello Hello, Guid Request, Guid Nonce, byte Decision);
    private sealed record ResumeProof(ResumeChallenge Challenge, byte[] Proof);
    private sealed record ResumeResult(ResumeChallenge Challenge, string Key);

    private sealed class DesktopPipe(TcpClient client, Stream stream, byte[] key) : IDisposable
    {
        internal TcpClient Client { get; } = client;
        internal Stream Stream { get; } = stream;
        internal byte[] Key { get; } = key;
        internal TaskCompletionSource<bool> Returned { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            Array.Clear(Key, 0, Key.Length);
            try { Client.Close(); Stream.Dispose(); }
            finally { Returned.TrySetResult(true); }
        }
    }

    private sealed class DesktopOwnerSession(Session initial, ChatStore.ScreenPeer peer, DesktopRoute route, byte[] secret,
        CancellationTokenSource lifetime) : IDisposable
    {
        private readonly object _sync = new();
        private TaskCompletionSource<DesktopPipe>? _waiting;
        private long _deadline;
        private bool _disposed;
        internal Session Initial { get; } = initial;
        internal ChatStore.ScreenPeer Peer { get; } = peer;
        internal DesktopRoute Route { get; } = route;
        internal CancellationToken Stop { get; } = lifetime.Token;
        internal bool FrameSeen { get; set; }

        internal byte Decision(bool stop)
        {
            lock (_sync)
            {
                if (_disposed || Stop.IsCancellationRequested) return ResumeDenied;
                if (stop) return ResumeAllowed;
                if (_waiting is null || _waiting.Task.IsCompleted) return ResumeBusy;
                return Stopwatch.GetTimestamp() < _deadline ? ResumeAllowed : ResumeDenied;
            }
        }

        internal bool VerifyProof(ResumeChallenge challenge, byte[]? proof)
        {
            lock (_sync)
            {
                if (_disposed || Stop.IsCancellationRequested || proof is not { Length: 32 }) return false;
                var expected = ResumeMac(secret, challenge);
                try { return FrameworkIO.FixedEquals(expected, proof); }
                finally { Array.Clear(expected, 0, expected.Length); }
            }
        }

        internal Task<DesktopPipe> WaitForChannel(long deadline)
        {
            lock (_sync)
            {
                Stop.ThrowIfCancellationRequested();
                _deadline = deadline;
                _waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
                return _waiting.Task;
            }
        }

        internal bool Deliver(DesktopPipe pipe)
        {
            lock (_sync)
            {
                if (_disposed || Stop.IsCancellationRequested || _waiting is null || Stopwatch.GetTimestamp() >= _deadline)
                    return false;
                return _waiting.TrySetResult(pipe);
            }
        }

        internal void TakeChannel()
        {
            lock (_sync) _waiting = null;
        }

        internal void StopSession()
        {
            try { lifetime.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        public void Dispose()
        {
            DesktopPipe? abandoned = null;
            lock (_sync)
            {
                if (_disposed) return;
                _disposed = true;
                Array.Clear(secret, 0, secret.Length);
                if (_waiting?.Task.Status == TaskStatus.RanToCompletion) abandoned = _waiting.Task.Result;
                _waiting = null;
            }
            abandoned?.Dispose();
        }
    }

    private sealed class DesktopLinkInterruptedException(Exception inner) : IOException("Mất kết nối LAN.", inner);

    private static long DesktopDeadline(TimeSpan grace) => checked(Stopwatch.GetTimestamp() + (long)(grace.TotalSeconds * Stopwatch.Frequency));
    private static TimeSpan DesktopTimeLeft(long deadline) =>
        TimeSpan.FromSeconds(Math.Max(0, (deadline - Stopwatch.GetTimestamp()) / (double)Stopwatch.Frequency));

    private static byte[] ResumeSecret(byte[] channelKey, Session session)
    {
        using var hmac = new HMACSHA256(channelKey);
        return hmac.ComputeHash(ResumeDomain.Concat(session.Nonce.ToByteArray()).ToArray());
    }
    private static byte[] ResumeMac(byte[] key, ResumeChallenge challenge)
    {
        using var hmac = new HMACSHA256(key);
        return hmac.ComputeHash(JsonSerializer.SerializeToUtf8Bytes(challenge));
    }

    private static bool IsDesktopAuthFailure(Exception error)
    {
        for (Exception? ex = error; ex is not null; ex = ex.InnerException)
            if (ex is InvalidDataException or CryptographicException or AuthenticationException or FormatException or JsonException) return true;
        return false;
    }

    private static bool IsDesktopSocketLoss(Exception error)
    {
        if (error is TlsSocketEofException) return true; // Actual raw EOF verified by the TLS transport observer.
        if (IsDesktopAuthFailure(error)) return false;
        for (Exception? ex = error; ex is not null; ex = ex.InnerException)
        {
            if (ex is InvalidDataException or CryptographicException or AuthenticationException) return false;
            if (ex is EndOfStreamException or ObjectDisposedException) return true;
            if (ex is SocketException socket) return socket.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionAborted
                or SocketError.NetworkReset or SocketError.NetworkDown or SocketError.NetworkUnreachable or SocketError.HostDown
                or SocketError.HostUnreachable or SocketError.TimedOut or SocketError.NotConnected or SocketError.Shutdown
                or SocketError.OperationAborted or SocketError.Interrupted or SocketError.ConnectionRefused;
        }
        return false;
    }

    internal static bool IsObservedTlsEof(Stream stream, Exception error)
    {
        if (error is not (IOException or AuthenticationException) || !ClusterTls.ObservedTransportEof(stream)) return false;
        for (Exception? ex = error; ex is not null; ex = ex.InnerException)
            if (ex is InvalidDataException or CryptographicException or FormatException or JsonException) return false;
        return true;
    }

    private static async Task<T> DesktopSocketIo<T>(Stream stream, Func<Task<T>> operation, CancellationToken deadline,
        CancellationToken lifetime)
    {
        try { return await operation().ConfigureAwait(false); }
        catch (Exception ex) when (!lifetime.IsCancellationRequested &&
            (IsDesktopSocketLoss(ex) || IsObservedTlsEof(stream, ex) ||
             (!IsDesktopAuthFailure(ex) && deadline.IsCancellationRequested && ex is OperationCanceledException or IOException)))
        {
            // Capture, rendering, input and validation are outside this transport wrapper.
            throw new DesktopLinkInterruptedException(ex);
        }
    }

    private static Task DesktopSocketIo(Stream stream, Func<Task> operation, CancellationToken deadline, CancellationToken lifetime) =>
        DesktopSocketIo(stream, async () => { await operation().ConfigureAwait(false); return true; }, deadline, lifetime);

    private async Task RunDesktopHostAsync(Session initial, ChatStore.ScreenPeer peer, RemoteScreenApproval approval,
        TcpClient client, Stream stream, RemoteScreenPackets initialVideo, RemoteScreenPackets initialAck, byte[] key,
        CancellationTokenSource lifetime)
    {
        using var owner = new DesktopOwnerSession(initial, peer, DesktopRoute.Read(client), ResumeSecret(key, initial), lifetime);
        using var control = new RemoteInputOwner(approval.OpenDesktop!(), lifetime.Token);
        lock (_desktopGate) _desktopOwner = owner;
        if (AllowLoopbackForTests) DesktopAcceptedSocketForTests?.Invoke(client);
        DesktopPipe? pipe = null;
        long end = 0;
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                try
                {
                    if (pipe is null)
                        await SendDesktopFramesAsync(approval, client, stream, initialVideo, initialAck, control,
                            () => owner.FrameSeen = true, () => end = 0, lifetime.Token).ConfigureAwait(false);
                    else
                    {
                        using var video = new RemoteScreenPackets(pipe.Key, Video, RemoteScreenDelta.MaxPacket, pilot: true, desktop: true);
                        using var ack = new RemoteScreenPackets(pipe.Key, Ack, RemoteInputWire.Maximum, pilot: true, desktop: true);
                        await SendDesktopFramesAsync(approval, pipe.Client, pipe.Stream, video, ack, control,
                            () => owner.FrameSeen = true, () => end = 0, lifetime.Token).ConfigureAwait(false);
                    }
                    return; // Explicitly stopped or denied, never considered a transport drop.
                }
                catch (DesktopLinkInterruptedException) when (owner.FrameSeen && !lifetime.IsCancellationRequested)
                {
                    control.ChannelInterrupted();
                    if (pipe is null) { initialVideo.Dispose(); initialAck.Dispose(); }
                    pipe?.Dispose();
                    pipe = null;
                    client.Close();
                    if ((RemotePilotStatus)control.Status().Kind == RemotePilotStatus.Ended) return;
                    end = end == 0 ? DesktopDeadline(DesktopReconnectGrace) : end;
                    var waiting = owner.WaitForChannel(end);
                    approval.DesktopStatusChanged?.Invoke(RemotePilotStatus.Reconnecting);
                    while (!waiting.IsCompleted && DesktopTimeLeft(end) > TimeSpan.Zero &&
                        (RemotePilotStatus)control.Status().Kind != RemotePilotStatus.Ended && !lifetime.IsCancellationRequested)
                        await Task.WhenAny(waiting, Task.Delay(150, lifetime.Token)).ConfigureAwait(false);
                    if (!waiting.IsCompleted || lifetime.IsCancellationRequested || DesktopTimeLeft(end) == TimeSpan.Zero) return;
                    pipe = await waiting.ConfigureAwait(false);
                    owner.TakeChannel();
                    control.ChannelRestored(); // Refresh authorization and issue a different grant only on the new authenticated channel.
                }
            }
        }
        finally
        {
            lock (_desktopGate)
                if (ReferenceEquals(_desktopOwner, owner)) _desktopOwner = null;
            pipe?.Dispose();
            approval.DesktopStatusChanged?.Invoke(RemotePilotStatus.Ended);
        }
    }

    private async Task ServeDesktopResumeAsync(TcpClient client, Stream stream, NetworkEnvelope request, CancellationToken ct)
    {
        if (!IsLocalSocket(client)) return;
        var resume = WireProtocol.Payload<ResumeHello>(request);
        if (resume.SessionId == Guid.Empty || resume.Route is null) return;
        var route = resume.Route;
        var peer = DesktopStore.RemoteScreenPeer(route.Conversation, ct);
        if (route.Owner != peer.LocalNode || route.OwnerUser != peer.LocalUser || route.Viewer != peer.Node ||
            route.ViewerUser != peer.User || request.SourceNodeId != peer.Node) return;
        DesktopOwnerSession? owner;
        lock (_desktopGate) owner = _desktopOwner;
        var valid = owner is not null && owner.Initial.Nonce == resume.SessionId && owner.Initial.Hello == route &&
            owner.Peer.Keys == peer.Keys && owner.Route == DesktopRoute.Read(client);
        var mode = valid ? owner!.Decision(resume.Stop) : ResumeDenied;
        var challenge = new ResumeChallenge(resume, request.RequestId, Guid.NewGuid(), mode);
        using var session = valid ? CancellationTokenSource.CreateLinkedTokenSource(ct, owner!.Stop) : CancellationTokenSource.CreateLinkedTokenSource(ct);
        using (var exchange = Deadline(session.Token, client, 5, out var token))
        {
            await WriteAsync(stream, peer.LocalNode, ResumeChallengeType, request.RequestId,
                Sign("desktop-v2/reconnect/challenge", challenge), token).ConfigureAwait(false);
            if (mode != ResumeAllowed) return;
            var message = await DesktopWire.ReadTcpRequestAsync(stream, peer.LocalNode, token).ConfigureAwait(false);
            if (message.MessageType != ResumeProofType || message.SourceNodeId != peer.Node) return;
            var proof = Verify<ResumeProof>("desktop-v2/reconnect/proof", message, peer.Keys);
            try
            {
                if (proof.Challenge != challenge || !owner!.VerifyProof(challenge, proof.Proof)) return;
            }
            finally { if (proof.Proof is { } bytes) Array.Clear(bytes, 0, bytes.Length); }
            if (resume.Stop) { owner!.StopSession(); return; }

            if (owner!.Decision(false) != ResumeAllowed) return;
            var fresh = FrameworkIO.RandomBytes(DeviceIdentity.KeyBytes);
            DesktopPipe? pipe = null;
            var delivered = false;
            try
            {
                var sealedKey = DeviceIdentity.Seal(fresh, [(peer.User, peer.Keys)], JsonSerializer.SerializeToUtf8Bytes(challenge));
                await WriteAsync(stream, peer.LocalNode, ResumeResultType, message.RequestId,
                    Sign("desktop-v2/reconnect/result", new ResumeResult(challenge, sealedKey)), token).ConfigureAwait(false);
                var received = new byte[32];
                await stream.ReadExactlyAsync(received, token).ConfigureAwait(false);
                var expected = ResumeMac(fresh, challenge);
                try { if (!FrameworkIO.FixedEquals(expected, received)) return; }
                finally { Array.Clear(expected, 0, expected.Length); Array.Clear(received, 0, received.Length); }
                token.ThrowIfCancellationRequested();
                pipe = new DesktopPipe(client, stream, fresh);
                delivered = owner.Deliver(pipe);
                if (!delivered) return;
                exchange.CancelAfter(Timeout.InfiniteTimeSpan);
                using var abort = session.Token.Register(client.Close);
                await pipe.Returned.Task.ConfigureAwait(false);
            }
            finally
            {
                if (!delivered) { Array.Clear(fresh, 0, fresh.Length); pipe?.Dispose(); }
            }
        }
    }

    private async Task<DesktopPipe?> DialDesktopResumeAsync(Session initial, ChatStore.ScreenPeer initialPeer,
        PeerEndpoint endpoint, DesktopRoute route, byte[] secret, bool stop, CancellationToken ct)
    {
        if (!stop && AllowLoopbackForTests && PermitDesktopResumeForTests?.Invoke() == false)
            throw new SocketException((int)SocketError.NetworkUnreachable);
        var peer = DesktopStore.RemoteScreenPeer(initial.Hello.Conversation, ct);
        if (peer.Node != initialPeer.Node ||
            peer.User != initialPeer.User || peer.LocalNode != initialPeer.LocalNode || peer.LocalUser != initialPeer.LocalUser ||
            peer.Keys != initialPeer.Keys) throw new InvalidDataException("Thiết bị của phiên đã thay đổi.");
        var client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
        Stream? stream = null;
        var delivered = false;
        try
        {
            using var cancel = ct.Register(client.Close);
            if (!IPAddress.TryParse(endpoint.Address, out var retained) || !retained.Equals(route.Remote))
                throw new InvalidDataException("Đường LAN của phiên đã thay đổi.");
            if (!IsLanAddress(retained)) throw new SocketException((int)SocketError.NetworkUnreachable);
            await client.ConnectAsync(retained, endpoint.Port, ct).ConfigureAwait(false);
            if (DesktopRoute.Read(client) != route) throw new InvalidDataException("Đường LAN của phiên đã thay đổi.");
            if (!IsLocalSocket(client)) throw new SocketException((int)SocketError.NetworkUnreachable);
            stream = await DesktopTls.ConnectObservedAsync(client.GetStream(), ct).ConfigureAwait(false);
            var id = Guid.NewGuid();
            var hello = new ResumeHello(initial.Hello, initial.Nonce, stop);
            await WriteAsync(stream, peer.LocalNode, DesktopResumeType, id, hello, ct).ConfigureAwait(false);
            var reply = await DesktopWire.ReadTcpResponseAsync(stream, peer.LocalNode, id, ResumeChallengeType, ct, peer.Node).ConfigureAwait(false);
            var challenge = Verify<ResumeChallenge>("desktop-v2/reconnect/challenge", reply, peer.Keys);
            if (challenge.Hello != hello || challenge.Request != id || challenge.Nonce == Guid.Empty || challenge.Decision > ResumeAllowed)
                throw new InvalidDataException("Phản hồi không thuộc phiên hiện tại.");
            if (challenge.Decision == ResumeDenied) throw new InvalidDataException("Phiên điều khiển không còn được phép.");
            if (challenge.Decision == ResumeBusy) return null;
            var proofId = Guid.NewGuid();
            var proof = ResumeMac(secret, challenge);
            try
            {
                await WriteAsync(stream, peer.LocalNode, ResumeProofType, proofId,
                    Sign("desktop-v2/reconnect/proof", new ResumeProof(challenge, proof)), ct).ConfigureAwait(false);
            }
            finally { Array.Clear(proof, 0, proof.Length); }
            if (stop) return null;

            var response = await DesktopWire.ReadTcpResponseAsync(stream, peer.LocalNode, proofId, ResumeResultType, ct, peer.Node).ConfigureAwait(false);
            var result = Verify<ResumeResult>("desktop-v2/reconnect/result", response, peer.Keys);
            if (result.Challenge != challenge || result.Key is null) throw new InvalidDataException("Khóa không thuộc phiên hiện tại.");
            var key = DesktopStore.OpenRemoteScreenKey(result.Key, peer.LocalUser, JsonSerializer.SerializeToUtf8Bytes(challenge))
                ?? throw new InvalidDataException("Không mở được khóa mới của phiên điều khiển.");
            try
            {
                if (key.Length != DeviceIdentity.KeyBytes) throw new InvalidDataException("Khóa phiên mới không hợp lệ.");
                var auth = ResumeMac(key, challenge);
                try { await stream.WriteAsync(auth, ct).ConfigureAwait(false); }
                finally { Array.Clear(auth, 0, auth.Length); }
                ct.ThrowIfCancellationRequested();
                var pipe = new DesktopPipe(client, stream, key);
                delivered = true;
                return pipe;
            }
            finally { if (!delivered) Array.Clear(key, 0, key.Length); }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && stream is not null && IsObservedTlsEof(stream, ex))
        { throw new TlsSocketEofException(ex); }
        finally { if (!delivered) { client.Close(); stream?.Dispose(); } }
    }

    private async Task RunDesktopViewerAsync(Session initial, ChatStore.ScreenPeer peer, Result result, PeerEndpoint endpoint,
        TcpClient client, Stream stream, RemoteScreenPackets initialVideo, RemoteScreenPackets initialAck, byte[] key,
        RemoteInputViewer input, Func<RemoteScreenFrame, CancellationToken, Task> render, CancellationToken lifetime)
    {
        var origin = DesktopRoute.Read(client);
        var secret = ResumeSecret(key, initial);
        DesktopPipe? pipe = null;
        var eligible = false;
        long end = 0;
        try
        {
            while (true)
            {
                var activeClient = pipe?.Client ?? client;
                var activeStream = pipe?.Stream ?? stream;
                using var abort = lifetime.Register(activeClient.Close);
                using var resumedVideo = pipe is null ? null : new RemoteScreenPackets(pipe.Key, Video, RemoteScreenDelta.MaxPacket, pilot: true, desktop: true);
                using var resumedAck = pipe is null ? null : new RemoteScreenPackets(pipe.Key, Ack, RemoteInputWire.Maximum, pilot: true, desktop: true);
                try
                {
                    await ReceiveDesktopFramesAsync(result, activeClient, activeStream, resumedVideo ?? initialVideo, resumedAck ?? initialAck,
                        input, render, () => eligible = true, () => end = 0, lifetime).ConfigureAwait(false);
                    return;
                }
                catch (DesktopLinkInterruptedException) when (eligible && !lifetime.IsCancellationRequested && input.Status != RemotePilotStatus.Ended)
                {
                    input.Mark(RemotePilotStatus.Reconnecting, Guid.Empty);
                    activeClient.Close();
                    if (pipe is null) { initialVideo.Dispose(); initialAck.Dispose(); }
                    else { resumedVideo?.Dispose(); resumedAck?.Dispose(); }
                    pipe?.Dispose();
                    pipe = null;
                    end = end == 0 ? DesktopDeadline(DesktopReconnectGrace) : end;
                    using var attempts = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
                    attempts.CancelAfter(DesktopTimeLeft(end));
                    while (!attempts.IsCancellationRequested && input.Status != RemotePilotStatus.Ended)
                    {
                        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(attempts.Token);
                        attempt.CancelAfter(TimeSpan.FromSeconds(3));
                        try { pipe = await DialDesktopResumeAsync(initial, peer, endpoint, origin, secret, false, attempt.Token).ConfigureAwait(false); }
                        catch (Exception ex) when (!lifetime.IsCancellationRequested && (IsDesktopSocketLoss(ex) ||
                            (!IsDesktopAuthFailure(ex) && attempt.IsCancellationRequested && ex is OperationCanceledException))) { }
                        if (pipe is not null)
                        {
                            // The grace bounds delivery of a freshly authenticated channel. The first
                            // full image on that channel still obeys the regular exchange deadline.
                            if (!attempts.IsCancellationRequested && DesktopTimeLeft(end) > TimeSpan.Zero) break;
                            pipe.Dispose();
                            pipe = null;
                        }
                        try { await Task.Delay(400, attempts.Token).ConfigureAwait(false); }
                        catch (OperationCanceledException) when (attempts.IsCancellationRequested) { }
                    }
                    lifetime.ThrowIfCancellationRequested();
                    if (pipe is null) throw new IOException("Quá thời gian kết nối lại phiên điều khiển.");
                }
            }
        }
        finally
        {
            if (eligible && (lifetime.IsCancellationRequested || input.Status == RemotePilotStatus.Ended))
            {
                using var notify = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                try { using var unused = await DialDesktopResumeAsync(initial, peer, endpoint, origin, secret, true, notify.Token).ConfigureAwait(false); }
                catch (Exception ex) when (IsTransferFailure(ex) || ex is InvalidOperationException or ArgumentException or JsonException) { }
            }
            input.Mark(RemotePilotStatus.Ended, Guid.Empty);
            pipe?.Dispose();
            Array.Clear(secret, 0, secret.Length);
        }
    }

    private sealed class DesktopLinkCheck : IDisposable
    {
        private static readonly long RouteRefreshTicks = Math.Max(1, Stopwatch.Frequency / 4);
        private readonly DesktopRoute _route;
        private readonly bool _loopback;
        private long _routeGeneration, _cachedGeneration = -1, _verifiedAt;
        private bool _lanRoute;

        internal DesktopLinkCheck(TcpClient client, bool allowLoopback)
        {
            _route = DesktopRoute.Read(client);
            _loopback = allowLoopback && IPAddress.IsLoopback(_route.Local) && IPAddress.IsLoopback(_route.Remote);
            if (!_loopback) NetworkChange.NetworkAddressChanged += RouteChanged;
        }

        private void RouteChanged(object? sender, EventArgs args) => Interlocked.Increment(ref _routeGeneration);

        internal void Require(TcpClient client, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                // Check the actual connected, pinned IP pair on every send/dispatch. Avoid
                // repeatedly enumerating adapters for the same endpoint in one short interval.
                var socket = client.Client;
                if (socket is { Connected: true } && socket.LocalEndPoint is IPEndPoint local && socket.RemoteEndPoint is IPEndPoint remote)
                {
                    if (!local.Address.Equals(_route.Local) || !remote.Address.Equals(_route.Remote))
                        throw new InvalidDataException("Desktop link changed its pinned address pair.");
                    if (_loopback) return;
                    var now = Stopwatch.GetTimestamp();
                    var generation = Interlocked.Read(ref _routeGeneration);
                    if (_cachedGeneration != generation || now - _verifiedAt >= RouteRefreshTicks)
                    {
                        _lanRoute = LocalSubnets().Any(x => x.Address.Equals(_route.Local) &&
                            SubnetContains(x.Address, _route.Remote, x.Mask));
                        _verifiedAt = now;
                        _cachedGeneration = generation;
                    }
                    if (_lanRoute && generation == Interlocked.Read(ref _routeGeneration)) return;
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && (IsDesktopSocketLoss(ex) || ex is NetworkInformationException))
            {
                throw new DesktopLinkInterruptedException(ex);
            }
            ct.ThrowIfCancellationRequested();
            throw new DesktopLinkInterruptedException(new SocketException((int)SocketError.NetworkUnreachable));
        }

        public void Dispose()
        {
            if (!_loopback) NetworkChange.NetworkAddressChanged -= RouteChanged;
        }
    }

    private async Task SendDesktopFramesAsync(RemoteScreenApproval approval, TcpClient client, Stream stream,
        RemoteScreenPackets video, RemoteScreenPackets ack, RemoteInputOwner control, Action firstFrameStarted,
        Action firstFrameAcknowledged, CancellationToken ct)
    {
        var delta = new RemoteScreenDelta(approval.Width, approval.Height);
        var current = new byte[delta.Pixels];
        var previous = new byte[delta.Pixels];
        using var encoder = new RemoteScreenDelta.Encoder(delta);
        using var link = new DesktopLinkCheck(client, AllowLoopbackForTests);
        var pace = Stopwatch.StartNew();
        var first = true;
        var confirmedOnPipe = false;
        var advertisedGrant = Guid.Empty;
        var sentStatus = (RemotePilotStatus)255;
        IRemoteScreenSource? source = null;
        try
        {
            while (true)
            {
                link.Require(client, ct);
                var meta = control.Status();
                var state = (RemotePilotStatus)meta.Kind;
                if (state == RemotePilotStatus.Granted && meta.Id != advertisedGrant) first = true;
                var data = Empty;
                if (state is RemotePilotStatus.Granted or RemotePilotStatus.PausedInput)
                {
                    try
                    {
                        (source ??= approval.Open()).Capture(current);
                        ct.ThrowIfCancellationRequested();
                        data = encoder.Encode(current, first ? null : previous);
                    }
                    catch (RemoteDesktopUnavailableException)
                    {
                        meta = control.ScreenBlocked();
                        state = (RemotePilotStatus)meta.Kind;
                    }
                }
                if (state is RemotePilotStatus.PausedDesktop or RemotePilotStatus.AwaitingLocalResume or RemotePilotStatus.Ended)
                {
                    source?.Dispose();
                    source = null;
                    Array.Clear(current, 0, first ? 0 : current.Length);
                    Array.Clear(previous, 0, first ? 0 : previous.Length);
                    first = true;
                }

                if (state != sentStatus) approval.DesktopStatusChanged?.Invoke(state);
                var pulse = state == RemotePilotStatus.Granted ? 180 : 300;
                if (data.Count != 0 || state != sentStatus || pace.ElapsedMilliseconds >= pulse)
                {
                    link.Require(client, ct);
                    using var exchange = Deadline(ct, client, 12, out var token);
                    // The peer can display a valid first frame but lose the ACK while we are
                    // waiting for it. Retain the approved lease as soon as a full frame is sent.
                    if (first && data.Count != 0) firstFrameStarted();
                    await DesktopSocketIo(stream, () => video.WriteAsync(stream, data, token, VideoBytesPerSecond, meta), token, ct).ConfigureAwait(false);
                    if (state == RemotePilotStatus.Ended) return;
                    var response = await DesktopSocketIo(stream, () => ack.ReadAsync(stream, token), token, ct).ConfigureAwait(false);
                    if (ack.Metadata.Kind != 0)
                    {
                        link.Require(client, ct);
                        if (state != RemotePilotStatus.Granted && (RemotePilotOperation)ack.Metadata.Kind != RemotePilotOperation.Stop)
                            throw new InvalidDataException("Không cho phép thao tác khi phiên tạm dừng.");
                        await control.ReceiveAsync(ack.Metadata, response, approval.Width, approval.Height, token).ConfigureAwait(false);
                    }
                    else if (response.Count != 0 || ack.Metadata != default) throw new InvalidDataException("Unexpected acknowledgement.");
                    if (data.Count != 0)
                    {
                        if (first) firstFrameAcknowledged();
                        if (!confirmedOnPipe && AllowLoopbackForTests) DesktopChannelForTests?.Invoke(client);
                        confirmedOnPipe = true;
                        (current, previous) = (previous, current);
                        first = false;
                    }
                    sentStatus = state;
                    advertisedGrant = meta.Id;
                    pace.Restart();
                }
                // Even a static screen acknowledges input after the next short pulse.
                await Task.Delay(state == RemotePilotStatus.Granted ? 200 : 320, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            source?.Dispose();
            Array.Clear(current, 0, current.Length);
            Array.Clear(previous, 0, previous.Length);
        }
    }

    private static async Task ReceiveDesktopFramesAsync(Result result, TcpClient client, Stream stream,
        RemoteScreenPackets video, RemoteScreenPackets ack, RemoteInputViewer input,
        Func<RemoteScreenFrame, CancellationToken, Task> render, Action firstFrameReceived, Action firstFrameAcknowledged,
        CancellationToken ct)
    {
        var delta = new RemoteScreenDelta(result.Width, result.Height);
        var pixels = new byte[delta.Pixels];
        var frame = new RemoteScreenFrame(result.Width, result.Height, pixels);
        var first = true;
        var paintedGrant = Guid.Empty;
        try
        {
            while (true)
            {
                using var exchange = Deadline(ct, client, 14, out var token);
                var packet = await DesktopSocketIo(stream, () => video.ReadAsync(stream, token), token, ct).ConfigureAwait(false);
                var status = (RemotePilotStatus)video.Metadata.Kind;
                if ((status == RemotePilotStatus.Granted) != (video.Metadata.Id != Guid.Empty) ||
                    status is not (RemotePilotStatus.Granted or RemotePilotStatus.PausedInput or RemotePilotStatus.PausedDesktop
                        or RemotePilotStatus.AwaitingLocalResume or RemotePilotStatus.Ended))
                    throw new InvalidDataException("Trạng thái phiên điều khiển không hợp lệ.");
                if (status == RemotePilotStatus.Ended) throw new IOException("Phiên điều khiển đã kết thúc.");
                var hidden = status is RemotePilotStatus.PausedDesktop or RemotePilotStatus.AwaitingLocalResume;
                if (status == RemotePilotStatus.Granted && video.Metadata.Id != paintedGrant) first = true;
                if (status != RemotePilotStatus.Granted) input.Mark(status, Guid.Empty);
                if (hidden)
                {
                    if (packet.Count != 0) throw new InvalidDataException("Không nhận hình ảnh từ màn hình bảo mật.");
                    Array.Clear(pixels, 0, pixels.Length);
                    first = true;
                }
                else if (packet.Count != 0)
                {
                    delta.Apply(packet, pixels, first);
                    token.ThrowIfCancellationRequested();
                    // The authenticated full picture has been decoded. Resume the ordinary painting state
                    // before handing it off, while the view still gates input on a freshly painted picture.
                    if (status == RemotePilotStatus.Granted) input.Mark(status, video.Metadata.Id);
                    await render(frame, token).ConfigureAwait(false); // Render and native errors are not link drops.
                    if (first) firstFrameReceived();
                }
                else if (first) throw new InvalidDataException("Thiếu ảnh màn hình đầu tiên.");
                else if (status == RemotePilotStatus.Granted) input.Mark(status, video.Metadata.Id);

                var reply = input.Take();
                await DesktopSocketIo(stream, () => ack.WriteAsync(stream, RemoteInputWire.Encode(reply), token,
                    meta: new((byte)reply.Operation, reply.Grant)), token, ct).ConfigureAwait(false);
                if (first && packet.Count != 0) { firstFrameAcknowledged(); first = false; }
                paintedGrant = video.Metadata.Id;
                if (reply.Operation == RemotePilotOperation.Stop) return;
            }
        }
        finally { Array.Clear(pixels, 0, pixels.Length); }
    }
}
