using System.Collections.Concurrent;
using System.Diagnostics;
using LanChat.Application;
using LanChat.Domain;

namespace LanChat.Infrastructure;

public sealed partial class ChatStore
{
    internal static readonly TimeSpan PeerPresenceWindow = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan PresenceWriteInterval = TimeSpan.FromSeconds(10);
    private readonly ConcurrentDictionary<Guid, long> _lastConnectionWrites = new();
    internal PeerPresenceState PeerPresence { get; } = new();

    internal event Action<Guid>? VerifiedPeerReturned;

    private readonly Dictionary<Guid, long> _awaitingDeliveryContact = new();
    internal void NoteMissedLiveSend(Guid nodeId)
    {
        lock (_awaitingDeliveryContact)
        {
            if (_awaitingDeliveryContact.Count >= 256 && !_awaitingDeliveryContact.ContainsKey(nodeId))
                _awaitingDeliveryContact.Remove(_awaitingDeliveryContact.OrderBy(pair => pair.Value).First().Key);
            _awaitingDeliveryContact[nodeId] = Stopwatch.GetTimestamp();
        }
    }

    private void RecordPeerContact(Guid nodeId, bool promoted = false)
    {
        var changed = PeerPresence.Record(nodeId, out var known);
        if (changed) SignalPeerDirectoryChange();
        bool missed;
        lock (_awaitingDeliveryContact) missed = _awaitingDeliveryContact.Remove(nodeId);
        if (missed || promoted || (known && changed)) VerifiedPeerReturned?.Invoke(nodeId);
    }

    internal void ReportExpiredPresence()
    {
        if (PeerPresence.ReportExpired()) SignalPeerDirectoryChange();
    }

    private void SignalPeerDirectoryChange()
    {
        Interlocked.Increment(ref _presenceRevision);
        PeerDirectoryChanged?.Invoke();
    }

    internal TimeSpan PeerContactAge(Guid nodeId) => PeerPresence.Read(nodeId) is { } sample
        ? PeerPresenceState.Age(sample.Timestamp, PeerPresence.Timestamp()) : TimeSpan.MaxValue;

    internal enum PeerObservation { Discovery, Connection, VerifiedAddress }

    public Task RememberPeerAsync(NodeInfoDto peer, string address, CancellationToken ct = default) =>
        ObservePeerAsync(peer, address, PeerObservation.VerifiedAddress, ct);

    internal async Task ObservePeerAsync(NodeInfoDto peer, string address, PeerObservation observation, CancellationToken ct)
    {
        bool promoted = false;
        var recorded = await WriteAsync(db =>
        {
            var local = db.Required<LocalSettings>();
            if (peer.NodeId == local.NodeId || peer.User?.Id == local.UserId) return Task.FromResult(false);
            promoted = UpsertPeer(db, peer, address, observation);
            return Task.FromResult(true);
        }, ct).ConfigureAwait(false);
        if (recorded && observation != PeerObservation.Discovery) RecordPeerContact(peer.NodeId, promoted);
    }

    private bool VerifyKnownPresenceIdentity(NodeInfoDto info, Guid expected, CancellationToken ct)
    {
        if (info.NodeId != expected || info.ProtocolVersion != NodeInfoDto.CurrentProtocol ||
            info.User is null || info.DeviceKeys is null)
            throw new InvalidDataException("Peer presence identity does not match.");

        using var db = database.Open(ct);
        using (var command = db.Command("SELECT t.UserId,t.EncryptionKey,t.SigningKey FROM TrustedDevices t " +
            "JOIN PeerNodes p ON p.NodeId=t.NodeId AND p.UserId=t.UserId WHERE t.NodeId=$0", expected))
        using (var reader = command.ExecuteReader())
        {
            if (!reader.Read()) return false;
            if (reader.GetGuid(0) != info.User.Id ||
                reader.GetString(1) != info.DeviceKeys.EncryptionKey || reader.GetString(2) != info.DeviceKeys.SigningKey)
                throw new InvalidDataException("Peer presence keys do not match the pinned device.");
        }
        DeviceIdentity.Verify(options.ClusterId, "discovery", info with { KeyProof = null }, info.DeviceKeys, info.KeyProof);
        return true;
    }

    internal Task ObservePresenceCallerAsync(NodeInfoDto caller, string address, CancellationToken ct)
    {
        if (caller.ServicePort is < 1024 or > 65535)
            throw new InvalidDataException("Peer presence port is invalid.");
        return VerifyKnownPresenceIdentity(caller, caller.NodeId, ct)
            ? NotePeerConnectionAsync(caller.NodeId, ct, routeHint: new(caller.NodeId, address, caller.ServicePort))
            : ObservePeerAsync(caller, address, PeerObservation.Connection, ct);
    }

