using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace SpawnDev.RTC.Signaling;

/// <summary>
/// Reusable <see cref="ISignalingRoomHandler"/> that owns a pool of <see cref="IRTCPeerConnection"/>
/// instances - one per remote peer discovered in the room. Handles the offer/answer dance on the
/// caller's behalf and surfaces peer and data-channel events via .NET events, so a consumer can
/// be connected with minimal code.
///
/// Typical wiring:
/// <code>
/// var client = new TrackerSignalingClient(trackerUrl, peerId);
/// var handler = new RtcPeerConnectionRoomHandler(config);
/// handler.OnDataChannel += (ch, remotePeerId) => { ... };
/// client.Subscribe(RoomKey.FromString("lobby"), handler);
/// await client.AnnounceAsync(RoomKey.FromString("lobby"), new AnnounceOptions { Event = "started" });
/// </code>
///
/// The handler expects at least one data channel per peer. Override <see cref="DataChannelLabel"/>
/// to change the label used on outbound offers, or pre-create channels on the peer connection in
/// <see cref="OnPeerConnectionCreated"/> for finer control.
/// </summary>
public class RtcPeerConnectionRoomHandler : ISignalingRoomHandler, IDisposable
{
    private readonly RTCPeerConnectionConfig? _config;

    // offer-id (20 raw bytes, hex-keyed) → (pc, local dc, the timer that ends the wait for an answer)
    private readonly ConcurrentDictionary<string, (IRTCPeerConnection pc, IRTCDataChannel? dc, Timer expiry)> _pendingOffers = new();

    // remote peer id (hex) → the connection currently serving that peer
    private readonly ConcurrentDictionary<string, PeerEntry> _peers = new();

    // Serializes the glare tie-break. The offer/answer SDP work stays outside it.
    private readonly object _peersLock = new();

    /// <summary>
    /// One established connection to a remote peer, tagged with the offer id that produced it.
    /// The offer id is the glare tie-break key - see <see cref="TryInstallPeer"/>.
    /// </summary>
    private sealed class PeerEntry
    {
        public required IRTCPeerConnection Pc { get; init; }
        public required string OfferIdHex { get; init; }
        public required bool IsOurOffer { get; init; }
        public long Since { get; } = Environment.TickCount64;
        // No way to the other side found in this time, which is longer than one over a relay takes. Once there is a way, the handshake may take as long as it needs.
        public bool IsStuck => Environment.TickCount64 - Since > 7_000 && StateOf(Pc) is var state && state != "connected" && (state == "closed" || Pc.IceConnectionState is not ("connected" or "completed"));
    }

    // An app may have disposed the connection, and in a browser its state cannot be read then. Thrown from here, that would end the handling of a tracker's message.
    private static string StateOf(IRTCPeerConnection pc)
    {
        try { return pc.ConnectionState; } catch { return "closed"; }
    }

    private int _defaultOfferCount = 5;
    private bool _disposed;

    /// <summary>Data channel label used on offers this handler initiates. Defaults to <c>"data"</c>.</summary>
    public string DataChannelLabel { get; set; } = "data";

    /// <summary>Peer connection config (ICE servers, etc). Can be null for platform defaults.</summary>
    public RTCPeerConnectionConfig? Config => _config;

    /// <summary>
    /// Optional: supplies the config for EACH new peer connection, in place of <see cref="Config"/> (which is used when this is
    /// null or returns null). For settings that change over time, such as short-lived TURN credentials a tracker issues and
    /// refreshes: every connection made after a refresh gets the new ones.
    /// </summary>
    public Func<RTCPeerConnectionConfig?>? ConfigProvider { get; set; }

    /// <summary>
    /// How long an offer waits for its answer; then its connection is closed. Every announce makes new offers, and most of them are never answered:
    /// kept until <see cref="Dispose"/> (up to 2.5.22), they added up to hundreds of open connections within hours, and a browser page may have only
    /// about 500. Default: the 50 s after which <see cref="TrackerSignalingClient"/> does not accept the answer either.
    /// </summary>
    public TimeSpan OfferLifetime { get; set; } = TimeSpan.FromMilliseconds(TrackerSignalingClient.OfferTimeout);

    // Connections that were "disconnected" and lost their place in the room with it, also if they came back: until they are closed, by whomever.
    private readonly ConcurrentDictionary<IRTCPeerConnection, byte> _gone = new();

    private RTCPeerConnectionConfig? CurrentConfig() => ConfigProvider?.Invoke() ?? _config;

    /// <summary>
    /// Optional hook invoked right after an <see cref="IRTCPeerConnection"/> is created, before any
    /// offer/answer is generated. Caller can attach tracks, additional data channels, or event wiring.
    /// The <see cref="string"/> argument is the remote peer id (hex), or <see cref="string.Empty"/>
    /// for outbound offers whose remote peer id is not known yet.
    /// </summary>
    public Func<IRTCPeerConnection, string, Task>? OnPeerConnectionCreated { get; set; }

