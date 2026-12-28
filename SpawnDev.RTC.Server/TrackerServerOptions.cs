namespace SpawnDev.RTC.Server;

/// <summary>
/// Configuration for <see cref="TrackerSignalingServer"/>. Sensible defaults are
/// chosen for a public-facing tracker deployment; tune via DI or inline.
/// </summary>
public sealed class TrackerServerOptions
{
    /// <summary>
    /// Announce interval returned to clients (seconds). Clients re-announce at least
    /// this often. WebTorrent's torrent-swarm convention is 120 s, but for on-demand
    /// WebRTC signaling (peers connecting/reconnecting interactively) that's too sparse -
    /// a dropped/slow peer waits too long to be rediscovered. 30 s keeps peers fresh.
    /// </summary>
    public int AnnounceIntervalSeconds { get; set; } = 30;

    /// <summary>
    /// A peer that has not re-announced within this many seconds is treated as gone and evicted from
    /// its room(s) on the next announce touching that room (its dead socket is aborted). Without this,
    /// a peer that drops silently (network blip, NAT timeout, killed process with no TCP RST) lingers
    /// as a "candidate" until its WebSocket eventually notices - and the tracker keeps relaying offers
    /// into that void, so connecting peers waste offers on ghosts (slow/failed connects that compound
    /// with random per-connection peer-ids). Mirrors the JS bittorrent-tracker's miss-based eviction.
    /// <para>Only needs to exceed <see cref="AnnounceIntervalSeconds"/> by enough to tolerate announce
    /// jitter - a healthy peer re-announces every interval, so the margin just covers a late one.
    /// Default = 2x the interval, whatever the interval is set to. Never set it at or below the interval: eviction ABORTS the
    /// peer's socket, so every healthy peer between two announces is cut off as soon as anyone else announces, and cannot be
    /// found until it reconnects. Until 2.5.19 the default was a fixed 60, so a tracker with a 120 s interval (hub.spawndev.com)
    /// did exactly that.</para>
    /// </summary>
    public int PeerTimeoutSeconds
    {
        get => _peerTimeoutSeconds ?? 2 * AnnounceIntervalSeconds;
        set => _peerTimeoutSeconds = value;
    }
    private int? _peerTimeoutSeconds;

    /// <summary>
    /// Maximum number of peers returned per announce response. Clients request
    /// via <c>numwant</c>; the server clamps to this ceiling.
    /// </summary>
    public int MaxPeersPerAnnounce { get; set; } = 50;

    /// <summary>
    /// Also answer BitTorrent clients that announce over plain HTTP (qBittorrent, Transmission, ...): <c>GET</c> on the announce path
    /// (BEP 3) and on its <c>/scrape</c> sibling (BEP 48). Off by default: for WebRTC signaling alone it is not needed.
    /// <para>Behind a reverse proxy the proxy has to pass on the client's address (<c>X-Forwarded-For</c>, and
    /// <c>app.UseForwardedHeaders()</c> before the tracker). Otherwise all clients get the address of the proxy and cannot reach each other.</para>
    /// </summary>
    public bool HttpTracker { get; set; }

    /// <summary>
    /// How often BitTorrent clients that announce over HTTP or UDP shall come back (seconds). Their connections do not go through the tracker,
    /// so this can be much longer than <see cref="AnnounceIntervalSeconds"/>. Default 600, as in the bittorrent-tracker reference.
    /// </summary>
    public int BitTorrentAnnounceIntervalSeconds { get; set; } = 600;

    /// <summary>
    /// A BitTorrent client that has not announced over HTTP or UDP for this long is gone. Default = 2x
    /// <see cref="BitTorrentAnnounceIntervalSeconds"/>; keep it above that interval.
    /// </summary>
    public int BitTorrentPeerTimeoutSeconds
    {
        get => _bitTorrentPeerTimeoutSeconds ?? 2 * BitTorrentAnnounceIntervalSeconds;
        set => _bitTorrentPeerTimeoutSeconds = value;
    }
    private int? _bitTorrentPeerTimeoutSeconds;

