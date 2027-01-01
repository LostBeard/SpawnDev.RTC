using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SpawnDev.RTC.Signaling;

/// <summary>
/// <see cref="ISignalingClient"/> backed by a WebTorrent-protocol tracker. Directly
/// talks to any tracker that speaks the bittorrent-tracker WebSocket wire format
/// (public trackers like <c>wss://tracker.openwebtorrent.com</c> as well as
/// <c>SpawnDev.RTC.Server.TrackerSignalingServer</c>).
///
/// Port of <c>SpawnDev.WebTorrent.WebSocketTracker</c> with the SimplePeer coupling
/// removed: offer generation, offer handling, and answer routing all go through the
/// caller-supplied <see cref="ISignalingRoomHandler"/>. The protocol math (binary-string
/// encoding, numwant caps, shared socket pool) is
/// preserved bit-for-bit so this client interoperates with the same tracker universe.
/// </summary>
public sealed class TrackerSignalingClient : ISignalingClient
{
    // ========================
    // WIRE CONSTANTS (match bittorrent-tracker)
    // ========================
    public const int ReconnectMinimum = 10_000;         // of the JS client; this one is quicker, see ReconnectDelayMs
    public const int ReconnectMaximum = 3_600_000;     // 1 hour, for a tracker that never worked
    public const int ReconnectVariance = 300_000;       // of the JS client, not used here
    public const int OfferTimeout = 50_000;             // 50s
    public const int DefaultAnnounceInterval = 120_000; // 120s
    // JS bittorrent-tracker reference (lib/client/websocket-tracker.js:61) hard-caps
    // `numwant = Math.min(opts.numwant, 5)`. The 5 ceiling is per-announce on the CLIENT
    // side of how many SDP offers we publish per round. Our previous value of 10 was
    // double the reference and inflated duplicate-PC formation rates by 2x with no
    // benefit (the tracker's positional pairing matches at most one offer per candidate
    // peer per round; surplus offers are silently discarded). Keep aligned with reference.
    // Note: `MAX_ANNOUNCE_PEERS = 82` (JS common.js) is the SERVER-side cap on returned
    // peers, NOT the client-side offer cap. See
    // `SpawnDev.WebTorrent/Docs/protocol-reference/08-offer-pairing-and-dedup.md`.
    public const int MaxOffers = 5;

    /// <summary>Enable verbose wire logging to <see cref="Console"/>. Off by default.</summary>
    public static bool VerboseLogging { get; set; }

    // ========================
    // SHARED SOCKET POOL
    // One WebSocket per (announceUrl, peerId) shared across all rooms.
    // ========================
    private static readonly ConcurrentDictionary<string, TrackerSignalingClient> _socketPool = new();

    /// <summary>Dispose and drop every pooled tracker connection. Call between tests that spin up fresh peers.</summary>
    public static void ClearPool()
    {
        foreach (var t in _socketPool.Values)
            _ = t.DisposeAsync();
        _socketPool.Clear();
    }

    /// <summary>
    /// Get or create a shared <see cref="TrackerSignalingClient"/> for the given tracker URL and peer id.
    /// Different peer ids get distinct connections; the same (url, peerId) pair returns the same client.
    /// </summary>
    public static TrackerSignalingClient GetOrCreate(string announceUrl, byte[] peerId)
    {
        if (announceUrl is null) throw new ArgumentNullException(nameof(announceUrl));
        if (peerId is null) throw new ArgumentNullException(nameof(peerId));
        if (peerId.Length != 20) throw new ArgumentException("Peer id must be exactly 20 bytes.", nameof(peerId));

        var key = announceUrl + ":" + Convert.ToHexString(peerId);
        while (true)
        {
            if (_socketPool.TryGetValue(key, out var existing))
            {
                if (!existing.Destroyed) return existing;
                _socketPool.TryRemove(new KeyValuePair<string, TrackerSignalingClient>(key, existing));
            }
            var created = new TrackerSignalingClient(announceUrl, peerId);
            if (_socketPool.TryAdd(key, created)) return created;
            _ = created.DisposeAsync();
        }
    }

    // ========================
    // PUBLIC STATE
    // ========================
    public string AnnounceUrl { get; }
    public byte[] LocalPeerId { get; }
    public bool IsConnected => _connected && !Destroyed;
    public bool Destroyed { get; private set; }
    public bool Reconnecting { get; private set; }
    public int Retries { get; private set; }

    // ========================
    // PRIVATE STATE
    // ========================
    private readonly string _peerIdBinary;
    private ClientWebSocket? _ws;
    private readonly Action<ClientWebSocketOptions>? _configureSocket;
    private bool _connected;
    private string? _trackerId;
    private Timer? _reconnectTimer;
    private Timer? _announceTimer;
    private CancellationTokenSource? _readCts;

    // Queued announces for before the socket opens.
    private readonly List<(RoomKey room, AnnounceOptions opts)> _pendingAnnounces = new();

    // Subscribed handlers keyed by the wire-format info_hash (latin1 binary string).
    // ConcurrentDictionary - offer/answer callbacks run on the read loop thread while
    // consumers may Subscribe/Unsubscribe from any thread.
    private readonly ConcurrentDictionary<string, ISignalingRoomHandler> _handlers = new();

    // Wire-format info_hash → RoomKey, so we can surface strongly-typed keys in callbacks
    // without rehashing on every message.
    private readonly ConcurrentDictionary<string, RoomKey> _roomKeys = new();

    // Wire-format info_hash → last AnnounceOptions, so the tracker-interval timer can periodically
    // re-announce each active room with FRESH offers. The JS WebTorrent / bittorrent-tracker reference
    // re-announces every interval to keep pairing newly-arrived peers; we previously announced once on
    // connect, so a thin initial swarm never grew. Layers 1-3 dedup collapse re-announce offers to
    // already-connected remotes while pairing new peers (see Docs/protocol-reference/08-offer-pairing).
    private readonly ConcurrentDictionary<string, AnnounceOptions> _lastAnnounceOptions = new();

    // Outstanding offers we've sent. offer-id hex → (room, timeout timer).
    // The room is needed so answer responses can be routed back to the correct handler.
    private readonly ConcurrentDictionary<string, (RoomKey room, Timer? timer)> _pendingOffers = new();

    // ========================
    // EVENTS
    // ========================
    public event Action? OnConnected;
    public event Action? OnDisconnected;
    public event Action<string>? OnWarning;
    public event Action<RoomKey, SignalingSwarmStats>? OnSwarmStats;