    /// <summary>Raised when a peer connection has a remote description set. Argument is remote peer id (hex).</summary>
    public event Action<IRTCPeerConnection, string>? OnPeerConnection;

    /// <summary>Raised for each data channel opened on a peer connection in this room (local or remote).</summary>
    public event Action<IRTCDataChannel, string>? OnDataChannel;

    /// <summary>
    /// The same as <see cref="OnDataChannel"/>, with the connection the channel belongs to. When the offers of two peers cross, a peer has two
    /// connections for a moment, and its id alone does not say which of them the channel came with. Use this one if you keep a state for each peer.
    /// </summary>
    public event Action<IRTCPeerConnection, IRTCDataChannel, string>? OnPeerDataChannel;

    /// <summary>
    /// Raised when this handler has closed a connection that serves no peer: its offer was not answered within <see cref="OfferLifetime"/>, the peer
    /// has another connection already, or an offer or answer could not be used. Forget what you keep for it: it is disposed after this event. Not
    /// raised by <see cref="Dispose"/>.
    /// </summary>
    public event Action<IRTCPeerConnection>? OnPeerConnectionDropped;

    /// <summary>
    /// Raised when a peer's connection state drops to <c>disconnected</c>, <c>failed</c>, or <c>closed</c>. A connection that is <c>failed</c> is closed after
    /// this event, and one that stays <c>disconnected</c> at the latest by <see cref="Dispose"/>.
    /// </summary>
    public event Action<string>? OnPeerDisconnected;

    /// <summary>
    /// Raised when the tracker says that a peer's connection to it has ended, with the peer's id (hex): its page was closed, most likely. Only a hint, see
    /// <see cref="ISignalingRoomHandler.PeerGone"/>. Subscribe before the first announce. Only SpawnDev.RTC.Server says it.
    /// </summary>
    public event Action<string>? OnPeerGone;

    /// <inheritdoc/>
    public virtual bool WantsPeerGone => OnPeerGone != null;

    /// <inheritdoc/>
    public virtual void PeerGone(byte[] remotePeerId) { if (!_disposed) OnPeerGone?.Invoke(Convert.ToHexString(remotePeerId).ToLowerInvariant()); }

    public RtcPeerConnectionRoomHandler(RTCPeerConnectionConfig? config = null)
    {
        _config = config;
    }

    /// <summary>Ask the tracker again soon while it counts more peers in the room than are connected, as after a first connection that failed (default). False: only with its regular announces.</summary>
    public bool AsksAgainSoon { get; set; } = true;

    /// <inheritdoc/>
    public virtual int Missing(int others) => AsksAgainSoon && !_disposed ? Math.Max(0, others - _peers.Values.Count(p => StateOf(p.Pc) == "connected")) : 0;

    /// <summary>Currently connected remote peer ids (hex).</summary>
    public IReadOnlyCollection<string> ConnectedPeers => _peers.Keys.ToArray();

    // ========================
    // ISignalingRoomHandler
    // ========================

    public virtual async Task<IReadOnlyList<SignalingOffer>> CreateOffersAsync(int count, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (count <= 0) count = _defaultOfferCount;

        // All at once: one after another, each waits for its own candidates, and a slow one makes the announce wait for all of them together.
        var offers = await Task.WhenAll(Enumerable.Range(0, count).Select(_ => CreateOfferAsync(ct))).ConfigureAwait(false);
        return offers.OfType<SignalingOffer>().ToList();
    }

