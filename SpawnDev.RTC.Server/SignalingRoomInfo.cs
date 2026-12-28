using System.Collections.Concurrent;
using System.Net;

namespace SpawnDev.RTC.Server;

/// <summary>
/// Per-room state on <see cref="TrackerSignalingServer"/>. One instance per distinct
/// 20-byte room key (WebTorrent info_hash) that has at least one peer.
/// Rooms auto-remove when the last peer is gone.
/// </summary>
public sealed class SignalingRoomInfo
{
    /// <summary>
    /// Room key as the raw UTF-16 string the client announced with. The wire
    /// format is a 20-byte latin1 binary string - any byte value is valid.
    /// </summary>
    public string RoomKey { get; }

    /// <summary>
    /// Active WebSocket peers in this room, keyed by peer id. Thread-safe.
    /// </summary>
    public ConcurrentDictionary<string, SignalingPeer> Peers { get; } = new();

    /// <summary>BitTorrent clients that announced over HTTP (<see cref="TrackerServerOptions.HttpTracker"/>) or UDP (<see cref="UdpTracker"/>), keyed by address and port.
    /// Thread-safe. The counts below include them.</summary>
    public ConcurrentDictionary<IPEndPoint, BitTorrentPeer> BitTorrentPeers { get; } = new();

    /// <summary>How often a BitTorrent client reported a finished download (<c>event=completed</c>) since the room exists.
    /// Reported as <c>downloaded</c> by a scrape.</summary>
    public int Completions => _completions;
    private int _completions;
    internal void CountCompletion() => Interlocked.Increment(ref _completions);

    internal bool IsEmpty => Peers.IsEmpty && BitTorrentPeers.IsEmpty;

    /// <summary>Current seeder count: peers whose latest announce in this room had <c>left=0</c> (or
    /// <c>completed</c> without <c>left</c>). Reported as <c>complete</c>.</summary>
    public int SeederCount => Peers.Values.Count(p => p.RoomStates.TryGetValue(RoomKey, out var s) && s.IsSeeder) + BitTorrentPeers.Values.Count(p => p.State.IsSeeder);
    /// <summary>Current incomplete count, BEP 21 partial seeds included. Reported as <c>incomplete</c>.</summary>
    public int LeechCount => Peers.Values.Count(p => p.RoomStates.TryGetValue(RoomKey, out var s) && !s.IsSeeder) + BitTorrentPeers.Values.Count(p => !p.State.IsSeeder);
    /// <summary>BEP 21: incomplete peers actively downloading, partial seeds excluded. Reported as <c>downloaders</c>.</summary>
    public int DownloaderCount => Peers.Values.Count(p => p.RoomStates.TryGetValue(RoomKey, out var s) && !s.IsSeeder && !s.IsPartialSeed)
        + BitTorrentPeers.Values.Count(p => !p.State.IsSeeder && !p.State.IsPartialSeed);
    /// <summary>BEP 21: incomplete, upload-only peers whose latest announce was <c>event=paused</c>.</summary>
    public int PartialSeedCount => Peers.Values.Count(p => p.RoomStates.TryGetValue(RoomKey, out var s) && s.IsPartialSeed) + BitTorrentPeers.Values.Count(p => p.State.IsPartialSeed);

    internal SignalingRoomInfo(string roomKey)
    {
        RoomKey = roomKey;
    }
}