    /// <summary>The most BitTorrent clients kept per room; one more replaces the one that has been silent longest.</summary>
    public int MaxBitTorrentPeersPerRoom { get; set; } = 1000;

    /// <summary>The most BitTorrent clients kept in all rooms together; further new ones are refused with a reason.</summary>
    public int MaxBitTorrentPeers { get; set; } = 100_000;

    /// <summary>
    /// Maximum WebSocket message size accepted from a peer (bytes). Messages above
    /// this limit are dropped without closing the connection.
    /// </summary>
    public int MaxMessageBytes { get; set; } = 1_000_000;

    /// <summary>
    /// Per-send timeout when forwarding a relay to a target peer (milliseconds).
    /// Protects against stuck consumers blocking the tracker.
    /// </summary>
    public int SendTimeoutMs { get; set; } = 10_000;

    /// <summary>
    /// Optional logger. Receives non-fatal diagnostics (bad frames, relay failures).
    /// If null, the server swallows these silently.
    /// </summary>
    public Action<string>? Log { get; set; }

    /// <summary>
    /// Optional Origin-header allowlist for incoming WebSocket upgrade requests.
    /// When non-null and non-empty, connections whose <c>Origin</c> header does
    /// not match any entry are rejected with HTTP 403 before the WebSocket
    /// handshake completes. When null or empty, no Origin check is performed
    /// (backward-compatible default for non-public deployments).
    /// <para>
    /// Entries can be:
    /// <list type="bullet">
    ///   <item>Exact origin: <c>https://app.example.com</c> (case-insensitive match).</item>
    ///   <item>Wildcard subdomain: <c>https://*.example.com</c> matches any
    ///         subdomain of <c>example.com</c> on the same scheme. Does NOT
    ///         match bare <c>example.com</c>.</item>
    /// </list>
    /// </para>
    /// <para>
    /// Use on public-facing signaling endpoints to reject browsers running on
    /// unaffiliated sites (basic abuse protection). Note that Origin is set by
    /// the browser and can be spoofed by non-browser clients; this is not a
    /// strong authentication mechanism. For stronger protection combine with
    /// ephemeral TURN credentials (<see cref="StunTurnServerOptions.EphemeralCredentialSharedSecret"/>)
    /// and/or authenticated signaling tokens.
    /// </para>
    /// </summary>
    public IReadOnlyList<string>? AllowedOrigins { get; set; }

    /// <summary>
    /// Issues TURN credentials to a peer that asks on its own announce WebSocket (<c>{"action":"turn_credentials"}</c>), or null to
    /// not offer them (the default; the request is then answered with a failure reason). The argument is that socket's announced
    /// peer id (the tracker's wire form), so a peer can only ever get credentials for itself: holding the socket is the proof of
    /// identity, and a TURN server using <see cref="EphemeralTurnCredentials.TrackerGatedResolver"/> on this tracker accepts them
    /// only while that peer stays announced. Usually <see cref="EphemeralTurnCredentials.Issuer"/>. Return null to refuse a peer.
    /// </summary>
    public Func<string, TurnCredentialGrant?>? TurnCredentials { get; set; }
}

/// <summary>TURN credentials the tracker issues to one announced peer (<see cref="TrackerServerOptions.TurnCredentials"/>).</summary>
/// <param name="Urls">The TURN server URLs, e.g. <c>turn:hub.example.com:3478?transport=udp</c>.</param>
/// <param name="Username">The ephemeral username (<c>expiry:userId</c>).</param>
/// <param name="Credential">The HMAC password.</param>
/// <param name="TtlSeconds">How long they are valid; the client asks again before then.</param>
public sealed record TurnCredentialGrant(IReadOnlyList<string> Urls, string Username, string Credential, int TtlSeconds);