    // Null when the handler was disposed meanwhile.
    private async Task<SignalingOffer?> CreateOfferAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var config = CurrentConfig();
        var pc = RTCPeerConnectionFactory.Create(config);
        try
        {
            var dc = pc.CreateDataChannel(DataChannelLabel);

            if (OnPeerConnectionCreated != null)
                await OnPeerConnectionCreated(pc, string.Empty).ConfigureAwait(false);

            var offer = await pc.CreateOffer().ConfigureAwait(false);
            await pc.SetLocalDescription(offer).ConfigureAwait(false);

            // The WebTorrent tracker protocol does not support trickle-ICE - the full SDP
            // (with candidates) must be in the announce payload. On Browser and most Desktop
            // stacks, CreateOffer returns before ICE gathering completes, so we must wait.
            var fullSdp = await pc.WaitForCandidatesAsync(config, ct: ct).ConfigureAwait(false) ?? offer.Sdp ?? "";

            var offerIdBytes = RandomNumberGenerator.GetBytes(20);
            var offerIdHex = Convert.ToHexString(offerIdBytes).ToLowerInvariant();

            var expiry = new Timer(_ => ExpireOffer(offerIdHex), null, Timeout.Infinite, Timeout.Infinite);
            _pendingOffers[offerIdHex] = (pc, dc, expiry);
            expiry.Change(OfferLifetime, Timeout.InfiniteTimeSpan); // only now: an earlier one would find nothing to end
            if (_disposed) { ExpireOffer(offerIdHex); return null; } // disposed while the addresses were gathered
            return new SignalingOffer(offerIdBytes, fullSdp);
        }
        catch
        {
            Drop(pc);
            throw;
        }
    }

    public virtual async Task<string?> HandleOfferAsync(byte[] remotePeerId, byte[] offerId, string offerSdp, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var remoteHex = Convert.ToHexString(remotePeerId).ToLowerInvariant();
        var offerIdHex = Convert.ToHexString(offerId).ToLowerInvariant();

        // Cheap pre-check so we don't build an answer we are only going to throw away.
        // TryInstallPeer re-decides authoritatively under the lock.
        if (_peers.TryGetValue(remoteHex, out var seen) && !seen.IsStuck) return null;

        var config = CurrentConfig();
        var pc = RTCPeerConnectionFactory.Create(config);
        WirePeer(pc, remoteHex);

        string fullSdp;
        try
        {
            if (OnPeerConnectionCreated != null)
                await OnPeerConnectionCreated(pc, remoteHex).ConfigureAwait(false);

            await pc.SetRemoteDescription(new RTCSessionDescriptionInit { Type = "offer", Sdp = offerSdp }).ConfigureAwait(false);
            var answer = await pc.CreateAnswer().ConfigureAwait(false);
            await pc.SetLocalDescription(answer).ConfigureAwait(false);

            // Same reason as CreateOffersAsync - WebTorrent tracker protocol doesn't trickle,
            // so the answer SDP must have candidates embedded before we return it.
            fullSdp = await pc.WaitForCandidatesAsync(config, ct: ct).ConfigureAwait(false) ?? answer.Sdp ?? "";
        }
        catch
        {
            Drop(pc);
            throw;
        }

        if (_disposed || !TryInstallPeer(remoteHex, new PeerEntry { Pc = pc, OfferIdHex = offerIdHex, IsOurOffer = false }))
        {
            Drop(pc);
            return null;
        }

        OnPeerConnection?.Invoke(pc, remoteHex);
        return fullSdp;
    }

    public virtual async Task HandleAnswerAsync(byte[] remotePeerId, byte[] offerId, string answerSdp, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var offerIdHex = Convert.ToHexString(offerId).ToLowerInvariant();
        if (!_pendingOffers.TryRemove(offerIdHex, out var entry)) return;
        entry.expiry.Dispose();

        var pc = entry.pc;
        var localDc = entry.dc;
        var remoteHex = Convert.ToHexString(remotePeerId).ToLowerInvariant();

        var ours = new PeerEntry { Pc = pc, OfferIdHex = offerIdHex, IsOurOffer = true };
        bool first, loses;
        lock (_peersLock)
        {
            // The place is taken before the answer is used: that takes some milliseconds, and our own answer to a crossing offer could be finished in
            // them and take it (up to 2.5.31). The other side then had this connection open and sent on it, and here it was given up.
            first = !_peers.TryGetValue(remoteHex, out var seen);
            loses = !first && !Displaces(ours, seen!);
            if (first) _peers[remoteHex] = ours;
        }
        if (loses)
        {
            Drop(pc);
            return;
        }

        WirePeer(pc, remoteHex);
        try { await pc.SetRemoteDescription(new RTCSessionDescriptionInit { Type = "answer", Sdp = answerSdp }).ConfigureAwait(false); }
        catch
        {
            if (first) _peers.TryRemove(new KeyValuePair<string, PeerEntry>(remoteHex, ours));
            Drop(pc);
            throw;
        }

        // (one that was first and is not there any more has ended meanwhile, or given way to a newer one)
        if (_disposed || !(first ? _peers.TryGetValue(remoteHex, out var now) && ReferenceEquals(now, ours) : TryInstallPeer(remoteHex, ours)))
        {
            Drop(pc);
            return;
        }

        OnPeerConnection?.Invoke(pc, remoteHex);

        if (localDc != null) RaiseDataChannel(pc, localDc, remoteHex);
    }

    /// <summary>
    /// Glare tie-break. Two peers that announce at the same moment each receive the other's
    /// offer and each answers it, so both end up holding the half of a connection whose
    /// counterpart the other peer discarded - and nothing ever connects. Both peers see the
    /// same pair of offer ids, so both can pick the same winner with no extra signaling:
    /// the lowest offer id wins. Ids are 20 random bytes, so ties do not occur.
    /// </summary>
    private static bool Wins(string candidateOfferIdHex, string incumbentOfferIdHex)
        => string.CompareOrdinal(candidateOfferIdHex, incumbentOfferIdHex) < 0;

    /// <summary>
    /// Whether a new connection for a remote replaces the incumbent. Both sides have to come to the same answer, and neither knows whether the other one
    /// counts a connection as established yet, so that decides nothing here (up to 2.5.31 it did: one side gave the first connection up for the second while
    /// it was established for the other, which refused the second, and both were gone).
    /// <list type="bullet">
    /// <item>An offer from the peer never replaces a connection: it was sent before the peer knew of this one, and is simply not answered.</item>
    /// <item>An answer to an offer of ours says that the peer uses that connection now. Only when we have answered an offer of the peer's meanwhile, both
    /// sides hold two, and the lower offer id wins.</item>
    /// <item>A connection that finds no way to the other side gives way to both.</item>
    /// </list>
    /// </summary>
    private static bool Displaces(PeerEntry candidate, PeerEntry incumbent)
        => incumbent.IsStuck || (candidate.IsOurOffer && (incumbent.IsOurOffer || Wins(candidate.OfferIdHex, incumbent.OfferIdHex)));

    /// <summary>
    /// Installs <paramref name="entry"/> as the connection for <paramref name="remoteHex"/>,
    /// applying <see cref="Displaces"/> against any incumbent. Returns false if the incumbent wins,
    /// in which case the caller must close and dispose its connection. A displaced incumbent is
    /// closed here, after the swap, so <see cref="WirePeer"/>'s identity guard sees the winner.
    /// </summary>
    private bool TryInstallPeer(string remoteHex, PeerEntry entry)
    {
        IRTCPeerConnection? displaced = null;
        lock (_peersLock)
        {
            if (_peers.TryGetValue(remoteHex, out var incumbent))
            {
                if (!Displaces(entry, incumbent)) return false;
                displaced = incumbent.Pc;
            }
            _peers[remoteHex] = entry;
        }
        if (displaced != null) Drop(displaced);
        return true;
    }

    // ========================
    // INTERNAL
    // ========================

    private void RaiseDataChannel(IRTCPeerConnection pc, IRTCDataChannel channel, string remoteHex)
    {
        OnPeerDataChannel?.Invoke(pc, channel, remoteHex);
        OnDataChannel?.Invoke(channel, remoteHex);
    }

    private void ExpireOffer(string offerIdHex)
    {
        if (!_pendingOffers.TryRemove(offerIdHex, out var entry)) return; // answered meanwhile
        entry.expiry.Dispose();
        Drop(entry.pc);
    }

    // Runs on a timer's thread too, where an exception would end the process.
    private void Drop(IRTCPeerConnection pc)
    {
        try { pc.Close(); } catch { }
        try { OnPeerConnectionDropped?.Invoke(pc); } catch { }
        try { pc.Dispose(); } catch { }
    }

    private void WirePeer(IRTCPeerConnection pc, string remoteHex)
    {
        pc.OnDataChannel += ch => RaiseDataChannel(pc, ch, remoteHex);
        pc.OnConnectionStateChange += state =>
        {
            if (state == "disconnected" || state == "failed" || state == "closed")
            {
                bool removed;
                if (state == "disconnected") { ForgetClosed(); _gone[pc] = 0; } else _gone.TryRemove(pc, out _);
                lock (_peersLock)
                {
                    // Only tear down the room entry if THIS connection is still the one serving
                    // the peer. A connection displaced by the glare tie-break is closed on
                    // purpose and must not evict the winner that replaced it.
                    removed = _peers.TryGetValue(remoteHex, out var current)
                              && ReferenceEquals(current.Pc, pc)
                              && _peers.TryRemove(remoteHex, out _);
                }
                try { if (removed) OnPeerDisconnected?.Invoke(remoteHex); }
                // Nobody else would: the room does not know it any more. It does not come back from "failed", and a browser page may have only about 500.
                finally { if (state == "failed") try { pc.Close(); } catch { } }
                if (_disposed) CloseGone();
            }
        };
    }

    // A browser does not say that a connection was closed on this side.
    private void ForgetClosed()
    {
        foreach (var pc in _gone.Keys)
            if (StateOf(pc) == "closed") _gone.TryRemove(pc, out _);
    }

    private void CloseGone()
    {
        foreach (var pc in _gone.Keys)
            if (_gone.TryRemove(pc, out _)) { try { pc.Close(); } catch { } try { pc.Dispose(); } catch { } }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CloseGone();

        foreach (var kvp in _pendingOffers)
        {
            kvp.Value.expiry.Dispose();
            try { kvp.Value.pc.Close(); } catch { }
            kvp.Value.pc.Dispose();
        }
        _pendingOffers.Clear();

        foreach (var kvp in _peers)
        {
            try { kvp.Value.Pc.Close(); } catch { }
            kvp.Value.Pc.Dispose();
        }
        _peers.Clear();
    }
}