    /// <summary>Raised for every set of TURN credentials the tracker issues to this client (including each refresh).</summary>
    public event Action<TrackerTurnCredentials>? OnTurnCredentials;

    /// <summary>The latest TURN credentials the tracker issued to this client, or null.</summary>
    public TrackerTurnCredentials? TurnCredentials { get; private set; }

    private TaskCompletionSource<TrackerTurnCredentials>? _turnRequest;
    private readonly object _turnLock = new();
    private int _turnWaiters; // requests for credentials that wait for the connection

    // Completed once the socket is open AND the announces owed to the tracker (queued before the connect, or every room after
    // a reconnect) have been sent, so a request sent after it reaches the tracker after this peer's announce. Replaced with a
    // fresh one when the socket drops.
    private TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    // Cancelled on dispose: ends waits for the socket to become ready.
    private readonly CancellationTokenSource _lifetimeCts = new();
    // ClientWebSocket allows one SendAsync at a time; announces (the periodic timer sends several at once) and TURN requests share the socket.
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    /// <summary>Test hook: a fixed reconnect delay instead of the JS-matching backoff (20 s and up, plus up to 5 min of jitter).</summary>
    internal TimeSpan? ReconnectDelayOverride { get; set; }
    private Timer? _turnRefreshTimer;
    private bool _keepTurnFresh;

    // ========================
    // CONSTRUCTOR
    // ========================
    public TrackerSignalingClient(string announceUrl, byte[] peerId) : this(announceUrl, peerId, null) { }

    /// <summary>
    /// Creates a client whose WebSocket options are set by <paramref name="configureSocket"/> before every connect
    /// (the first one and each reconnect). Desktop use: pin a self-hosted tracker's self-signed certificate through
    /// <see cref="ClientWebSocketOptions.RemoteCertificateValidationCallback"/>, or add headers or a proxy. In the browser the
    /// page's own TLS applies and most options are not supported there; pass null.
    /// </summary>
    public TrackerSignalingClient(string announceUrl, byte[] peerId, Action<ClientWebSocketOptions>? configureSocket)
    {
        if (announceUrl is null) throw new ArgumentNullException(nameof(announceUrl));
        if (peerId is null) throw new ArgumentNullException(nameof(peerId));
        if (peerId.Length != 20) throw new ArgumentException("Peer id must be exactly 20 bytes.", nameof(peerId));

        _configureSocket = configureSocket;
        AnnounceUrl = announceUrl;
        LocalPeerId = (byte[])peerId.Clone();
        _peerIdBinary = ToBinaryString(LocalPeerId);
        NetworkWatch.Changed += CheckConnection;
        NetworkWatch.Leaving += OnLeaving;
        _ = OpenSocketAsync();
    }

    // ========================
    // SUBSCRIBE / UNSUBSCRIBE
    // ========================
    public void Subscribe(RoomKey roomKey, ISignalingRoomHandler handler)
    {
        if (handler is null) throw new ArgumentNullException(nameof(handler));
        var wire = roomKey.ToWireString();
        _handlers[wire] = handler;
        _roomKeys[wire] = roomKey;
    }

    public void Unsubscribe(RoomKey roomKey)
    {
        var wire = roomKey.ToWireString();
        _handlers.TryRemove(wire, out _);
        _asking.TryRemove(wire, out _);
        _others.TryRemove(wire, out _);
        _roomKeys.TryRemove(wire, out _);
        _lastAnnounceOptions.TryRemove(wire, out _);
    }

    // ========================
    // ANNOUNCE
    // ========================
    public async Task AnnounceAsync(RoomKey roomKey, AnnounceOptions options, CancellationToken ct = default)
    {
        if (options is null) throw new ArgumentNullException(nameof(options));
        if (Destroyed) return;

        var infoHashBinary = roomKey.ToWireString();
        _roomKeys.TryAdd(infoHashBinary, roomKey);
        _lastAnnounceOptions[infoHashBinary] = options;   // remembered for the periodic re-announce timer

        // Sent when the client is back (ReAnnounceAllAsync), so it has to be remembered first. It used to be dropped: a client that started while the tracker
        // was away kept the "started" without offers of PrepareTurnAsync as its last word, and so never offered anything to anybody (2026-12-29).
        if (Reconnecting)
        {
            if (VerboseLogging) Console.WriteLine($"[TrackerSignaling] Announce waits for the reconnect ({AnnounceUrl})");
            return;
        }

        // Checked under the queue lock: the connect sets _connected before it drains the queue under this lock, so an
        // announce is either queued before the drain or sent directly, never queued after it and lost.
        bool queued = false;
        lock (_pendingAnnounces)
        {
            if (!_connected) { _pendingAnnounces.Add((roomKey, options)); queued = true; }
        }
        if (queued)
        {
            if (VerboseLogging)
                Console.WriteLine($"[TrackerSignaling] Announce queued, socket not ready ({AnnounceUrl})");
            return;
        }
        await SendAnnounceAsync(roomKey, options, ct).ConfigureAwait(false);
    }

