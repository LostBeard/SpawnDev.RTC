using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace SpawnDev.RTC.Server;

/// <summary>
/// The UDP side of a tracker (BEP 15): <c>udp://host:port</c>, for BitTorrent clients. It shares the rooms of the
/// <see cref="TrackerSignalingServer"/> it is made for with the clients that announce over HTTP and WebSocket.
/// Usually started with <c>app.UseRtcUdpTracker(tracker)</c>.
/// </summary>
/// <remarks>
/// The sender of a UDP packet is easily forged, so nothing is done for an address before it has shown that it receives what is sent
/// to it: the connection id it has to repeat is made from its address. No answer to an unproven address is longer than the request.
/// The address inside an announce is ignored; the bittorrent-tracker reference believes it, and hands out the same connection id to everybody.
/// </remarks>
public sealed class UdpTracker : IAsyncDisposable
{
    private const long ProtocolId = 0x41727101980;
    private const int ConnectAction = 0, AnnounceAction = 1, ScrapeAction = 2, ErrorAction = 3;
    // BEP 15: a client uses its id for one minute, a tracker accepts it for two. With periods of a minute that is this one and the two before.
    private const long IdPeriodMs = 60_000;
    private const int IdPeriods = 3;
    // An answer has to fit into one packet on any line (1280 bytes with IPv6, less the headers).
    private const int MaxPacket = 1232;
    private const int MaxScrapeHashes = 74;

    private readonly TrackerSignalingServer _tracker;
    private readonly Socket _socket;
    private readonly CancellationTokenSource _stop = new();
    private readonly byte[] _secret = RandomNumberGenerator.GetBytes(32);
    private readonly TimeProvider _clock;
    private readonly long _started;
    private readonly Task _loop;

    /// <summary>The address and port it listens on.</summary>
    public IPEndPoint LocalEndPoint { get; }