    internal async Task VerifyPresenceReplyAsync(NodeInfoDto response, PeerEndpoint preferred, PeerEndpoint connected, CancellationToken ct)
    {
        if (!VerifyKnownPresenceIdentity(response, connected.NodeId, ct))
            throw new InvalidDataException("Peer presence response is not from a known device.");
        await NotePeerConnectionAsync(connected.NodeId, ct, preferred, connected).ConfigureAwait(false);
    }

    private bool UpsertPeer(ChatDbContext db, NodeInfoDto peer, string address, PeerObservation observation)
    {
        if (peer.ProtocolVersion != NodeInfoDto.CurrentProtocol || peer.User is null || peer.NodeId == Guid.Empty || peer.User.Id == Guid.Empty ||
            peer.ServicePort is < 1024 or > 65535 || string.IsNullOrWhiteSpace(peer.User.DisplayName) || peer.User.DisplayName.Length > 100)
            throw new InvalidDataException("Thông tin peer không hợp lệ.");

        VerifyPeerIdentity(db, peer);
        var now = DateTime.UtcNow.Ticks;
        var known = db.One<PeerNode>("NodeId=$0", peer.NodeId);
        var isNew = known is null;
        if (known is null)
        {
            known = new PeerNode { Id = AppIdentity.NewId(), NodeId = peer.NodeId, IPAddress = address, ServicePort = peer.ServicePort };
            db.Insert(known);
        }
        var addressChanged = observation == PeerObservation.VerifiedAddress && (known.IPAddress != address || known.ServicePort != peer.ServicePort);
        if (addressChanged)
        {
            known.IPAddress = address;
            known.ServicePort = peer.ServicePort;
        }
        var routeChanged = db.Scalar("SELECT EXISTS(SELECT 1 FROM PeerAddresses WHERE NodeId=$0 AND IPAddress=$1 AND ServicePort=$2)",
            peer.NodeId, address, peer.ServicePort) == 0;
        db.Execute("INSERT INTO PeerAddresses (NodeId,IPAddress,ServicePort,LastObservedTicks) VALUES ($0,$1,$2,$3) " +
            "ON CONFLICT (NodeId,IPAddress) DO UPDATE SET ServicePort=excluded.ServicePort,LastObservedTicks=excluded.LastObservedTicks",
            peer.NodeId, address, peer.ServicePort, now);
        var connected = observation != PeerObservation.Discovery;
        if (isNew || routeChanged || addressChanged) db.NotePresenceChange();
        if (connected) known.LastSeenTicks = PeerPresence.UtcTicks();
        known.UserId = peer.User.Id; known.DeviceName = peer.DeviceName;
        known.Role = peer.Role; known.Term = peer.Term; known.ApplicationVersion = peer.ApplicationVersion;

        var user = db.One<LocalUserProfile>("Id=$0", peer.User.Id);
        if (user is null) { user = new LocalUserProfile { Id = peer.User.Id }; db.Insert(user); }
        user.DisplayName = peer.User.DisplayName; user.FullName = peer.User.FullName; user.Nickname = peer.User.Nickname;
        user.Department = peer.User.Department; user.Position = peer.User.Position; user.Phone = peer.User.Phone; user.StatusMessage = peer.User.StatusMessage;
        return !isNew && addressChanged;
    }

    internal PeerEndpoint GetPreferredPeerEndpoint(PeerEndpoint peer, CancellationToken ct)
    {
        using var db = database.Open(ct);
        var known = db.One<PeerNode>("NodeId=$0", peer.NodeId);
        return known is null ? peer : new(known.NodeId, known.IPAddress, known.ServicePort);
    }

    internal PeerEndpoint[] GetAlternatePeerEndpoints(PeerEndpoint preferred, CancellationToken ct)
    {
        using var db = database.Open(ct);
        using var command = db.Command("SELECT IPAddress,ServicePort FROM PeerAddresses WHERE NodeId=$0 AND (IPAddress<>$1 OR ServicePort<>$2) " +
            "ORDER BY LastObservedTicks DESC,IPAddress LIMIT 4", preferred.NodeId, preferred.Address, preferred.Port);
        using var reader = command.ExecuteReader();
        var endpoints = new List<PeerEndpoint>();
        while (reader.Read()) endpoints.Add(new(preferred.NodeId, reader.GetString(0), reader.GetInt32(1)));
        return endpoints.ToArray();
    }

