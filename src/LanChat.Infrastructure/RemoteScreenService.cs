using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using LanChat.Application;
using Microsoft.Extensions.Logging;

namespace LanChat.Infrastructure;

internal sealed partial class RemoteScreenService(NodeOptions options, ChatStore store, WireProtocol wire, ClusterTls tls,
    FaultInjection faults, ILogger<RemoteScreenService> logger) : IRemoteScreenService
{
    internal const string RequestType = "ScreenViewV1", PilotType = "ScreenInputPilotV1", DesktopType = "ScreenDesktopPilotV2";
    private static string Mode(string value, bool pilot, bool desktop) => desktop ? "desktop-v2/" + value : pilot ? "pilot/" + value : value;
    private const string ChallengeType = "ScreenViewV1Challenge", ProofType = "ScreenViewV1Proof", ResultType = "ScreenViewV1Result";
    internal const int VideoBytesPerSecond = 2 * 1024 * 1024;
    private const uint Video = 0x53435231, Ack = 0x41434B31;
    private static readonly ArraySegment<byte> Empty = new(Array.Empty<byte>());
    private readonly SemaphoreSlim _slot = new(1);
    private readonly object _gate = new();
    private ChatStore DesktopStore => store;
    private WireProtocol DesktopWire => wire;
    private ClusterTls DesktopTls => tls;
    private Func<RemoteScreenOffer, CancellationToken, Task<RemoteScreenApproval?>>? _listener;
    private Func<RemoteScreenOffer, bool>? _mayOffer;
    private readonly Dictionary<IPAddress, int> _handshakes = new();
    private readonly Queue<(Guid Peer, long At)> _recentOffers = new();
    private int _handshakeCount;
    private const int MaximumHandshakes = 4, MaximumHandshakesPerAddress = 2, MaximumOffersPerWindow = 4;
    private static readonly long OfferWindow = Stopwatch.Frequency * 10;
    // Internal synthetic peer tests only; no production setting or relay enables loopback.
    internal bool AllowLoopbackForTests { get; set; }

    private sealed record Hello(Guid Conversation, Guid Viewer, Guid ViewerUser, Guid Owner, Guid OwnerUser);
    private sealed record Session(Hello Hello, Guid Request, Guid Nonce);
    private sealed record Result(Session Session, bool Accepted, int Width, int Height, string? Key);
    private sealed record DesktopResult(Result Screen, byte[]? Salt);
    private sealed record Signed<T>(T Body, string Signature);
    private sealed class Subscription(Action action) : IDisposable
    {
        private Action? _action = action;
        public void Dispose() => Interlocked.Exchange(ref _action, null)?.Invoke();
    }

    public IDisposable Listen(Func<RemoteScreenOffer, CancellationToken, Task<RemoteScreenApproval?>> consent,
        Func<RemoteScreenOffer, bool>? mayOffer = null)
    {
        lock (_gate)
        {
            if (_listener is not null) throw new InvalidOperationException("A local screen-share listener is already active.");
            _listener = consent;
            _mayOffer = mayOffer;
        }
        return new Subscription(() =>
        {
            lock (_gate)
            {
                if (!ReferenceEquals(_listener, consent)) return;
                _listener = null;
                _mayOffer = null;
            }
        });
    }

    private bool TryStartHandshake(IPAddress address)
    {
        lock (_gate)
        {
            _handshakes.TryGetValue(address, out var current);
            if (_handshakeCount >= MaximumHandshakes || current >= MaximumHandshakesPerAddress) return false;
            _handshakes[address] = current + 1;
            _handshakeCount++;
            return true;
        }
    }

    private void EndHandshake(IPAddress address)
    {
        lock (_gate)
        {
            var remaining = _handshakes[address] - 1;
            if (remaining == 0) _handshakes.Remove(address);
            else _handshakes[address] = remaining;
            _handshakeCount--;
        }
    }

    private bool TryRecordOffer(Guid peer, Func<RemoteScreenOffer, CancellationToken, Task<RemoteScreenApproval?>> listener)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_listener, listener)) return false;
            var now = Stopwatch.GetTimestamp();
            while (_recentOffers.Count != 0 && now - _recentOffers.Peek().At >= OfferWindow)
                _recentOffers.Dequeue();
            if (_recentOffers.Count >= MaximumOffersPerWindow || _recentOffers.Any(item => item.Peer == peer))
                return false;
            _recentOffers.Enqueue((peer, now));
            return true;
        }
    }

    internal async Task ServeAsync(TcpClient client, Stream stream, NetworkEnvelope request, CancellationToken ct)
    {
        try
        {
            if (request.MessageType == DesktopResumeType)
                await ServeDesktopResumeAsync(client, stream, request, ct).ConfigureAwait(false);
            else await ServeCoreAsync(client, stream, request, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsTransferFailure(ex) || ex is InvalidOperationException or ArgumentException or JsonException)
        { if (!ct.IsCancellationRequested) logger.LogDebug("Screen view ended: {ErrorType}", ex.GetType().Name); }
    }

    private async Task ServeCoreAsync(TcpClient client, Stream stream, NetworkEnvelope request, CancellationToken ct)
    {
        if (!IsLocalSocket(client) || client.Client.RemoteEndPoint is not IPEndPoint remote) return;
        var desktop = request.MessageType == DesktopType;
        var pilot = desktop || request.MessageType == PilotType;
        client.NoDelay = true;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var abort = lifetime.Token.Register(client.Close);
        ChatStore.ScreenPeer peer;
        Session session;
        NetworkEnvelope proof;
        if (!TryStartHandshake(remote.Address)) return;
        try
        {
            var hello = WireProtocol.Payload<Hello>(request);
            peer = store.RemoteScreenPeer(hello.Conversation, lifetime.Token);
            if (hello.Owner != peer.LocalNode || hello.OwnerUser != peer.LocalUser || hello.Viewer != peer.Node ||
                hello.ViewerUser != peer.User || request.SourceNodeId != peer.Node) return;
            session = new Session(hello, request.RequestId, Guid.NewGuid());
            using var proofTime = Deadline(lifetime.Token, client, 6, out var proofCt);
            await WriteAsync(stream, peer.LocalNode, ChallengeType, request.RequestId, Sign(Mode("challenge", pilot, desktop), session), proofCt).ConfigureAwait(false);
            proof = await wire.ReadTcpRequestAsync(stream, peer.LocalNode, proofCt).ConfigureAwait(false);
            if (proof.MessageType != ProofType || proof.SourceNodeId != peer.Node ||
                Verify<Session>(Mode("proof", pilot, desktop), proof, peer.Keys) != session) return;
        }
        finally { EndHandshake(remote.Address); }

        var offer = new RemoteScreenOffer(session.Hello.Conversation, peer.Node, peer.Name, pilot, desktop,
            desktop ? DesktopBinding(session.Hello.Conversation, peer) : null);
        Func<RemoteScreenOffer, CancellationToken, Task<RemoteScreenApproval?>>? listener;
        Func<RemoteScreenOffer, bool>? mayOffer;
        lock (_gate) { listener = _listener; mayOffer = _mayOffer; }

        async Task DeclineAsync()
        {
            using var denyTime = Deadline(lifetime.Token, client, 3, out var denyCt);
            await WriteResultAsync(new Result(session, false, 0, 0, null), desktop, null, pilot, stream,
                peer.LocalNode, proof.RequestId, denyCt).ConfigureAwait(false);
        }

        if (listener is null || mayOffer?.Invoke(offer) == false || !_slot.Wait(0, lifetime.Token))
        {
            await DeclineAsync().ConfigureAwait(false);
            return;
        }
        try
        {
            try
            {
                // Only a pinned, authenticated peer with a still-valid local offer uses this admission budget.
                if (mayOffer?.Invoke(offer) == false || !TryRecordOffer(peer.Node, listener))
                {
                    await DeclineAsync().ConfigureAwait(false);
                    return;
                }

                // The viewer sends nothing while consent is pending. EOF closes the prompt; a byte must arrive only after acceptance below.
                var keep = new byte[1];
                var viewerWaiting = WaitForViewerByte(stream, keep, lifetime);
                using var consent = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                consent.CancelAfter(TimeSpan.FromSeconds(35));
                using var approval = await listener(offer, consent.Token).ConfigureAwait(false);
                lifetime.Token.ThrowIfCancellationRequested();
                if (approval is null || consent.IsCancellationRequested || approval.Stop.IsCancellationRequested)
                {
                    await DeclineAsync().ConfigureAwait(false);
                    return;
                }
                if (viewerWaiting.IsCompleted || !RemoteScreenDelta.Valid(approval.Width, approval.Height)) return;
                if (desktop && (approval.OpenDesktop is null || !RemoteDesktopSession.ValidDuration(approval.DesktopMinutes) ||
                    (approval.DesktopSalt is null) != (approval.DesktopVerifier is null) ||
                    approval.DesktopSalt is { Length: not RemoteDesktopSession.SaltBytes } ||
                    approval.DesktopVerifier is { Length: not RemoteDesktopSession.VerifierBytes })) return;
                if (desktop && approval.DesktopMinutes > 0) lifetime.CancelAfter(TimeSpan.FromMinutes(approval.DesktopMinutes));

                using var stop = approval.Stop.Register(lifetime.Cancel);
                byte[] key = FrameworkIO.RandomBytes(DeviceIdentity.KeyBytes);
                try
                {
                    var sealedKey = DeviceIdentity.Seal(key, [(peer.User, peer.Keys)], JsonSerializer.SerializeToUtf8Bytes(session));
                    // A password-protected, already approved offer must allow local PBKDF2 to
                    // finish on slower Windows machines. The subsequent proof I/O remains at five seconds.
                    var readyBudget = desktop && approval.DesktopVerifier is not null ? 20 : 8;
                    using (var readyTime = Deadline(lifetime.Token, client, readyBudget, out var readyCt))
                    {
                        await WriteResultAsync(new Result(session, true, approval.Width, approval.Height, sealedKey),
                            desktop, approval.DesktopSalt, pilot, stream, peer.LocalNode, proof.RequestId, readyCt).ConfigureAwait(false);
                        if (!await viewerWaiting.ConfigureAwait(false) || keep[0] != 1) return;
                        readyCt.ThrowIfCancellationRequested();
                    }
                    using var video = new RemoteScreenPackets(key, Video, RemoteScreenDelta.MaxPacket, pilot, desktop);
                    using var ack = new RemoteScreenPackets(key, Ack, pilot ? RemoteInputWire.Maximum : 0, pilot, desktop);
                    // An authenticated acknowledgement is mandatory before we construct or call the source.
                    using (var check = Deadline(lifetime.Token, client, 5, out var readyCt))
                    {
                        var ready = await ack.ReadAsync(stream, readyCt).ConfigureAwait(false);
                        if (ack.Metadata != default) return;
                        if (desktop && approval.DesktopVerifier is { } verifier)
                        {
                            try { if (!RemoteDesktopAuthentication.Verify(key, session.Nonce, verifier, ready)) return; }
                            finally { Array.Clear(verifier, 0, verifier.Length); }
                        }
                        else if (ready.Count != 0) return;
                    }
                    lifetime.Token.ThrowIfCancellationRequested();
                    if (desktop)
                        await RunDesktopHostAsync(session, peer, approval, client, stream, video, ack, key, lifetime).ConfigureAwait(false);
                    else
                    {
                        using var source = approval.Open();
                        using var control = pilot ? new RemoteInputOwner(approval.AskToControl, lifetime.Token) : null;
                        await SendFramesAsync(source, stream, video, ack, approval.Width, approval.Height, client, control, lifetime.Token).ConfigureAwait(false);
                    }
                }
                finally { Array.Clear(key, 0, key.Length); }
            }
            finally { lifetime.Cancel(); }
        }
        finally { _slot.Release(); }
    }

    public Task ViewAsync(Guid conversationId, Func<RemoteScreenFrame, CancellationToken, Task> render, CancellationToken cancellationToken) =>
        ViewCoreAsync(conversationId, render, null, null, cancellationToken);

    public Task ViewPilotAsync(Guid conversationId, Func<RemoteScreenFrame, CancellationToken, Task> render, RemoteInputViewer input, CancellationToken cancellationToken) =>
        input is { Desktop: false } ? ViewCoreAsync(conversationId, render, input, null, cancellationToken) :
        throw new ArgumentException("Expected a Notepad pilot viewer.", nameof(input));

    public Task<RemoteDesktopPeer> GetDesktopPeerAsync(Guid conversationId, CancellationToken cancellationToken) =>
        Task.Run(() =>
        {
            var peer = store.RemoteScreenPeer(conversationId, cancellationToken);
            return new RemoteDesktopPeer(peer.Node, DesktopBinding(conversationId, peer));
        }, cancellationToken);

    private string DesktopBinding(Guid conversation, ChatStore.ScreenPeer peer)
    {
        using var hash = SHA256.Create();
        return Convert.ToBase64String(hash.ComputeHash(JsonSerializer.SerializeToUtf8Bytes(
            new { options.ClusterId, Conversation = conversation, peer.LocalNode, peer.LocalUser, peer.Node, peer.User, peer.Keys })));
    }

    public Task ViewDesktopAsync(Guid conversationId, Func<RemoteScreenFrame, CancellationToken, Task> render, RemoteInputViewer input,
        byte[]? password, CancellationToken cancellationToken) =>
        input is { Desktop: true } && RemoteDesktopSession.ValidPassword(password)
            ? ViewCoreAsync(conversationId, render, input, password, cancellationToken)
            : throw new ArgumentException("Invalid desktop session options.");

    private async Task ViewCoreAsync(Guid conversationId, Func<RemoteScreenFrame, CancellationToken, Task> render,
        RemoteInputViewer? input, byte[]? password, CancellationToken cancellationToken)
    {
        var pilot = input is not null;
        var desktop = input?.Desktop == true;
        if (!_slot.Wait(0, cancellationToken)) throw new InvalidOperationException("LanChat đang có một yêu cầu hoặc phiên xem màn hình.");
        try
        {
            var peer = store.RemoteScreenPeer(conversationId, cancellationToken);
            var preferred = (await store.GetPeerEndpointsAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault(p => p.NodeId == peer.Node)
                ?? throw new IOException("Máy bên kia chưa kết nối.");
            faults.ThrowIfBlocked(peer.Node);
            using var channel = await OpenInitialChannelAsync(peer, preferred, conversationId, pilot, desktop, cancellationToken).ConfigureAwait(false);
            var client = channel.Client;
            var stream = channel.Stream;
            var session = channel.Session;
            using var abort = cancellationToken.Register(client.Close);
            var proofId = Guid.NewGuid();
            Result result;
            byte[]? salt = null;
            using (var resultTime = Deadline(cancellationToken, client, 42, out var resultCt))
            {
                await WriteAsync(stream, peer.LocalNode, ProofType, proofId, Sign(Mode("proof", pilot, desktop), session), resultCt).ConfigureAwait(false);
                var ready = await wire.ReadTcpResponseAsync(stream, peer.LocalNode, proofId, ResultType, resultCt, peer.Node).ConfigureAwait(false);
                if (desktop)
                {
                    var reply = Verify<DesktopResult>(Mode("result", pilot, true), ready, peer.Keys);
                    result = reply.Screen ?? throw new InvalidDataException("Missing desktop session result.");
                    salt = reply.Salt;
                }
                else result = Verify<Result>(Mode("result", pilot, false), ready, peer.Keys);
            }
            if (result.Session != session) throw new InvalidDataException("Phản hồi thuộc một phiên khác.");
            if (!result.Accepted) throw new IOException("Máy bên kia chưa đồng ý chia sẻ màn hình.");
            if (salt is { Length: not RemoteDesktopSession.SaltBytes }) throw new InvalidDataException("Invalid password salt.");
            if (salt is not null && password is null) throw new IOException("Phiên điều khiển cần mật khẩu do người bên kia cấp.");
            if (desktop && salt is null && password is not null)
                throw new IOException("Máy chia sẻ không yêu cầu mật khẩu. Kiểm tra lại trước khi kết nối.");
            if (!RemoteScreenDelta.Valid(result.Width, result.Height) || result.Key is null)
                throw new InvalidDataException("Thông tin phiên chia sẻ không hợp lệ.");
            var key = store.OpenRemoteScreenKey(result.Key, peer.LocalUser, JsonSerializer.SerializeToUtf8Bytes(session))
                ?? throw new InvalidDataException("Không mở được khóa của phiên chia sẻ.");
            try
            {
                if (key.Length != DeviceIdentity.KeyBytes) throw new InvalidDataException("Khóa của phiên chia sẻ không hợp lệ.");
                using var video = new RemoteScreenPackets(key, Video, RemoteScreenDelta.MaxPacket, pilot, desktop);
                using var ack = new RemoteScreenPackets(key, Ack, pilot ? RemoteInputWire.Maximum : 0, pilot, desktop);
                byte[]? proof = null;
                try
                {
                    if (salt is not null)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var verifier = RemoteDesktopAuthentication.Derive(password!, salt);
                        try { proof = RemoteDesktopAuthentication.Prove(key, session.Nonce, verifier); }
                        finally { Array.Clear(verifier, 0, verifier.Length); }
                        Array.Clear(password!, 0, password!.Length);
                        password = null;
                    }
                    // The owner already bounds the time from its result to the first ready byte.
                    // Do the local KDF inside that budget, before starting the separate ACK I/O deadline.
                    cancellationToken.ThrowIfCancellationRequested();
                    using var readyTime = Deadline(cancellationToken, client, 5, out var readyCt);
                    await stream.WriteAsync(new byte[] { 1 }, 0, 1, readyCt).ConfigureAwait(false);
                    await ack.WriteAsync(stream, proof is null ? Empty : new ArraySegment<byte>(proof), readyCt).ConfigureAwait(false);
                }
                finally
                {
                    if (proof is not null) Array.Clear(proof, 0, proof.Length);
                }
                if (desktop)
                {
                    await RunDesktopViewerAsync(session, peer, result, channel.Endpoint, client, stream, video, ack, key,
                        input!, render, cancellationToken).ConfigureAwait(false);
                    return;
                }
                var delta = new RemoteScreenDelta(result.Width, result.Height);
                var pixels = new byte[delta.Pixels];
                var frame = new RemoteScreenFrame(result.Width, result.Height, pixels);
                var first = true;
                try
                {
                    while (true)
                    {
                        using var exchange = Deadline(cancellationToken, client, 17, out var token);
                        var packet = await video.ReadAsync(stream, token).ConfigureAwait(false);
                        if (packet.Count != 0)
                        {
                            delta.Apply(packet, pixels, first);
                            token.ThrowIfCancellationRequested();
                            await render(frame, token).ConfigureAwait(false); // Do not acknowledge until the UI consumes the reusable frame.
                            first = false;
                        }
                        else if (first) throw new InvalidDataException("Thiếu ảnh màn hình đầu tiên.");
                        if (input is null) await ack.WriteAsync(stream, Empty, token).ConfigureAwait(false);
                        else
                        {
                            var status = (RemotePilotStatus)video.Metadata.Kind;
                            if (status > RemotePilotStatus.Ended || (status == RemotePilotStatus.Granted) != (video.Metadata.Id != Guid.Empty))
                                throw new InvalidDataException("Trạng thái phiên thao tác không hợp lệ.");
                            input.Mark(status, video.Metadata.Id);
                            var reply = input.Take();
                            await ack.WriteAsync(stream, RemoteInputWire.Encode(reply), token, meta: new((byte)reply.Operation, reply.Grant)).ConfigureAwait(false);
                        }
                    }
                }
                finally { Array.Clear(pixels, 0, pixels.Length); }
            }
            finally { Array.Clear(key, 0, key.Length); }
        }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested && IsTransferFailure(ex))
        { throw new OperationCanceledException(cancellationToken); }
        finally
        {
            if (password is not null) Array.Clear(password, 0, password.Length);
            _slot.Release();
        }
    }

    private async Task SendFramesAsync(IRemoteScreenSource source, Stream stream, RemoteScreenPackets video, RemoteScreenPackets ack,
        int width, int height, TcpClient client, RemoteInputOwner? control, CancellationToken ct)
    {
        var delta = new RemoteScreenDelta(width, height);
        var current = new byte[delta.Pixels];
        var previous = new byte[delta.Pixels];
        var first = true;
        var last = Stopwatch.StartNew();
        using var encoder = new RemoteScreenDelta.Encoder(delta);
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                source.Capture(current);
                ct.ThrowIfCancellationRequested();
                var data = encoder.Encode(current, first ? null : previous);
                ct.ThrowIfCancellationRequested();
                var status = control?.Status() ?? default;
                var fast = status.Kind is (byte)RemotePilotStatus.Waiting or (byte)RemotePilotStatus.Granted;
                if (data.Count != 0 || last.ElapsedMilliseconds >= (control is null ? 2500 : fast ? 200 : 500))
                {
                    using var exchange = Deadline(ct, client, 15, out var exchangeToken);
                    await video.WriteAsync(stream, data, exchangeToken, VideoBytesPerSecond, status).ConfigureAwait(false);
                    var response = await ack.ReadAsync(stream, exchangeToken).ConfigureAwait(false);
                    if (control is not null && ack.Metadata.Kind != 0)
                    {
                        if (!IsLocalSocket(client)) throw new IOException("Kết nối không còn thuộc LAN trực tiếp đã xác minh.");
                        await control.ReceiveAsync(ack.Metadata, response, width, height, exchangeToken).ConfigureAwait(false);
                    }
                    else if (response.Count != 0 || ack.Metadata != default) throw new InvalidDataException("Unexpected acknowledgement.");
                    last.Restart();
                    if (data.Count != 0) { (current, previous) = (previous, current); first = false; }
                }
                // At most 5 capture attempts per second on changing content and 2 on a steady screen.
                await Task.Delay(data.Count == 0 && !fast ? 500 : 200, ct).ConfigureAwait(false);
            }
        }
        finally { Array.Clear(current, 0, current.Length); Array.Clear(previous, 0, previous.Length); }
    }

    private Task WriteResultAsync(Result result, bool desktop, byte[]? salt, bool pilot,
        Stream stream, Guid node, Guid id, CancellationToken ct) => desktop
        ? WriteAsync(stream, node, ResultType, id, Sign(Mode("result", pilot, true), new DesktopResult(result, salt)), ct)
        : WriteAsync(stream, node, ResultType, id, Sign(Mode("result", pilot, false), result), ct);

    private static async Task<bool> WaitForViewerByte(Stream stream, byte[] b, CancellationTokenSource lifetime)
    {
        try
        {
            if (await stream.ReadAsync(b, 0, 1, lifetime.Token).ConfigureAwait(false) == 1) return true;
        }
        catch (Exception ex) when (IsTransferFailure(ex)) { }
        try { lifetime.Cancel(); } catch (ObjectDisposedException) { }
        return false;
    }

    private static CancellationTokenSource Deadline(CancellationToken ct, TcpClient client, int seconds, out CancellationToken token)
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        token = timeout.Token;
        token.Register(client.Close);
        timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
        return timeout;
    }

    private sealed record InitialScreenChannel(PeerEndpoint Endpoint, TcpClient Client, Stream Stream, Session Session) : IDisposable
    {
        public void Dispose()
        {
            try { Client.Close(); }
            finally { Stream.Dispose(); }
        }
    }

    private async Task<InitialScreenChannel> OpenInitialChannelAsync(ChatStore.ScreenPeer peer, PeerEndpoint preferred,
        Guid conversation, bool pilot, bool desktop, CancellationToken cancellationToken)
    {
        // Stored routes are hints until a signed fresh challenge proves the selected pinned device.
        var candidates = store.GetAlternatePeerEndpoints(preferred, cancellationToken).Prepend(preferred)
            .Where(p => p.NodeId == peer.Node && p.Port is >= 1024 and <= 65535 &&
                IPAddress.TryParse(p.Address, out var address) && IsLanAddress(address))
            .Distinct().Take(3).ToArray();
        var hello = new Hello(conversation, peer.LocalNode, peer.LocalUser, peer.Node, peer.User);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(10));
        var reachedTls = false;
        Exception? last = null;
        foreach (var candidate in candidates)
        {
            if (budget.IsCancellationRequested) break;
            var client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
            Stream? stream = null;
            try
            {
                using var attempt = Deadline(budget.Token, client, 3, out var token);
                stream = await ConnectAsync(client, candidate, token).ConfigureAwait(false);
                reachedTls = true;
                var id = Guid.NewGuid();
                await WriteAsync(stream, peer.LocalNode, desktop ? DesktopType : pilot ? PilotType : RequestType,
                    id, hello, token).ConfigureAwait(false);
                var challenge = await wire.ReadTcpResponseAsync(stream, peer.LocalNode, id, ChallengeType, token, peer.Node).ConfigureAwait(false);
                var session = Verify<Session>(Mode("challenge", pilot, desktop), challenge, peer.Keys);
                if (session.Hello != hello || session.Request != id || session.Nonce == Guid.Empty)
                    throw new InvalidDataException("Phiên chia sẻ không thuộc thiết bị đã chọn.");
                token.ThrowIfCancellationRequested();
                // The caller sends proof only after it owns this one channel; never retry consent on another route.
                var connected = new InitialScreenChannel(candidate, client, stream, session);
                stream = null;
                client = null!;
                return connected;
            }
            catch (Exception ex) when (IsTransferFailure(ex) || ex is FormatException or JsonException)
            { last = ex; }
            finally
            {
                if (client is not null)
                {
                    client.Close();
                    stream?.Dispose();
                }
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (desktop && reachedTls)
            throw new IOException("Không nhận được xác minh điều khiển từ thiết bị đã chọn. Kể cả khi cùng số phiên bản, hãy kiểm tra hai máy đã cài cùng bản build hỗ trợ điều khiển. LanChat không tự hạ cấp sang chế độ khác.", last);
        throw new IOException("Không tìm được kết nối LAN trực tiếp đã xác minh đến thiết bị đã chọn.", last);
    }

    private async Task<Stream> ConnectAsync(TcpClient client, PeerEndpoint peer, CancellationToken ct)
    {
        if (!IPAddress.TryParse(peer.Address, out var address) || !IsLanAddress(address))
            throw new IOException("Chỉ xem màn hình giữa hai máy cùng mạng LAN trực tiếp.");
        using var deadline = Deadline(ct, client, 6, out var token);
        await client.ConnectAsync(address, peer.Port, token).ConfigureAwait(false);
        if (!IsLocalSocket(client)) throw new IOException("Đường kết nối hiện tại không thuộc mạng LAN trực tiếp.");
        return await tls.ConnectObservedAsync(client.GetStream(), token).ConfigureAwait(false);
    }

    internal static bool SubnetContains(IPAddress local, IPAddress remote, IPAddress mask)
    {
        if (local.AddressFamily != AddressFamily.InterNetwork || remote.AddressFamily != AddressFamily.InterNetwork ||
            mask.AddressFamily != AddressFamily.InterNetwork || local.Equals(IPAddress.Any) || remote.Equals(IPAddress.Any)) return false;
        if (IPAddress.IsLoopback(local) || IPAddress.IsLoopback(remote))
            return IPAddress.IsLoopback(local) && IPAddress.IsLoopback(remote);
        var a = local.GetAddressBytes(); var b = remote.GetAddressBytes(); var m = mask.GetAddressBytes();
        if (b[0] >= 224 || b[0] == 0 || m.All(o => o == 0)) return false;
        for (var i = 0; i < 4; i++)
            if ((a[i] & m[i]) != (b[i] & m[i])) return false;
        return true;
    }

    private static IEnumerable<(IPAddress Address, IPAddress Mask)> LocalSubnets() =>
        NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType is not
                (NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp or NetworkInterfaceType.Loopback))
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork && a.IPv4Mask is not null)
            .Select(a => (a.Address, a.IPv4Mask));

    private bool IsLanAddress(IPAddress remote) => (AllowLoopbackForTests && IPAddress.IsLoopback(remote)) ||
        LocalSubnets().Any(x => SubnetContains(x.Address, remote, x.Mask));

    private bool IsLocalSocket(TcpClient client)
    {
        if (client.Client.LocalEndPoint is not IPEndPoint local || client.Client.RemoteEndPoint is not IPEndPoint remote) return false;
        return (AllowLoopbackForTests && IPAddress.IsLoopback(local.Address) && IPAddress.IsLoopback(remote.Address)) ||
            LocalSubnets().Any(x => x.Address.Equals(local.Address) && SubnetContains(x.Address, remote.Address, x.Mask));
    }

    private Task WriteAsync<T>(Stream stream, Guid node, string type, Guid id, T body, CancellationToken ct) =>
        WireProtocol.WriteAsync(stream, wire.Encode(node, type, body, id), ct);
    private Signed<T> Sign<T>(string purpose, T value) => new(value, store.SignRemoteScreen(purpose, value));
    private T Verify<T>(string purpose, NetworkEnvelope envelope, DevicePublicKeys keys)
    {
        var signed = WireProtocol.Payload<Signed<T>>(envelope);
        if (signed.Body is null || string.IsNullOrWhiteSpace(signed.Signature)) throw new InvalidDataException("Missing remote-screen signature.");
        DeviceIdentity.Verify(options.ClusterId, "remote-screen-v1/" + purpose, signed.Body, keys, signed.Signature);
        return signed.Body;
    }

    private static bool IsTransferFailure(Exception ex) => ex is
        IOException or InvalidDataException or SocketException or OperationCanceledException or ObjectDisposedException or CryptographicException
        or System.Security.Authentication.AuthenticationException or NetworkInformationException;
}