    // Sends an announce, and does not make it the room's latest: what AnnounceAsync was given last stays that.
    private async Task SendAnnounceAsync(RoomKey roomKey, AnnounceOptions options, CancellationToken ct = default)
    {
        var infoHashBinary = roomKey.ToWireString();
        if (VerboseLogging)
            Console.WriteLine($"[TrackerSignaling] Announce {AnnounceUrl} room={roomKey.ToHex()[..8]}... event={options.Event ?? "(periodic)"}");

        var msg = new TrackerAnnounceMessage
        {
            InfoHash = infoHashBinary,
            PeerId = _peerIdBinary,
            Uploaded = options.Uploaded,
            Downloaded = options.Downloaded,
            Left = options.Left,
            Event = !string.IsNullOrEmpty(options.Event) ? options.Event : null,
            TrackerId = _trackerId,
            PeerGone = _handlers.TryGetValue(infoHashBinary, out var listener) && listener.WantsPeerGone ? true : null,
        };

        if (options.Event == "stopped")
        {
            msg.NumWant = 0;
            await SendAsync(msg, ct).ConfigureAwait(false);
        }
        else if (options.Event == "completed")
        {
            // Match JS: "completed" wants to discover new leechers but doesn't send offers.
            msg.NumWant = Math.Min(options.NumWant > 0 ? options.NumWant : 50, MaxOffers);
            await SendAsync(msg, ct).ConfigureAwait(false);
        }
        else
        {
            int numwant = Math.Min(options.NumWant, MaxOffers);
            msg.NumWant = numwant;

            if (_handlers.TryGetValue(infoHashBinary, out var handler) && numwant > 0)
            {
                var offers = await BuildOffersAsync(handler, OffersFor(infoHashBinary, numwant), roomKey, ct).ConfigureAwait(false);
                msg.Offers = offers.Count > 0 ? offers.ToArray() : null;

                // 🔴 OFFERS TAKE TIME (ICE gathering, often hundreds of ms). An announce made meanwhile - "completed"
                // with left=0 builds no offers - reaches the tracker FIRST, and this one would land after it carrying
                // the OLDER stats. A tracker that classifies each announce (SpawnDev.RTC.Server 2.5.13, BEP 21) then
                // turns a finished download back into a leecher until the next interval. Send the newest stats; keep
                // this announce's own "started", but take paused / not-paused from the newest state.
                //
                // 🔴 AND THE ROOM MAY HAVE BEEN LEFT MEANWHILE: a "stopped" announce (no offers, sent at once) or an
                // Unsubscribe. Sending now would put this peer back into the room it left - the tracker re-adds a peer
                // on any announce, and a pooled socket stays open, so the ghost stays until the tracker times it out
                // (found in the SpawnDev.WebTorrent 4.2.14 gate: a removed seeder reappeared, 3 peers where 2 were).
                if (!_roomKeys.ContainsKey(infoHashBinary)
                    || !_lastAnnounceOptions.TryGetValue(infoHashBinary, out var latest)
                    || latest.Event == "stopped")
                {
                    if (VerboseLogging)
                        Console.WriteLine($"[TrackerSignaling] Announce dropped: room {roomKey.ToHex()[..8]}... was left while its offers were built");
                    return;
                }
                if (!ReferenceEquals(latest, options))
                {
                    msg.Uploaded = latest.Uploaded;
                    msg.Downloaded = latest.Downloaded;
                    msg.Left = latest.Left;
                    if (msg.Event is null or "paused") msg.Event = latest.Event == "paused" ? "paused" : null;
                }
            }

            await SendAsync(msg, ct).ConfigureAwait(false);
        }
    }

    // ========================
    // OFFER GENERATION
    // ========================
    // The tracker passes each offer on to one peer that is in the room now and forgets the others. Each costs a connection that looks for its addresses,
    // and in Safari they take turns, two at a time for up to a second: with five offers a phone whose network came back waited 2.7 s until the one that
    // was needed went out (iPhone 17, 2027-01-01). So no more than there are others, if the tracker has just said how many. Who comes later sends its own.
    private const int OffersAtLeast = 2;   // one turn in Safari
    private static readonly TimeSpan OthersKnownFor = TimeSpan.FromSeconds(10);
    private readonly ConcurrentDictionary<string, (int Count, long At)> _others = new();

    private int OffersFor(string wire, int wanted) =>
        _others.TryGetValue(wire, out var others) && Environment.TickCount64 - others.At < (long)OthersKnownFor.TotalMilliseconds
            ? Math.Min(wanted, Math.Max(others.Count, OffersAtLeast)) : wanted;

