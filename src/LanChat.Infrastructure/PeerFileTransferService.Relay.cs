using LanChat.Application;

namespace LanChat.Infrastructure;

public sealed partial class PeerFileTransferService
{
    private static readonly TimeSpan RelaySearchAllowance = TimeSpan.FromSeconds(30);
    private readonly SemaphoreSlim _relaySlots = new(4);

    internal async Task RelayFileAsync(FileRelayRequest request, Guid requester, Stream destination, Guid localNodeId,
        Guid requestId, CancellationToken ct, Action? wroteBytes = null)
    {
        Task ReplyAsync(bool available) => WireProtocol.WriteAsync(destination,
            wire.Encode(localNodeId, "FileRelayResponse", new FileAvailability(available, available ? request.Length : 0), requestId), ct);

        if (request.Length is < 0 or > MaxFileSize || request.TransferId is not { Length: 64 } || !request.TransferId.All(Uri.IsHexDigit))
            throw new InvalidDataException("Yêu cầu chuyển tệp qua trung gian không hợp lệ.");

        if (!_relaySlots.Wait(0, ct))
        {
            await ReplyAsync(false).ConfigureAwait(false);
            return;
        }

        try
        {
            var peers = (await store.GetPeerEndpointsAsync(ct).ConfigureAwait(false)).Where(peer => peer.NodeId != requester).ToList();
            using var search = CancellationTokenSource.CreateLinkedTokenSource(ct);
            search.CancelAfter(SourceResponseTimeout(request.Length) + RelaySearchAllowance - TimeSpan.FromSeconds(5));
            DownloadSource? source;
            try
            {
                // Only ask for direct downloads, so relays never form a loop.
                source = await SelectDownloadSourceAsync(peers, request.Length, request.TransferId, false, null, search.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (search.IsCancellationRequested && !ct.IsCancellationRequested) { source = null; }

            using (source)
            {
                await ReplyAsync(source is not null).ConfigureAwait(false);
                wroteBytes?.Invoke();
                if (source is null) return;
                using var abort = ct.Register(() => source.Client.Close());
                await FileTransferCrypto.RelayAsync(source.Stream, destination, request.Length, source.Client.Close, ct, wroteBytes).ConfigureAwait(false);
            }
        }
        finally { _relaySlots.Release(); }
    }
}