    /// <summary>Opens the socket and starts answering. Throws when the port is taken.</summary>
    /// <param name="tracker">The tracker whose rooms it serves.</param>
    /// <param name="port">The UDP port; 0 takes a free one (<see cref="LocalEndPoint"/>). 6969 is usual.</param>
    /// <param name="address">The address to listen on; null = all, IPv4 and IPv6.</param>
    /// <param name="clock">The clock for the age of connection ids; null = the system's.</param>
    public UdpTracker(TrackerSignalingServer tracker, int port = 6969, IPAddress? address = null, TimeProvider? clock = null)
    {
        _tracker = tracker;
        _clock = clock ?? TimeProvider.System;
        _started = _clock.GetTimestamp();
        address ??= Socket.OSSupportsIPv6 ? IPAddress.IPv6Any : IPAddress.Any;
        _socket = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            if (address.Equals(IPAddress.IPv6Any)) _socket.DualMode = true;
            if (OperatingSystem.IsWindows())
            {
                // Otherwise Windows reports a client that has gone (ICMP "port unreachable") as an error of the next receive.
                const int SIO_UDP_CONNRESET = -1744830452;
                _socket.IOControl(SIO_UDP_CONNRESET, [0, 0, 0, 0], null);
            }
            _socket.ReceiveBufferSize = 1 << 20; // With the 64 KB that Windows gives, requests are lost when a burst comes while the processor is busy; a client asks again only after 15 s.
            _socket.Bind(new IPEndPoint(address, port));
        }
        catch
        {
            _socket.Dispose();
            throw;
        }
        LocalEndPoint = (IPEndPoint)_socket.LocalEndPoint!;
        _loop = Task.Run(ReceiveAsync);
    }

    private async Task ReceiveAsync()
    {
        var request = new byte[65536];   // any packet: Windows reports one that does not fit as an error
        var failures = 0;
        var answer = new byte[MaxPacket];
        var any = new IPEndPoint(_socket.AddressFamily == AddressFamily.InterNetwork ? IPAddress.Any : IPAddress.IPv6Any, 0);
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                var got = await _socket.ReceiveFromAsync(request, SocketFlags.None, any, _stop.Token);
                failures = 0;
                var length = Answer(request.AsSpan(0, got.ReceivedBytes), (IPEndPoint)got.RemoteEndPoint, answer);
                if (length > 0) await _socket.SendToAsync(answer.AsMemory(0, length), SocketFlags.None, got.RemoteEndPoint, _stop.Token);
            }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (Exception ex)
            {
                // One bad packet or one unreachable client must not end the tracker for the others.
                _tracker.Options.Log?.Invoke($"[RTC.Server] UDP tracker: {ex.Message}");
                // A socket that fails again and again without a packet in between must not take a processor core.
                if (++failures > 10) await Task.Delay(200);
            }
        }
    }

    // Writes the answer to one packet and returns its length; 0 = none.
    private int Answer(ReadOnlySpan<byte> request, IPEndPoint sender, Span<byte> answer)
    {
        if (request.Length < 16) return 0;
        var address = sender.Address.IsIPv4MappedToIPv6 ? sender.Address.MapToIPv4() : sender.Address;
        var id = BinaryPrimitives.ReadInt64BigEndian(request);
        var action = BinaryPrimitives.ReadInt32BigEndian(request[8..]);
        request.Slice(12, 4).CopyTo(answer[4..]);   // the transaction id, in every answer
        if (action == ConnectAction)
        {
            if (id != ProtocolId) return 0;
            BinaryPrimitives.WriteInt32BigEndian(answer, ConnectAction);
            BinaryPrimitives.WriteInt64BigEndian(answer[8..], ConnectionId(address, Period));
            return 16;
        }
        if (action == AnnounceAction && request.Length < 98 || action == ScrapeAction && request.Length < 36) return 0;
        if (action is not (AnnounceAction or ScrapeAction)) return 0;
        if (!IsOurId(address, id)) return Error(answer, "connect again");
        return action == AnnounceAction ? Announce(request, address, answer) : Scrape(request, answer);
    }

    private int Announce(ReadOnlySpan<byte> request, IPAddress address, Span<byte> answer)
    {
        string? announceEvent;
        switch (BinaryPrimitives.ReadInt32BigEndian(request[80..]))
        {
            case 0: announceEvent = null; break;
            case 1: announceEvent = "completed"; break;
            case 2: announceEvent = "started"; break;
            case 3: announceEvent = "stopped"; break;
            case 4: announceEvent = "paused"; break;   // BEP 21, the number of the bittorrent-tracker reference
            default: return Error(answer, "invalid event");
        }
        var left = BinaryPrimitives.ReadInt64BigEndian(request[64..]);
        var wanted = BinaryPrimitives.ReadInt32BigEndian(request[92..]);
        var peerSize = address.AddressFamily == AddressFamily.InterNetwork ? 6 : 18;
        var result = _tracker.AnnounceBitTorrent(
            Encoding.Latin1.GetString(request.Slice(16, 20)),
            new IPEndPoint(address, BinaryPrimitives.ReadUInt16BigEndian(request[96..])),
            Encoding.Latin1.GetString(request.Slice(36, 20)),
            announceEvent,
            left < 0 ? long.MaxValue : left,   // "unknown" is sent as -1: not finished
            Math.Min(wanted < 0 ? TrackerSignalingServer.DefaultPeersPerAnnounce : wanted, (MaxPacket - 20) / peerSize),
            address.AddressFamily);   // the answer has room for one kind of address only
        if (result.Failure != null) return Error(answer, result.Failure);
        BinaryPrimitives.WriteInt32BigEndian(answer, AnnounceAction);
        BinaryPrimitives.WriteInt32BigEndian(answer[8..], _tracker.Options.BitTorrentAnnounceIntervalSeconds);
        BinaryPrimitives.WriteInt32BigEndian(answer[12..], result.Incomplete);
        BinaryPrimitives.WriteInt32BigEndian(answer[16..], result.Complete);
        return 20 + TrackerSignalingServer.WriteCompact(result.Peers, address.AddressFamily, answer[20..]);
    }

    private int Scrape(ReadOnlySpan<byte> request, Span<byte> answer)
    {
        var count = Math.Min((request.Length - 16) / 20, MaxScrapeHashes);
        BinaryPrimitives.WriteInt32BigEndian(answer, ScrapeAction);
        for (var i = 0; i < count; i++)
        {
            _tracker.Rooms.TryGetValue(Encoding.Latin1.GetString(request.Slice(16 + 20 * i, 20)), out var room);
            var to = answer[(8 + 12 * i)..];
            BinaryPrimitives.WriteInt32BigEndian(to, room?.SeederCount ?? 0);
            BinaryPrimitives.WriteInt32BigEndian(to[4..], room?.Completions ?? 0);
            BinaryPrimitives.WriteInt32BigEndian(to[8..], room?.LeechCount ?? 0);
        }
        return 8 + 12 * count;
    }

    private static int Error(Span<byte> answer, string message)
    {
        BinaryPrimitives.WriteInt32BigEndian(answer, ErrorAction);
        return 8 + Encoding.UTF8.GetBytes(message, answer[8..]);
    }

    private long Period => (long)_clock.GetElapsedTime(_started).TotalMilliseconds / IdPeriodMs;

    private bool IsOurId(IPAddress address, long id)
    {
        var period = Period;
        for (var i = 0; i < IdPeriods; i++) if (ConnectionId(address, period - i) == id) return true;
        return false;
    }

    // Nothing is kept per client. Made from the address without the port, because some routers change the port between two packets.
    private long ConnectionId(IPAddress address, long period)
    {
        Span<byte> data = stackalloc byte[24];
        BinaryPrimitives.WriteInt64BigEndian(data, period);
        address.TryWriteBytes(data[8..], out var written);
        Span<byte> hash = stackalloc byte[32];
        HMACSHA256.HashData(_secret, data[..(8 + written)], hash);
        return BinaryPrimitives.ReadInt64BigEndian(hash);
    }

    /// <summary>Stops answering and closes the socket. The rooms stay with the tracker.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_stop.IsCancellationRequested) return;
        _stop.Cancel();
        await _loop;
        _socket.Dispose();
        _stop.Dispose();
    }
}