    private async Task<List<TrackerOffer>> BuildOffersAsync(
        ISignalingRoomHandler handler, int count, RoomKey room, CancellationToken ct)
    {
        IReadOnlyList<SignalingOffer> offers;
        try
        {
            offers = await handler.CreateOffersAsync(count, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            OnWarning?.Invoke($"Offer generation failed: {ex.Message}");
            return new List<TrackerOffer>();
        }

        var results = new List<TrackerOffer>(offers.Count);
        foreach (var offer in offers)
        {
            if (offer.OfferId is null || offer.OfferId.Length != 20)
            {
                OnWarning?.Invoke($"Handler produced invalid offer id length {offer.OfferId?.Length ?? -1}, expected 20.");
                continue;
            }
            if (string.IsNullOrEmpty(offer.OfferSdp))
            {
                OnWarning?.Invoke("Handler produced empty offer SDP.");
                continue;
            }

            var offerIdHex = Convert.ToHexString(offer.OfferId).ToLowerInvariant();
            var timer = new Timer(static (s) =>
            {
                var (dict, hex) = ((ConcurrentDictionary<string, (RoomKey, Timer?)>, string))s!;
                dict.TryRemove(hex, out _);
            }, (_pendingOffers, offerIdHex), OfferTimeout, Timeout.Infinite);

            _pendingOffers[offerIdHex] = (room, timer);

            results.Add(new TrackerOffer
            {
                Offer = new TrackerSdp { Type = "offer", Sdp = offer.OfferSdp },
                OfferId = ToBinaryString(offer.OfferId),
            });
        }
        return results;
    }

    // ========================
    // SOCKET LIFECYCLE
    // ========================
    private async Task OpenSocketAsync()
    {
        if (Destroyed) return;
        // One attempt at a time: the timer and CheckConnection can both ask for one.
        var attempt = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        if (Interlocked.CompareExchange(ref _attempt, attempt, null) != null) { attempt.Dispose(); return; }
        _attemptAt = Environment.TickCount64;
        try
        {
            if (VerboseLogging) Console.WriteLine($"[TrackerSignaling] Connecting to {AnnounceUrl}...");
            _ws = new ClientWebSocket();
            _configureSocket?.Invoke(_ws.Options);
            _readCts = new CancellationTokenSource();
            var ws = _ws;
            // The token, because disposing a desktop ClientWebSocket does not end a connect in progress.
            await ws.ConnectAsync(new Uri(AnnounceUrl), attempt.Token).ConfigureAwait(false);
            if (Destroyed) { ws.Dispose(); return; }
            _connected = true;
            Interlocked.CompareExchange(ref _attempt, null, attempt); // after _connected: CheckConnection sees one of the two
            if (VerboseLogging) Console.WriteLine($"[TrackerSignaling] Connected to {AnnounceUrl}");

            var wasReconnecting = Reconnecting;
            Reconnecting = false;
            _retriesBeforeConnect = Retries;
            _connectedAt = Environment.TickCount64;
            Retries = 0;

            OnConnected?.Invoke();
            _ = ReadLoopAsync(ws, _readCts.Token);

            (RoomKey room, AnnounceOptions opts)[] pending;
            lock (_pendingAnnounces)
            {
                pending = _pendingAnnounces.ToArray();
                _pendingAnnounces.Clear();
            }
            if (pending.Length > 0 && VerboseLogging)
                Console.WriteLine($"[TrackerSignaling] Flushing {pending.Length} queued announces to {AnnounceUrl}");
            // Not for a room that was left meanwhile: the tracker would list this peer there again.
            var owed = pending.Where(p => _lastAnnounceOptions.TryGetValue(p.room.ToWireString(), out var last) && last.Event != "stopped")
                .Select(p => SendAnnounceAsync(p.room, p.opts)).ToList();
            // After a reconnect the tracker no longer knows this peer: re-announce every room now, as the JS bittorrent-tracker
            // client does on reconnect, instead of waiting for the next interval (until then the tracker cannot pair this peer,
            // and a tracker-gated TURN server refuses its credentials).
            bool refresh;
            lock (_turnLock) refresh = _keepTurnFresh;
            // TURN was asked for, and the request gave up before there was a connection.
            var turnIsOwed = refresh && (wasReconnecting || (TurnCredentials == null && Volatile.Read(ref _turnWaiters) == 0));
            // With TURN the offers have to wait: see AnnounceWithTurnAsync.
            if (wasReconnecting) owed.Add(refresh ? IntroduceAllAsync() : ReAnnounceAllAsync());
            try { await Task.WhenAll(owed).ConfigureAwait(false); }
            catch (Exception ex) { OnWarning?.Invoke("Announce after connect failed: " + ex.Message); }
            _ready.TrySetResult();
            if (turnIsOwed) await AnnounceWithTurnAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // A browser's socket goes on connecting after the attempt was cancelled, and would stay open beside the next one.
            if (!_connected && Interlocked.Exchange(ref _ws, null) is { } failed) { try { failed.Abort(); } catch { } failed.Dispose(); }
            if (Destroyed) return;   // disposed while connecting: that is what ended the attempt
            Interlocked.CompareExchange(ref _attempt, null, attempt);
            OnWarning?.Invoke($"WebSocket connect failed: {ex.Message}");
            StartReconnectTimer(atOnce: attempt.IsCancellationRequested);   // cancelled by CheckConnection: the network is there now
        }
    }

    /// <summary>
    /// The rest of a reconnect with TURN, in the order of <see cref="PrepareTurnAsync"/>: the tracker knows this peer again
    /// (<see cref="IntroduceAllAsync"/>), then new credentials, and only then offers. A TURN server that is gated on the tracker refuses a peer that is
    /// not announced. Offers built before that had no relay candidate, and none with this peer's public address: they were answered, and never connected
    /// (2026-12-28: a phone that was unlocked waited 98 s for the next offers of the others).
    /// New credentials, because a restarted tracker may issue them under a new secret, so that the ones held now are refused.
    /// </summary>
    private async Task AnnounceWithTurnAsync()
    {
        try { await RequestTurnCredentialsAsync(timeout: AnswerTimeout).ConfigureAwait(false); }
        catch (ObjectDisposedException) { return; }
        catch (Exception ex)
        {
            OnWarning?.Invoke("TURN credentials after the reconnect failed: " + ex.Message);
            RefreshTurnCredentialsLater();
        }
        try { await ReAnnounceAllAsync().ConfigureAwait(false); }
        catch (Exception ex) { OnWarning?.Invoke("Announce after connect failed: " + ex.Message); }
    }

    /// <summary>Announces every room without offers, so that the tracker knows this peer.</summary>
    private Task IntroduceAllAsync() => Task.WhenAll(_lastAnnounceOptions.Where(kv => kv.Value.Event != "stopped" && _roomKeys.ContainsKey(kv.Key)).Select(kv => SendAsync(new TrackerAnnounceMessage
    {
        InfoHash = kv.Key,
        PeerId = _peerIdBinary,
        Uploaded = kv.Value.Uploaded,
        Downloaded = kv.Value.Downloaded,
        Left = kv.Value.Left,
        Event = kv.Value.Event == "paused" ? "paused" : null,
        TrackerId = _trackerId,
        NumWant = 0,
    }, CancellationToken.None)));

    private CancellationTokenSource? _attempt; // the connect in progress
    private long _attemptAt, _received;
    private int _checking;

    /// <summary>How long the tracker may take to answer an announce before <see cref="CheckConnection"/> gives the socket up.</summary>
    internal TimeSpan AnswerTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Call it when the network came back or changed. It is called by itself when the page is shown again after a while or goes online, and on the desktop
    /// when an address changes or the computer wakes up. A client that waits for its next attempt makes it now, with quick attempts after it. A
    /// connected one announces its rooms, and connects again if no answer comes: a socket whose network is gone can look open for minutes.
    /// </summary>
    public void CheckConnection()
    {
        if (Destroyed) return;
        if (_connected) { _ = CheckSocketAsync(); return; }
        Retries = 0;
        var attempt = Volatile.Read(ref _attempt);
        if (attempt == null) { if (Reconnecting && !_connected) { _reconnectTimer?.Dispose(); _ = OpenSocketAsync(); } }
        // One that began on the network of before can hang for minutes. Its end starts the timer of a quick attempt.
        else if (Environment.TickCount64 - Volatile.Read(ref _attemptAt) > 3_000) { try { attempt.Cancel(); } catch (ObjectDisposedException) { } }
    }

    // The page is being left. Most often the browser ends the socket at once itself (the chat demo on an iPhone 17 and a Galaxy S25: within 0.11 s, with and
    // without this). But Chrome on Android can keep a page in its memory, and a bare page with a socket was in the room for up to 9 s more; closed here, 0.13 s
    // (2027-01-01). A page that is shown again from that memory connects at once (CheckConnection).
    private void OnLeaving() { if (_connected && _ws is { } ws) OnSocketClose(ws); }

    private async Task CheckSocketAsync()
    {
        if (_ws is not { } ws || _lastAnnounceOptions.IsEmpty) return; // without a room there is nothing that the tracker would answer
        if (Interlocked.Exchange(ref _checking, 1) == 1) return;
        try
        {
            var before = Volatile.Read(ref _received);
            var announced = ReAnnounceAllAsync();
            _ = announced.ContinueWith(t => t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            var until = Environment.TickCount64 + (long)AnswerTimeout.TotalMilliseconds;
            while (Environment.TickCount64 < until)
            {
                if (Destroyed || !ReferenceEquals(_ws, ws) || Volatile.Read(ref _received) != before) return;
                await Task.Delay(100).ConfigureAwait(false);
            }
            OnWarning?.Invoke("The tracker does not answer any more: connecting again.");
            OnSocketClose(ws, atOnce: true);
        }
        finally { Volatile.Write(ref _checking, 0); }
    }

    private async Task ReadLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        try
        {
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                var result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    OnSocketClose(ws);
                    return;
                }

                using var ms = new MemoryStream();
                ms.Write(buffer, 0, result.Count);
                while (!result.EndOfMessage)
                {
                    result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
                    ms.Write(buffer, 0, result.Count);
                }

                var json = Encoding.UTF8.GetString(ms.ToArray());
                Interlocked.Increment(ref _received);
                OnSocketData(json);
            }
            if (!ct.IsCancellationRequested) OnSocketClose(ws);
        }
        catch (OperationCanceledException) { if (!ct.IsCancellationRequested) OnSocketClose(ws); }
        catch (WebSocketException) { OnSocketClose(ws); }
        catch (Exception ex)
        {
            OnWarning?.Invoke($"WebSocket read error: {ex.Message}");
            OnSocketClose(ws);
        }
    }

    private void OnSocketData(string json)
    {
        if (Destroyed) return;

        if (VerboseLogging)
        {
            var preview = json.Length > 200 ? json[..200] + "..." : json;
            Console.WriteLine($"[TrackerSignaling] RECV from {AnnounceUrl}: {preview}");
        }

        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch
        {
            OnWarning?.Invoke("Invalid tracker response JSON");
            return;
        }

        using (doc)
        {
            var root = doc.RootElement;
            var action = root.TryGetProperty("action", out var actionProp) ? actionProp.GetString() : null;

            if (action == "announce")
                _ = OnAnnounceResponseAsync(root.Clone());
            else if (action == "turn_credentials")
                OnTurnCredentialsResponse(root);
            else if (action == "peer_gone")
            {
                if (root.TryGetProperty("info_hash", out var room) && room.GetString() is { } wire && _handlers.TryGetValue(wire, out var handler)
                    && root.TryGetProperty("peer_id", out var gone) && gone.GetString() is { Length: 20 } id && id != _peerIdBinary)
                {
                    try { handler.PeerGone(FromBinaryString(id)); }
                    catch (Exception ex) { OnWarning?.Invoke("PeerGone failed: " + ex.Message); }
                }
            }
            else if (action == "scrape")
            {
                // Scrape responses not surfaced yet. Future work.
            }
            else if (root.TryGetProperty("offer", out _) || root.TryGetProperty("answer", out _))
                _ = OnAnnounceResponseAsync(root.Clone());
            else if (VerboseLogging)
                Console.WriteLine($"[TrackerSignaling] Unknown action from {AnnounceUrl}: {action ?? "(none)"}");
        }
    }

    /// <summary>
    /// The tracker-TURN start for a room, in the order a tracker-gated TURN server needs: announce <c>started</c> without asking
    /// for offers (so the tracker knows this peer), then request TURN credentials that stay fresh. Returns them, or null when the
    /// tracker issues none (a plain WebTorrent tracker) or does not answer in <paramref name="timeout"/>; connecting without TURN
    /// then still works wherever the peers can reach each other. Afterwards announce with the <c>NumWant</c> you want and give
    /// each connection <c>baseConfig.WithTurn(client.TurnCredentials)</c>, e.g. through
    /// <see cref="RtcPeerConnectionRoomHandler.ConfigProvider"/>, so every new connection takes the current credentials.
    /// </summary>
    public async Task<TrackerTurnCredentials?> PrepareTurnAsync(RoomKey room, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        await AnnounceAsync(room, new AnnounceOptions { Event = "started", NumWant = 0 }, ct).ConfigureAwait(false);
        try { return await RequestTurnCredentialsAsync(keepFresh: true, timeout: timeout, ct: ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException)
        {
            OnWarning?.Invoke($"No TURN credentials from {AnnounceUrl}; connecting without TURN: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Asks the tracker for TURN credentials over this client's own announce socket (<c>{"action":"turn_credentials"}</c>). The
    /// tracker issues them for this client's peer id only, and a tracker-gated TURN server accepts them only while this client is
    /// announced, so call it after <see cref="AnnounceAsync"/>. With <paramref name="keepFresh"/>, the client asks again at three
    /// quarters of each lifetime and raises <see cref="OnTurnCredentials"/> with the new set (a failed refresh is reported through
    /// <see cref="OnWarning"/> and retried at the next interval). Throws <see cref="InvalidOperationException"/> when the tracker
    /// refuses (not offered, not announced) and <see cref="TimeoutException"/> when it does not answer in <paramref name="timeout"/>.
    /// </summary>
    public async Task<TrackerTurnCredentials> RequestTurnCredentialsAsync(bool keepFresh = false, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        if (Destroyed) throw new ObjectDisposedException(nameof(TrackerSignalingClient));
        var wait = timeout ?? TimeSpan.FromSeconds(10);
        var deadline = DateTime.UtcNow + wait;
        // Like AnnounceAsync, a request made while the socket is still connecting (or reconnecting) waits for it, and is sent
        // only after the announces owed to the tracker, so the tracker sees this peer announced first.
        // keepFresh counts from now on, also when this request gives up: the connect then asks (OpenSocketAsync).
        if (keepFresh) lock (_turnLock) _keepTurnFresh = true;
        Interlocked.Increment(ref _turnWaiters);
        try { await WaitReadyAsync(wait, ct).ConfigureAwait(false); }
        finally { Interlocked.Decrement(ref _turnWaiters); }
        TaskCompletionSource<TrackerTurnCredentials> tcs;
        lock (_turnLock)
        {
            tcs = _turnRequest ??= new TaskCompletionSource<TrackerTurnCredentials>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        await SendAsync(new TurnCredentialsRequest(), ct).ConfigureAwait(false);
        var left = deadline - DateTime.UtcNow;
        var done = await Task.WhenAny(tcs.Task, Task.Delay(left > TimeSpan.Zero ? left : TimeSpan.Zero, ct)).ConfigureAwait(false);
        if (done != tcs.Task)
        {
            lock (_turnLock) if (ReferenceEquals(_turnRequest, tcs)) _turnRequest = null;
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException($"The tracker did not answer the TURN credentials request within {wait.TotalSeconds:0} s.");
        }
        return await tcs.Task.ConfigureAwait(false);
    }

    /// <summary>
    /// Waits until the socket is open and the owed announces are sent (see <see cref="_ready"/>). Throws
    /// <see cref="TimeoutException"/> after <paramref name="timeout"/> (infinite allowed), <see cref="ObjectDisposedException"/>
    /// if the client is disposed meanwhile.
    /// </summary>
    private async Task WaitReadyAsync(TimeSpan timeout, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeCts.Token);
        var deadline = timeout == Timeout.InfiniteTimeSpan ? DateTime.MaxValue : DateTime.UtcNow + timeout;
        while (true)
        {
            if (Destroyed) throw new ObjectDisposedException(nameof(TrackerSignalingClient));
            var ready = _ready.Task;
            if (ready.IsCompleted && _connected) return;
            var left = deadline == DateTime.MaxValue ? Timeout.InfiniteTimeSpan : deadline - DateTime.UtcNow;
            if (left != Timeout.InfiniteTimeSpan && left <= TimeSpan.Zero)
                throw new TimeoutException($"The tracker socket was not connected within {timeout.TotalSeconds:0} s.");
            try { await ready.WaitAsync(left, linked.Token).ConfigureAwait(false); }
            catch (TimeoutException) { throw new TimeoutException($"The tracker socket was not connected within {timeout.TotalSeconds:0} s."); }
            catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested) { throw new ObjectDisposedException(nameof(TrackerSignalingClient)); }
            // Completed: loop to re-check that the socket did not drop again in between.
            if (!ready.IsCompleted) continue;
            if (!_connected) await Task.Delay(10, linked.Token).ConfigureAwait(false);
        }
    }

    private void OnTurnCredentialsResponse(JsonElement data)
    {
        TaskCompletionSource<TrackerTurnCredentials>? pending;
        lock (_turnLock) { pending = _turnRequest; _turnRequest = null; }
        if (data.TryGetProperty("failure reason", out var fail))
        {
            var reason = fail.GetString() ?? "refused";
            if (pending != null) pending.TrySetException(new InvalidOperationException($"TURN credentials refused by the tracker: {reason}"));
            else OnWarning?.Invoke($"TURN credentials refused by the tracker: {reason}");
            return;
        }
        TrackerTurnCredentials creds;
        try
        {
            var urls = data.GetProperty("urls").EnumerateArray().Select(u => u.GetString() ?? "").Where(u => u.Length > 0).ToArray();
            var ttl = data.GetProperty("ttl").GetInt32();
            creds = new TrackerTurnCredentials(urls, data.GetProperty("username").GetString() ?? "", data.GetProperty("credential").GetString() ?? "",
                ttl, DateTimeOffset.UtcNow.AddSeconds(ttl));
        }
        catch (Exception ex)
        {
            pending?.TrySetException(new InvalidOperationException("Malformed TURN credentials from the tracker: " + ex.Message));
            return;
        }
        TurnCredentials = creds;
        pending?.TrySetResult(creds);
        OnTurnCredentials?.Invoke(creds);
        bool refresh;
        lock (_turnLock) refresh = _keepTurnFresh && !Destroyed;
        if (refresh)
        {
            var due = TimeSpan.FromSeconds(Math.Max(1, creds.TtlSeconds * 0.75));
            _turnRefreshTimer?.Dispose();
            _turnRefreshTimer = new Timer(_ => _ = RefreshTurnCredentialsAsync(), null, due, Timeout.InfiniteTimeSpan);
        }
    }

    private async Task RefreshTurnCredentialsAsync()
    {
        if (Destroyed) return;
        try
        {
            // During a reconnect, wait for it (however long the backoff) rather than report a failure.
            await WaitReadyAsync(Timeout.InfiniteTimeSpan, CancellationToken.None).ConfigureAwait(false);
            await RequestTurnCredentialsAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            OnWarning?.Invoke("TURN credentials refresh failed: " + ex.Message);
            RefreshTurnCredentialsLater();
        }
    }

    // Try again a little later; the current credentials stay valid until their expiry.
    private void RefreshTurnCredentialsLater()
    {
        if (Destroyed) return;
        _turnRefreshTimer?.Dispose();
        _turnRefreshTimer = new Timer(_ => _ = RefreshTurnCredentialsAsync(), null, TimeSpan.FromSeconds(5), Timeout.InfiniteTimeSpan);
    }

    private async Task OnAnnounceResponseAsync(JsonElement data)
    {
        string responseInfoHash = data.TryGetProperty("info_hash", out var ihProp) ? (ihProp.GetString() ?? "") : "";

        // Ignore echoes of our own announces.
        if (data.TryGetProperty("peer_id", out var pidProp))
        {
            var responsePeerId = pidProp.GetString() ?? "";
            if (responsePeerId == _peerIdBinary) return;
        }

        if (data.TryGetProperty("failure reason", out var failProp))
        {
            OnWarning?.Invoke(failProp.GetString() ?? "tracker failure");
            return;
        }

        if (data.TryGetProperty("warning message", out var warnProp))
            OnWarning?.Invoke(warnProp.GetString() ?? "");

        if (data.TryGetProperty("interval", out var intProp) && intProp.TryGetInt32(out var interval))
            SetAnnounceInterval(interval * 1000);
        else if (data.TryGetProperty("min interval", out var minIntProp) && minIntProp.TryGetInt32(out var minInterval))
            SetAnnounceInterval(minInterval * 1000);

        if (data.TryGetProperty("tracker id", out var tidProp))
            _trackerId = tidProp.GetString();

        if (data.TryGetProperty("complete", out _))
        {
            var stats = new SignalingSwarmStats(
                data.TryGetProperty("complete", out var cp) ? cp.GetInt32() : 0,
                data.TryGetProperty("incomplete", out var ip) ? ip.GetInt32() : 0,
                data.TryGetProperty("downloaders", out var dp) && dp.ValueKind == JsonValueKind.Number ? dp.GetInt32() : null);
            if (_roomKeys.TryGetValue(responseInfoHash, out var rk))
            {
                _others[responseInfoHash] = (stats.Complete + stats.Incomplete - 1, Environment.TickCount64);
                OnSwarmStats?.Invoke(rk, stats);
                AskAgainSoon(responseInfoHash, rk, stats.Complete + stats.Incomplete - 1);
            }
        }

        // Incoming offer from a remote peer — ask handler for an answer and relay it.
        if (data.TryGetProperty("offer", out var offerProp) && data.TryGetProperty("peer_id", out var offerPeerId))
        {
            var remotePeerBinary = offerPeerId.GetString() ?? "";
            var remotePeerId = FromBinaryString(remotePeerBinary);
            var offerIdBinary = data.TryGetProperty("offer_id", out var oidProp) ? (oidProp.GetString() ?? "") : "";
            var offerIdBytes = FromBinaryString(offerIdBinary);
            var offerSdp = offerProp.TryGetProperty("sdp", out var sdpProp) ? (sdpProp.GetString() ?? "") : "";

            if (!_handlers.TryGetValue(responseInfoHash, out var handler))
            {
                if (VerboseLogging)
                    Console.WriteLine($"[TrackerSignaling] Offer for unsubscribed room {responseInfoHash.Length} bytes, dropping.");
                return;
            }

            string? answerSdp;
            try
            {
                answerSdp = await handler.HandleOfferAsync(remotePeerId, offerIdBytes, offerSdp, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                OnWarning?.Invoke($"HandleOfferAsync threw: {ex.Message}");
                return;
            }
            if (string.IsNullOrEmpty(answerSdp)) return;

            var answerMsg = new TrackerAnswerMessage
            {
                InfoHash = responseInfoHash,
                PeerId = _peerIdBinary,
                ToPeerId = remotePeerBinary,
                Answer = new TrackerSdp { Type = "answer", Sdp = answerSdp },
                OfferId = offerIdBinary,
                TrackerId = _trackerId,
            };
            await SendAsync(answerMsg, CancellationToken.None).ConfigureAwait(false);
        }

        // Incoming answer to one of our offers — route to the originating handler.
        if (data.TryGetProperty("answer", out var answerProp) && data.TryGetProperty("offer_id", out var answerOidProp))
        {
            var offerIdBinary = answerOidProp.GetString() ?? "";
            var offerIdHex = BinaryStringToHex(offerIdBinary);

            if (!_pendingOffers.TryRemove(offerIdHex, out var entry))
            {
                if (VerboseLogging)
                    Console.WriteLine($"[TrackerSignaling] Answer for unknown offer_id={offerIdHex[..Math.Min(8, offerIdHex.Length)]}..., dropping.");
                return;
            }
            entry.timer?.Dispose();

            var wire = entry.room.ToWireString();
            if (!_handlers.TryGetValue(wire, out var handler)) return;

            var remotePeerBinary = data.TryGetProperty("peer_id", out var ansPeerProp) ? (ansPeerProp.GetString() ?? "") : "";
            var remotePeerId = FromBinaryString(remotePeerBinary);
            var offerIdBytes = FromBinaryString(offerIdBinary);
            var answerSdp = answerProp.TryGetProperty("sdp", out var aSdpProp) ? (aSdpProp.GetString() ?? "") : "";

            try
            {
                await handler.HandleAnswerAsync(remotePeerId, offerIdBytes, answerSdp, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                OnWarning?.Invoke($"HandleAnswerAsync threw: {ex.Message}");
            }
        }
    }

    private void OnSocketClose(ClientWebSocket ws, bool atOnce = false)
    {
        // Once for each socket: the read loop and CheckConnection can both see its end.
        if (Destroyed || Interlocked.CompareExchange(ref _ws, null, ws) != ws) return;
        try { ws.Abort(); } catch { }
        ws.Dispose();
        if (_connected)
        {
            _connected = false;
            _others.Clear();   // it can come back as another one, or restarted with an empty room
            // A tracker that accepts and drops at once must not be retried at the fast rate forever.
            if (Environment.TickCount64 - _connectedAt < StableConnectionMs) Retries = _retriesBeforeConnect; else _known = true;
            if (_ready.Task.IsCompleted) _ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            OnDisconnected?.Invoke();
        }
        if (atOnce) Retries = 0;
        StartReconnectTimer(atOnce);
    }

    // ========================
    // RECONNECT
    // ========================
    // A tracker that restarts is away for a minute, and until this client is back no peer finds it. The JS bittorrent-tracker waits 20 s doubling, plus up
    // to 5 min of spread, from the first attempt on: one dropped socket hid a live peer for up to 5.5 minutes (2026-12-15), and with the first two
    // attempts made quick, a hub that was away for 40 s still cost its devices minutes (2026-12-29: two of two phones not back after 3 min).
    // So: at most 20 s between attempts for the first minutes, 40 s up to about a quarter of an hour, then 5 min (7.5 with the spread). A tracker that
    // never held a connection may be dead for good, as many public ones are: less than 2 min of quick attempts, then doubling up to an hour.
    private const int StableConnectionMs = 30_000;
    private int _retriesBeforeConnect;
    private long _connectedAt;

    private bool _known; // the tracker has held a connection of this client for StableConnectionMs

    /// <summary>Delay before reconnect attempt <paramref name="attempt"/> (1 = first after a drop), in ms.</summary>
    /// <param name="known">The tracker has worked for this client before.</param>
    internal static int ReconnectDelayMs(int attempt, bool known)
    {
        static int Spread(double from, double to) => RandomNumberGenerator.GetInt32((int)from, (int)to);
        var quick = known ? 30 : 8;
        if (attempt <= 1) return Spread(1_000, 5_000);
        if (attempt == 2) return Spread(5_000, 10_000);
        if (attempt <= (known ? 15 : quick)) return Spread(10_000, 20_000);
        if (attempt <= quick) return Spread(20_000, 40_000);
        var from = Math.Min(60_000 * Math.Pow(2, attempt - quick - 1), known ? 300_000 : ReconnectMaximum);
        return Spread(from, from * 1.5);
    }

    private void StartReconnectTimer(bool atOnce = false)
    {
        if (Destroyed) return;
        Retries++;
        int ms = atOnce ? 0 : ReconnectDelayOverride is { } fixedDelay ? (int)fixedDelay.TotalMilliseconds :
                 ReconnectDelayMs(Retries, _known);

        Reconnecting = true;
        _reconnectTimer?.Dispose();
        _reconnectTimer = new Timer(_ =>
        {
            _ = OpenSocketAsync();
        }, null, ms, Timeout.Infinite);
    }

    // ========================
    // SEND
    // ========================
    private async Task SendAsync(object msg, CancellationToken ct)
    {
        if (Destroyed || _ws?.State != WebSocketState.Open) return;

        var json = BinaryJsonSerializer.Serialize(msg);
        var bytes = Encoding.UTF8.GetBytes(json);

        if (VerboseLogging)
        {
            var preview = json.Length > 200 ? json[..200] + "..." : json;
            Console.WriteLine($"[TrackerSignaling] SEND to {AnnounceUrl}: {preview}");
        }

        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var ws = _ws;
            if (Destroyed || ws?.State != WebSocketState.Open) return;
            await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
        }
        finally { _sendLock.Release(); }
    }

    // ========================
    // ANNOUNCE INTERVAL
    // ========================
    private void SetAnnounceInterval(int ms)
    {
        if (ms <= 0) return;
        _announceTimer?.Dispose();
        // Fire at the tracker-given interval (from the announce response's "interval"/"min interval").
        // The JS reference re-announces every interval to keep pairing newly-arrived peers; we previously
        // left this body empty (announce-once), so a thin initial swarm never grew. ReAnnounceAll re-sends
        // a periodic announce (fresh offers, no event) for every active room.
        _announceTimer = new Timer(_ => ReAnnounceAll(), null, ms, ms);
    }

    /// <summary>Periodic re-announce of every active room at the tracker-given interval. Re-generates fresh
    /// WebRTC offers per room (via the room handler's CreateOffersAsync); the Layer 1-3 dedup collapses offers
    /// to already-connected remotes while pairing newly-arrived peers. Mirrors the JS WebTorrent /
    /// bittorrent-tracker re-announce loop. Ordinary events are cleared; BEP 21 repeats event=paused.</summary>
    private void ReAnnounceAll() => _ = ReAnnounceAllAsync();

    private Task ReAnnounceAllAsync()
    {
        if (Destroyed || Reconnecting || !_connected) return Task.CompletedTask;
        var sends = new List<Task>();
        foreach (var kv in _roomKeys)
        {
            sends.Add(ReAnnounceAsync(kv.Key, kv.Value));
        }
        return Task.WhenAll(sends);
    }

    private Task ReAnnounceAsync(string wire, RoomKey room)
    {
        if (!_lastAnnounceOptions.TryGetValue(wire, out var last) || last.Event == "stopped") return Task.CompletedTask;
        return SendAnnounceAsync(room, new AnnounceOptions
        {
            Event = last.Event == "paused" ? "paused" : null,
            NumWant = last.NumWantNow?.Invoke() ?? last.NumWant,
            Uploaded = last.Uploaded,
            Downloaded = last.Downloaded,
            Left = last.Left,
        });
    }

    // A first connection that fails, or an offer that gets lost on its way, left two peers waiting for the next regular announce: 30 s with our tracker, up to some minutes
    // with others. Three more announces at most, and the count starts again only when nobody is missing any more, or when others came or went and a minute has passed: in a
    // big room somebody always comes or goes, and its tracker is not ours to flood.
    internal static TimeSpan[] AskAgainAfter = { TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(16), TimeSpan.FromSeconds(30) };
    private sealed class Asking { public int Others, Times; public long Since; public bool Waiting; }
    private readonly ConcurrentDictionary<string, Asking> _asking = new();

    private void AskAgainSoon(string wire, RoomKey room, int others)
    {
        if (!_handlers.TryGetValue(wire, out var handler)) return;
        var missing = handler.Missing(others) > 0;
        var asking = _asking.GetOrAdd(wire, _ => new Asking());
        TimeSpan after;
        lock (asking)
        {
            var now = Environment.TickCount64;
            if (!missing || (asking.Others != others && now - asking.Since > 60_000)) { asking.Times = 0; asking.Since = now; }
            asking.Others = others;
            if (!missing || asking.Waiting || asking.Times >= AskAgainAfter.Length) return;
            after = AskAgainAfter[asking.Times++];
            asking.Waiting = true;
        }
        _ = AskAgainAsync(wire, room, asking, after);
    }

    private async Task AskAgainAsync(string wire, RoomKey room, Asking asking, TimeSpan after)
    {
        try
        {
            try { await Task.Delay(after + TimeSpan.FromMilliseconds(Random.Shared.Next(1000)), _lifetimeCts.Token).ConfigureAwait(false); } // not at the same moment as the other side
            finally { lock (asking) asking.Waiting = false; }
            if (Destroyed || Reconnecting || !_connected) return; // it announces when it is back
            if (_handlers.TryGetValue(wire, out var handler) && handler.Missing(asking.Others) > 0) await ReAnnounceAsync(wire, room).ConfigureAwait(false); // the answer brings the next time
        }
        catch (Exception ex) { if (VerboseLogging) Console.WriteLine($"[TrackerSignaling] asking again: {ex.Message}"); }
    }

    // ========================
    // BINARY STRING ENCODING (matches JS hex2bin/bin2hex exactly)
    // ========================
    /// <summary>Bytes → latin1 char-per-byte binary string. Matches JS <c>hex2bin</c>.</summary>
    public static string ToBinaryString(byte[] bytes)
        => new string(bytes.Select(b => (char)b).ToArray());

    /// <summary>Binary string → byte array.</summary>
    public static byte[] FromBinaryString(string binaryString)
    {
        var buf = new byte[binaryString.Length];
        for (int i = 0; i < binaryString.Length; i++) buf[i] = (byte)binaryString[i];
        return buf;
    }

    /// <summary>Binary string → lowercase hex. Matches JS <c>bin2hex</c>.</summary>
    public static string BinaryStringToHex(string binaryString)
        => Convert.ToHexString(FromBinaryString(binaryString)).ToLowerInvariant();

    // ========================
    // DISPOSE
    // ========================
    public async ValueTask DisposeAsync()
    {
        if (Destroyed) return;
        Destroyed = true;
        _connected = false;
        NetworkWatch.Changed -= CheckConnection;
        NetworkWatch.Leaving -= OnLeaving;

        _reconnectTimer?.Dispose();
        _announceTimer?.Dispose();
        _turnRefreshTimer?.Dispose();
        _lifetimeCts.Cancel();
        lock (_turnLock) { _turnRequest?.TrySetException(new ObjectDisposedException(nameof(TrackerSignalingClient))); _turnRequest = null; }
        _readCts?.Cancel();

        foreach (var kvp in _pendingOffers)
            kvp.Value.timer?.Dispose();
        _pendingOffers.Clear();

        if (_ws?.State == WebSocketState.Open)
        {
            // Not for ever: a tracker that has hung never answers the close.
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", limit.Token).ConfigureAwait(false); }
            catch { }
        }
        _ws?.Dispose();
        _ws = null;

        var poolKey = AnnounceUrl + ":" + Convert.ToHexString(LocalPeerId);
        _socketPool.TryRemove(new KeyValuePair<string, TrackerSignalingClient>(poolKey, this));
    }
}

/// <summary>TURN credentials a tracker issued to one client (<see cref="TrackerSignalingClient.RequestTurnCredentialsAsync"/>).</summary>
/// <param name="Urls">The TURN server URLs, for an ICE server entry.</param>
/// <param name="Username">The ephemeral username.</param>
/// <param name="Credential">The password.</param>
/// <param name="TtlSeconds">Their lifetime when issued.</param>
/// <param name="ExpiresAt">When they expire (local clock).</param>
public sealed record TrackerTurnCredentials(IReadOnlyList<string> Urls, string Username, string Credential, int TtlSeconds, DateTimeOffset ExpiresAt);
