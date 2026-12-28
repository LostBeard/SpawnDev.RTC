using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Http;

namespace SpawnDev.RTC.Server;

// The HTTP side of the tracker: GET /announce (BEP 3, compact peers of BEP 23 and BEP 7, partial seeds of BEP 21) and GET /scrape
// (BEP 48), for BitTorrent clients that do not speak WebSocket. Off unless TrackerServerOptions.HttpTracker is set.
// They share the rooms and the counts with the WebSocket peers, as in the bittorrent-tracker reference, but not the peer lists:
// a browser cannot be reached at an address and a port, and a TCP client takes no WebRTC offer.
public sealed partial class TrackerSignalingServer
{
    internal const int DefaultPeersPerAnnounce = 50;

    internal TrackerServerOptions Options => _options;

    private int _bitTorrentPeers;
    private long _nextSweep;

    /// <summary>What an announce over HTTP or UDP is answered with.</summary>
    internal readonly record struct BitTorrentAnnounceResult(string? Failure, int Complete, int Incomplete, int Downloaders, BitTorrentPeer[] Peers);

    private async Task HandleHttpAnnounceAsync(HttpContext context)
    {
        if (!AcceptsHttp(context)) return;
        var output = new ArrayBufferWriter<byte>(512);
        var query = ParseQuery(context.Request.QueryString.Value);
        var failure = ReadAnnounce(context, query, out var room, out var peerId, out var endPoint, out var left, out var announceEvent, out var wanted);
        var result = failure != null ? new BitTorrentAnnounceResult(failure, 0, 0, 0, []) : AnnounceBitTorrent(room, endPoint, peerId, announceEvent, left, wanted);
        if (result.Failure != null) WriteFailure(output, result.Failure);
        else WriteAnnounce(output, result, compact: Last(query, "compact") == "1", withPeerIds: Last(query, "no_peer_id") != "1");
        await RespondAsync(context, output);
    }

    /// <summary>
    /// Answers one <c>GET /scrape</c> (BEP 48): the counts of the torrents whose info hashes it names.
    /// <para>Without an <c>info_hash</c> the bittorrent-tracker reference lists every torrent. This one refuses: whoever knows the key
    /// of a room can join it, so the tracker never tells which rooms there are.</para>
    /// </summary>
    public async Task HandleHttpScrapeAsync(HttpContext context)
    {
        if (!_options.HttpTracker)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        if (!AcceptsHttp(context)) return;
        var output = new ArrayBufferWriter<byte>(512);
        // Sorted and each once: the keys of a bencoded dictionary.
        var keys = new SortedSet<string>(StringComparer.Ordinal);
        string? failure = null;
        foreach (var (name, value) in ParseQuery(context.Request.QueryString.Value))
        {
            if (name != "info_hash") continue;
            if (value.Length != 20) failure = "invalid info_hash";
            else keys.Add(value);
        }
        if (failure == null && keys.Count == 0) failure = "info_hash is required: this tracker does not list its torrents";
        if (failure != null) WriteFailure(output, failure);
        else WriteScrape(output, keys);
        await RespondAsync(context, output);
    }

