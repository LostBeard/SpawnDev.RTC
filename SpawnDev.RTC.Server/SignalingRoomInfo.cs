using System.Collections.Concurrent;

namespace SpawnDev.RTC.Server;

/// <summary>
/// Per-room state on <see cref="TrackerSignalingServer"/>. One instance per distinct
/// 20-byte room key (WebTorrent info_hash) that has at least one connected peer.
/// Rooms auto-remove when the last peer disconnects.
/// </summary>
public sealed class SignalingRoomInfo
{
    /// <summary>
    /// Room key as the raw UTF-16 string the client announced with. The wire
    /// format is a 20-byte latin1 binary string - any byte value is valid.
    /// </summary>
    public string RoomKey { get; }

    /// <summary>
    /// Active peers in this room, keyed by peer id. Thread-safe.
    /// </summary>
    public ConcurrentDictionary<string, SignalingPeer> Peers { get; } = new();

    /// <summary>Current seeder count: peers whose latest announce in this room had <c>left=0</c> (or
    /// <c>completed</c> without <c>left</c>). Reported as <c>complete</c>.</summary>
    public int SeederCount => Peers.Values.Count(p => p.RoomStates.TryGetValue(RoomKey, out var s) && s.IsSeeder);
    /// <summary>Current incomplete count, BEP 21 partial seeds included. Reported as <c>incomplete</c>.</summary>
    public int LeechCount => Peers.Values.Count(p => p.RoomStates.TryGetValue(RoomKey, out var s) && !s.IsSeeder);
    /// <summary>BEP 21: incomplete peers actively downloading, partial seeds excluded. Reported as <c>downloaders</c>.</summary>
    public int DownloaderCount => Peers.Values.Count(p => p.RoomStates.TryGetValue(RoomKey, out var s) && !s.IsSeeder && !s.IsPartialSeed);
    /// <summary>BEP 21: incomplete, upload-only peers whose latest announce was <c>event=paused</c>.</summary>
    public int PartialSeedCount => Peers.Values.Count(p => p.RoomStates.TryGetValue(RoomKey, out var s) && s.IsPartialSeed);

    internal SignalingRoomInfo(string roomKey)
    {
        RoomKey = roomKey;
    }
}