    internal PeerEndpoint[] GetActivePeerEndpoints(CancellationToken ct)
    {
        using var db = database.Open(ct);
        // Discovery-only routes may be tried for sync, but cannot make a contact online.
        const string hints = "NodeId IN (SELECT NodeId FROM PeerAddresses WHERE LastObservedTicks>=$0)";
        var cutoff = DateTime.UtcNow.Ticks - PeerPresenceWindow.Ticks;
        var active = PeerPresence.Active();
        if (active.Length == 0) return ReadPeerEndpoints(db, hints, cutoff);
        var ids = string.Join(",", Enumerable.Range(1, active.Length).Select(i => "$" + i));
        return ReadPeerEndpoints(db, hints + " OR NodeId IN (" + ids + ")", active.Cast<object>().Prepend(cutoff).ToArray());
    }

    internal PeerNode? GetSoleOnlinePeer(CancellationToken ct)
    {
        using var db = database.Open(ct);
        var active = PeerPresence.Active();
        return active.Length == 1 ? db.One<PeerNode>("NodeId=$0", active[0]) : null;
    }

    private static PeerEndpoint[] ReadPeerEndpoints(ChatDbContext db, string where, params object[] args) =>
        db.Rows<PeerNode>(where + " ORDER BY LastSeenTicks DESC", args).Select(x => new PeerEndpoint(x.NodeId, x.IPAddress, x.ServicePort)).ToArray();

    internal async Task NotePeerConnectionAsync(Guid nodeId, CancellationToken ct, PeerEndpoint? previous = null, PeerEndpoint? connected = null,
        PeerEndpoint? routeHint = null)
    {
        ct.ThrowIfCancellationRequested();
        // Verified traffic remains live even if a SQLite writer is replaying history.
        // Unknown cluster participants still cannot be promoted to a contact by a generic RPC.
        if (!PeerPresence.Read(nodeId).HasValue)
        {
            using var db = database.Open(ct);
            if (!db.Exists<PeerNode>("NodeId=$0", nodeId)) return;
        }
        RecordPeerContact(nodeId);

        var changedAddress = connected is not null && previous is not null && connected != previous;
        var newHint = false;
        if (routeHint is not null)
        {
            using var db = database.Open(ct);
            newHint = db.Scalar("SELECT EXISTS(SELECT 1 FROM PeerAddresses WHERE NodeId=$0 AND IPAddress=$1 AND ServicePort=$2)",
                nodeId, routeHint.Address, routeHint.Port) == 0;
        }
        if (!changedAddress && !newHint && _lastConnectionWrites.TryGetValue(nodeId, out var updated) && FrameworkIO.Elapsed(updated) < PresenceWriteInterval)
            return;
        // Persist the display history opportunistically, never hold a liveness response behind a
        // message/attachment transaction. A later contact can retry the non-essential write.
        if (!_write.Wait(0)) return;
        try
        {
            var promoted = false;
            var recorded = await WriteLockedAsync(db =>
            {
                var known = db.One<PeerNode>("NodeId=$0", nodeId);
                if (known is null) return Task.FromResult(false);
                if (!changedAddress && !newHint && _lastConnectionWrites.TryGetValue(nodeId, out var latest) && FrameworkIO.Elapsed(latest) < PresenceWriteInterval)
                    return Task.FromResult(false);

                known.LastSeenTicks = PeerPresence.UtcTicks();
                if (newHint)
                {
                    // Inbound reachability proves the caller is live, not that its listener can be dialed.
                    db.Execute("INSERT INTO PeerAddresses (NodeId,IPAddress,ServicePort,LastObservedTicks) VALUES ($0,$1,$2,$3) " +
                        "ON CONFLICT (NodeId,IPAddress) DO UPDATE SET ServicePort=excluded.ServicePort,LastObservedTicks=excluded.LastObservedTicks",
                        nodeId, routeHint!.Address, routeHint.Port, DateTime.UtcNow.Ticks);
                    db.NotePresenceChange();
                }
                if (changedAddress && known.IPAddress == previous!.Address && known.ServicePort == previous.Port)
                {
                    known.IPAddress = connected!.Address;
                    known.ServicePort = connected.Port;
                    promoted = true;
                    db.NotePresenceChange();
                }
                return Task.FromResult(true);
            }, ct).ConfigureAwait(false);
            if (recorded) _lastConnectionWrites[nodeId] = Stopwatch.GetTimestamp();
            if (promoted) VerifiedPeerReturned?.Invoke(nodeId);
        }
        finally { _write.Release(); }
    }
}