    private bool AcceptsHttp(HttpContext context)
    {
        if (!HttpMethods.IsGet(context.Request.Method))
        {
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            context.Response.Headers.Allow = "GET";
            return false;
        }
        var origin = context.Request.Headers.Origin.ToString();
        if (_options.AllowedOrigins is { Count: > 0 } allowed && origin.Length > 0 && !IsOriginAllowed(origin, allowed))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return false;
        }
        return true;
    }

    private static string? ReadAnnounce(HttpContext context, List<KeyValuePair<string, string>> query, out string room, out string peerId, out IPEndPoint endPoint,
        out long? left, out string? announceEvent, out int wanted)
    {
        room = Last(query, "info_hash") ?? "";
        peerId = Last(query, "peer_id") ?? "";
        endPoint = new IPEndPoint(IPAddress.None, 0);
        left = long.TryParse(Last(query, "left"), NumberStyles.None, CultureInfo.InvariantCulture, out var l) ? l : null;
        announceEvent = Last(query, "event");
        wanted = int.TryParse(Last(query, "numwant"), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) && n >= 0 ? n : DefaultPeersPerAnnounce;
        if (room.Length != 20) return "invalid info_hash";
        if (peerId.Length != 20) return "invalid peer_id";
        if (!ushort.TryParse(Last(query, "port"), NumberStyles.None, CultureInfo.InvariantCulture, out var port)) return "invalid port";
        if (announceEvent is "" or "empty" or "update") announceEvent = null;
        if (announceEvent is not (null or "started" or "stopped" or "completed" or "paused")) return "invalid event";
        // The address the request came from, never the "ip" of the query: with that one anybody could send a whole swarm to a third party.
        if (context.Connection.RemoteIpAddress is not { } address) return "no address";
        endPoint = new IPEndPoint(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address, port);
        return null;
    }

    /// <summary>Takes one announce of a BitTorrent client into its room and picks peers for it. Port 0 (it does not listen) is answered
    /// but not registered, because nobody could reach it. <paramref name="family"/>: only peers with such an address.</summary>
    internal BitTorrentAnnounceResult AnnounceBitTorrent(string key, IPEndPoint endPoint, string peerId, string? announceEvent, long? left, int wanted,
        AddressFamily? family = null)
    {
        SweepBitTorrentPeers();
        SignalingRoomInfo? room;
        if (announceEvent == "stopped" || endPoint.Port == 0)
        {
            // Neither opens a room.
            if (!_rooms.TryGetValue(key, out room)) return new BitTorrentAnnounceResult(null, 0, 0, 0, []);
            if (announceEvent == "stopped")
            {
                if (room.BitTorrentPeers.TryRemove(endPoint, out _)) Interlocked.Decrement(ref _bitTorrentPeers);
                RemoveRoomIfEmpty(room);
                wanted = 0;
            }
        }
        else
        {
            while (true)
            {
                room = _rooms.GetOrAdd(key, k => new SignalingRoomInfo(k));
                room.BitTorrentPeers.TryGetValue(endPoint, out var previous);
                var state = TrackerPeerState.FromAnnounce(announceEvent, left, previous?.State ?? default);
                var peer = new BitTorrentPeer(endPoint, peerId, state, DateTimeOffset.UtcNow);
                if (previous != null)
                {
                    if (!room.BitTorrentPeers.TryUpdate(endPoint, peer, previous)) continue;
                }
                else
                {
                    if (Volatile.Read(ref _bitTorrentPeers) >= _options.MaxBitTorrentPeers)
                    {
                        RemoveRoomIfEmpty(room);
                        return new BitTorrentAnnounceResult("this tracker is full, try again later", 0, 0, 0, []);
                    }
                    if (!room.BitTorrentPeers.TryAdd(endPoint, peer)) continue;
                    Interlocked.Increment(ref _bitTorrentPeers);
                    if (room.BitTorrentPeers.Count > _options.MaxBitTorrentPeersPerRoom) RemoveOldestBitTorrentPeer(room);
                }
                if (announceEvent == "completed" && previous?.State.IsSeeder != true) room.CountCompletion();
                if (_rooms.TryGetValue(key, out var current) && ReferenceEquals(current, room)) break;
                // The room was removed as empty in the same moment: into the one that is there now.
                if (room.BitTorrentPeers.TryRemove(endPoint, out _)) Interlocked.Decrement(ref _bitTorrentPeers);
            }
        }
        return new BitTorrentAnnounceResult(null, room.SeederCount, room.LeechCount, room.DownloaderCount,
            PickBitTorrentPeers(room, endPoint, family, Math.Min(wanted, _options.MaxPeersPerAnnounce)));
    }

    // Any `count` of the room's peers with the same chance for each, without the one that asks.
    private static BitTorrentPeer[] PickBitTorrentPeers(SignalingRoomInfo room, IPEndPoint self, AddressFamily? family, int count)
    {
        if (count <= 0) return [];
        var picked = new List<BitTorrentPeer>(Math.Min(count, 64));
        var seen = 0;
        foreach (var (endPoint, peer) in room.BitTorrentPeers)
        {
            if (endPoint.Equals(self) || family != null && endPoint.AddressFamily != family) continue;
            seen++;
            if (picked.Count < count) picked.Add(peer);
            else if (Random.Shared.Next(seen) is var i && i < count) picked[i] = peer;
        }
        return picked.ToArray();
    }

    // These peers have no connection that ends, so one that vanished is only noticed by its silence. Looks through all rooms, at most
    // once a minute (more often with a very short timeout) and only when somebody announces: without announces nothing grows.
    private void SweepBitTorrentPeers()
    {
        var now = Environment.TickCount64;
        var due = Volatile.Read(ref _nextSweep);
        if (now < due || Interlocked.CompareExchange(ref _nextSweep, now + Math.Min(60_000, 500L * _options.BitTorrentPeerTimeoutSeconds), due) != due) return;
        var cutoff = DateTimeOffset.UtcNow.AddSeconds(-_options.BitTorrentPeerTimeoutSeconds);
        foreach (var room in _rooms.Values)
        {
            foreach (var entry in room.BitTorrentPeers)
                if (entry.Value.LastAnnounce < cutoff && room.BitTorrentPeers.TryRemove(entry)) Interlocked.Decrement(ref _bitTorrentPeers);
            RemoveRoomIfEmpty(room);
        }
    }

    private void RemoveOldestBitTorrentPeer(SignalingRoomInfo room)
    {
        KeyValuePair<IPEndPoint, BitTorrentPeer>? oldest = null;
        foreach (var entry in room.BitTorrentPeers)
            if (oldest == null || entry.Value.LastAnnounce < oldest.Value.Value.LastAnnounce) oldest = entry;
        if (oldest != null && room.BitTorrentPeers.TryRemove(oldest.Value)) Interlocked.Decrement(ref _bitTorrentPeers);
    }

    // Whoever joins puts itself into the room first and then looks whether the room is still listed; here it is the other way round.
    // So one of the two notices the other, and nobody is left in a room that no one can find.
    private void RemoveRoomIfEmpty(SignalingRoomInfo room)
    {
        if (!room.IsEmpty || !_rooms.TryRemove(new KeyValuePair<string, SignalingRoomInfo>(room.RoomKey, room))) return;
        if (!room.IsEmpty) _rooms.TryAdd(room.RoomKey, room);
    }

    private void WriteAnnounce(IBufferWriter<byte> output, in BitTorrentAnnounceResult result, bool compact, bool withPeerIds)
    {
        var w = new BencodeWriter(output);
        w.BeginDictionary();
        w.Text("complete"); w.Integer(result.Complete);
        w.Text("downloaders"); w.Integer(result.Downloaders);
        w.Text("incomplete"); w.Integer(result.Incomplete);
        w.Text("interval"); w.Integer(_options.BitTorrentAnnounceIntervalSeconds);
        w.Text("peers");
        if (compact)
        {
            w.Bytes(Compact(result.Peers, AddressFamily.InterNetwork));
            w.Text("peers6"); w.Bytes(Compact(result.Peers, AddressFamily.InterNetworkV6));
        }
        else
        {
            w.BeginList();
            foreach (var peer in result.Peers)
            {
                w.BeginDictionary();
                w.Text("ip"); w.Text(peer.EndPoint.Address.ToString());
                if (withPeerIds) { w.Text("peer id"); w.Binary(peer.PeerId); }
                w.Text("port"); w.Integer(peer.EndPoint.Port);
                w.End();
            }
            w.End();
        }
        w.End();
    }

    private void WriteScrape(IBufferWriter<byte> output, SortedSet<string> keys)
    {
        var w = new BencodeWriter(output);
        w.BeginDictionary();
        w.Text("files");
        w.BeginDictionary();
        foreach (var key in keys)
        {
            _rooms.TryGetValue(key, out var room);
            w.Binary(key);
            w.BeginDictionary();
            w.Text("complete"); w.Integer(room?.SeederCount ?? 0);
            w.Text("downloaded"); w.Integer(room?.Completions ?? 0);
            w.Text("incomplete"); w.Integer(room?.LeechCount ?? 0);
            w.End();
        }
        w.End();
        w.Text("flags");
        w.BeginDictionary();
        w.Text("min_request_interval"); w.Integer(_options.BitTorrentAnnounceIntervalSeconds);
        w.End();
        w.End();
    }

    private static void WriteFailure(IBufferWriter<byte> output, string reason)
    {
        var w = new BencodeWriter(output);
        w.BeginDictionary();
        w.Text("failure reason"); w.Text(reason);
        w.End();
    }

    // BEP 23 / BEP 7: address and port of each peer of one family, one after the other (6 or 18 bytes each).
    private static byte[] Compact(BitTorrentPeer[] peers, AddressFamily family)
    {
        var count = 0;
        foreach (var peer in peers) if (peer.EndPoint.AddressFamily == family) count++;
        var bytes = new byte[count * (family == AddressFamily.InterNetwork ? 6 : 18)];
        WriteCompact(peers, family, bytes);
        return bytes;
    }

    internal static int WriteCompact(BitTorrentPeer[] peers, AddressFamily family, Span<byte> output)
    {
        var written = 0;
        foreach (var peer in peers)
        {
            if (peer.EndPoint.AddressFamily != family) continue;
            peer.EndPoint.Address.TryWriteBytes(output[written..], out var addressBytes);
            BinaryPrimitives.WriteUInt16BigEndian(output[(written + addressBytes)..], (ushort)peer.EndPoint.Port);
            written += addressBytes + 2;
        }
        return written;
    }

    // A failure is a 200 as well: clients read the reason from the body.
    private static async Task RespondAsync(HttpContext context, ArrayBufferWriter<byte> output)
    {
        context.Response.ContentType = "text/plain";
        context.Response.Headers.CacheControl = "no-store";
        context.Response.ContentLength = output.WrittenCount;
        await context.Response.Body.WriteAsync(output.WrittenMemory, context.RequestAborted);
    }

    private static string? Last(List<KeyValuePair<string, string>> query, string name)
    {
        for (var i = query.Count - 1; i >= 0; i--) if (query[i].Key == name) return query[i].Value;
        return null;
    }

    /// <summary>
    /// The pairs of a query string with one char per BYTE. ASP.NET's own parser reads the escapes as UTF-8, which destroys an info hash.
    /// As in the reference, '+' is a space and a '%' without two hex digits stays as it is.
    /// </summary>
    internal static List<KeyValuePair<string, string>> ParseQuery(string? query)
    {
        var pairs = new List<KeyValuePair<string, string>>();
        foreach (var part in (query ?? "").TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            pairs.Add(eq < 0 ? new(Decode(part), "") : new(Decode(part.AsSpan(0, eq)), Decode(part.AsSpan(eq + 1))));
        }
        return pairs;

        static string Decode(ReadOnlySpan<char> text)
        {
            var result = new StringBuilder(text.Length);
            for (var i = 0; i < text.Length; i++)
            {
                if (text[i] == '%' && i + 2 < text.Length && char.IsAsciiHexDigit(text[i + 1]) && char.IsAsciiHexDigit(text[i + 2]))
                {
                    result.Append((char)byte.Parse(text.Slice(i + 1, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture));
                    i += 2;
                }
                else result.Append(text[i] == '+' ? ' ' : text[i]);
            }
            return result.ToString();
        }
    }
}
