using System.Net.Security;
using System.Runtime.CompilerServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using LanChat.Application;

namespace LanChat.Infrastructure;

public sealed class ClusterTls : IDisposable
{
    private readonly X509Certificate2 _certificate;
    private readonly byte[] _fingerprint;
    private static readonly ConditionalWeakTable<SslStream, TlsReadTrackingStream> TrackedTransport = new();
    public ClusterTls(NodeOptions options)
    {
        if (options.TlsCertificatePfx.Length == 0) throw new InvalidOperationException("Cần nâng cấp mã tham gia để bật kết nối mã hóa.");
        // Schannel requires a key-container-backed private key on Windows for server credentials.
        _certificate = X509CertificateLoader.LoadPkcs12(options.TlsCertificatePfx, null,
            X509KeyStorageFlags.UserKeySet);
        if (!_certificate.HasPrivateKey) throw new InvalidDataException("Chứng chỉ cluster thiếu khóa riêng.");
        _fingerprint = FrameworkIO.Hash(_certificate.RawData);
    }
    public static byte[] CreateCertificate(Guid cluster)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN=LanChat-{cluster:N}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));
        return cert.Export(X509ContentType.Pfx);
    }
    public Task<SslStream> ConnectAsync(Stream stream, CancellationToken ct) => ConnectCoreAsync(stream, ct, false);

    internal Task<SslStream> ConnectObservedAsync(Stream stream, CancellationToken ct) => ConnectCoreAsync(stream, ct, true);

    private async Task<SslStream> ConnectCoreAsync(Stream stream, CancellationToken ct, bool observeEof)
    {
        var tracked = observeEof ? new TlsReadTrackingStream(stream) : null;
        var certificateRejected = false;
        var ssl = new SslStream(tracked ?? stream, false, (_, certificate, _, _) =>
        {
            var valid = certificate is not null && FrameworkIO.FixedEquals(_fingerprint, FrameworkIO.Hash(certificate.GetRawCertData()));
            certificateRejected |= !valid;
            return valid;
        });
        try
        {
            using var abort = ct.Register(() => stream.Dispose());
            await ssl.AuthenticateAsClientAsync("LanChat", null, SslProtocols.None, false).ConfigureAwait(false);
            ValidateSession(ssl, ct);
            if (tracked is not null) TrackedTransport.Add(ssl, tracked);
            return ssl;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && !certificateRejected && tracked?.Eof == true &&
            (ex is IOException or AuthenticationException))
        {
            ssl.Dispose();
            throw new TlsSocketEofException(ex);
        }
        catch { ssl.Dispose(); throw; }
    }
    public async Task<SslStream> AcceptAsync(Stream stream, CancellationToken ct)
    {
        // The listener learns the application request type only after TLS. Keep the
        // raw received-EOF signal so desktop sessions can distinguish it from TLS rejection.
        var tracked = new TlsReadTrackingStream(stream);
        var ssl = new SslStream(tracked, false);
        try
        {
            using var abort = ct.Register(() => stream.Dispose());
            await ssl.AuthenticateAsServerAsync(_certificate, false, SslProtocols.None, false).ConfigureAwait(false);
            ValidateSession(ssl, ct);
            TrackedTransport.Add(ssl, tracked);
            return ssl;
        }
        catch { ssl.Dispose(); throw; }
    }
    internal static bool ObservedTransportEof(Stream stream) =>
        stream is SslStream tls && TrackedTransport.TryGetValue(tls, out var raw) && raw.Eof;

    private static void ValidateSession(SslStream ssl, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (ssl.SslProtocol != SslProtocols.Tls12 && (int)ssl.SslProtocol != 12288)
            throw new AuthenticationException("LanChat yêu cầu TLS 1.2 trở lên.");
    }
    public void Dispose() => _certificate.Dispose();
}
