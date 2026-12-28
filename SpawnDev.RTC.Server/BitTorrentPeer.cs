using System.Net;

namespace SpawnDev.RTC.Server;

/// <summary>
/// A BitTorrent client that announced over HTTP (BEP 3) or UDP (BEP 15): it is reached at an address and a port, not over a WebSocket.
/// One per address and port in a room.
/// </summary>
public sealed class BitTorrentPeer
{
    /// <summary>The address the announce came from and the port the client listens on.</summary>
    public IPEndPoint EndPoint { get; }

    /// <summary>The 20 bytes of the client's peer id, one char per byte (latin1), as in <see cref="SignalingPeer.PeerId"/>.
    /// Anyone can claim any id here, so it proves nothing.</summary>
    public string PeerId { get; }

    /// <summary>Seeder, partial seed or downloader, from its latest announce.</summary>
    public TrackerPeerState State { get; }

    /// <summary>When it announced last (UTC).</summary>
    public DateTimeOffset LastAnnounce { get; }

    internal BitTorrentPeer(IPEndPoint endPoint, string peerId, TrackerPeerState state, DateTimeOffset lastAnnounce)
    {
        EndPoint = endPoint;
        PeerId = peerId;
        State = state;
        LastAnnounce = lastAnnounce;
    }
}
