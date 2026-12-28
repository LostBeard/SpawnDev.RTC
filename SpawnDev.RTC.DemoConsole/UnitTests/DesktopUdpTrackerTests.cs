using SpawnDev.RTC.Server;
using SpawnDev.UnitTesting;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace SpawnDev.RTC.DemoConsole.UnitTests
{
    /// <summary>The tracker's UDP side (BEP 15) with real packets on this computer: 127.0.0.1, 127.0.0.2 and ::1 are three different clients.</summary>
    public class DesktopUdpTrackerTests
    {
        private static readonly byte[] Hash = Enumerable.Range(0, 20).Select(i => (byte)(255 - i * 7)).ToArray();

        [TestMethod]
        public async Task UdpTracker_TwoClients_FindEachOther()
        {
            var tracker = new TrackerSignalingServer();
            await using var udp = new UdpTracker(tracker, 0);
            using var first = new Client(udp); using var second = new Client(udp, "127.0.0.2");
            Eq("600 s, 1/0:", await first.AnnounceAsync(6881, 2, left: 0), "the first client");
            Eq("600 s, 1/1: 127.0.0.1:6881", await second.AnnounceAsync(51413, 2, left: 100), "the second client");
            Eq("600 s, 1/1: 127.0.0.2:51413", await first.AnnounceAsync(6881, 0, left: 0), "the first client later");
            Eq("600 s, 1/1: 127.0.0.1:6881", await second.AnnounceAsync(51413, 4, left: 100), "paused");
            Eq(1, tracker.Rooms.Values.Single().PartialSeedCount, "partial seeds");
            Eq("600 s, 2/0: 127.0.0.1:6881", await second.AnnounceAsync(51413, 1, left: 0), "completed");
            Eq("600 s, 1/0:", await second.AnnounceAsync(51413, 3, left: 0), "stopped");
            Eq("1 1 0 | 0 0 0", await first.ScrapeAsync(Hash, new byte[20]), "scrape (seeders, completed, leechers)");   // a finished download stays counted
            Eq("600 s, 1/1: 127.0.0.1:6881", await second.AnnounceAsync(51413, 2, left: -1), "an unknown rest is not finished");
        }

        /// <summary>
        /// Whoever cannot receive at an address gets nothing done in its name: the connection id of one address is no good for another, nor
        /// is a guessed one, and no answer to an unproven sender is longer than what it sent.
        /// </summary>
        [TestMethod]
        public async Task UdpTracker_ForgedSender_DoesNothing()
        {
            var tracker = new TrackerSignalingServer();
            await using var udp = new UdpTracker(tracker, 0);
            using var attacker = new Client(udp); using var victim = new Client(udp, "127.0.0.2");
            var stolen = await attacker.ConnectAsync();
            foreach (var id in new[] { stolen, 0x41727101980, 0, -1 })
            {
                var answer = await victim.SendAsync(Client.Announce(id, 6881, 2, 0));
                Eq("error: connect again", Client.Read(answer), $"announce with the id {id:X}");
                Check(answer!.Length <= 98, "the answer is longer than the request");
                answer = await victim.SendAsync(Client.Scrape(id, Hash));
                Eq("error: connect again", Client.Read(answer), $"scrape with the id {id:X}");
                Check(answer!.Length <= 36, "the answer is longer than the request");
            }
            Eq(0, tracker.Rooms.Count, "rooms");
            // An address in the announce is ignored.
            var request = Client.Announce(stolen, 6881, 2, 0);
            new byte[] { 192, 0, 2, 66 }.CopyTo(request, 84);
            await attacker.SendAsync(request);
            Eq("127.0.0.1:6881", tracker.Rooms.Values.Single().BitTorrentPeers.Keys.Single().ToString(), "the registered address");
        }

        /// <summary>BEP 15: an id is good for two minutes; ours for at most three.</summary>
        [TestMethod]
        public async Task UdpTracker_ConnectionId_Expires()
        {
            var clock = new Clock();
            await using var udp = new UdpTracker(new TrackerSignalingServer(), 0, null, clock);
            using var client = new Client(udp);
            foreach (var start in new[] { 0, 59, 30 })
            {
                clock.Seconds = start + 600;
                var id = await client.ConnectAsync();
                clock.Seconds += 120;
                Eq("600 s, 1/0:", Client.Read(await client.SendAsync(Client.Announce(id, 1, 0, 0))), $"after two minutes, connected at second {start}");
                clock.Seconds += 61;
                Eq("error: connect again", Client.Read(await client.SendAsync(Client.Announce(id, 1, 0, 0))), $"after three minutes, connected at second {start}");
            }
        }

        /// <summary>Broken packets get no answer or a reason, and the next client is served as before.</summary>
        [TestMethod]
        public async Task UdpTracker_BrokenPackets_DoNotStopIt()
        {
            var tracker = new TrackerSignalingServer();
            await using var udp = new UdpTracker(tracker, 0);
            using var client = new Client(udp);
            var id = await client.ConnectAsync();
            var random = new Random(5);
            for (var i = 0; i < 300; i++)
            {
                var junk = new byte[random.Next(0, 200)];
                random.NextBytes(junk);
                if (junk.Length >= 16 && i % 3 != 0) { BinaryPrimitives.WriteInt64BigEndian(junk, id); BinaryPrimitives.WriteInt32BigEndian(junk.AsSpan(8), i % 4); if (junk.Length >= 84) BinaryPrimitives.WriteInt32BigEndian(junk.AsSpan(80), 9); }
                client.Send(junk);
            }
            client.Send(new byte[60_000]);
            // One that is gone before the answer comes.
            using (var gone = new Client(udp)) gone.Send(Client.Connect());
            using var next = new Client(udp, "127.0.0.2");
            Eq("600 s, 1/0:", await next.AnnounceAsync(1, 2, 0), "a client afterwards");
            Eq("error: invalid event", Client.Read(await next.SendAsync(Client.Announce(await next.ConnectAsync(), 1, 5, 0))), "event 5");
        }

        /// <summary>IPv6 clients get IPv6 peers and IPv4 clients IPv4 ones, and a full answer still fits into one packet.</summary>
        [TestMethod]
        public async Task UdpTracker_FamiliesAndPacketSize()
        {
            if (!Socket.OSSupportsIPv6) throw new UnsupportedTestException("no IPv6 here");
            var tracker = new TrackerSignalingServer(new TrackerServerOptions { MaxPeersPerAnnounce = 5000 });
            await using var udp = new UdpTracker(tracker, 0);
            using var four = new Client(udp); using var six = new Client(udp, "::1");
            for (var port = 1; port <= 210; port++) { await four.AnnounceAsync(port, 2, 0); await six.AnnounceAsync(port, 2, 0); }
            foreach (var (client, size, start) in new[] { (four, 6, "127.0.0.1:"), (six, 18, "[::1]:") })
            {
                var answer = await client.SendAsync(Client.Announce(await client.ConnectAsync(), 0, 0, 5, wanted: 5000));
                Check(answer!.Length <= 1232, $"{answer.Length} bytes in one packet");
                var peers = Client.Read(answer, size).Split(": ", 2)[1].Split(' ');
                Eq((1232 - 20) / size, peers.Distinct().Count(), "peers in a full answer");
                Check(peers.All(p => p.StartsWith(start)), "other kinds of addresses in " + string.Join(' ', peers.Take(5)));
                Eq(3, Client.Read(await client.SendAsync(Client.Announce(await client.ConnectAsync(), 0, 0, 5, wanted: 3)), size).Split(": ", 2)[1].Split(' ').Length, "three wanted");
            }
        }

        [TestMethod]
        public async Task UdpTracker_TakenPortThrows_AndDisposeFreesIt()
        {
            var tracker = new TrackerSignalingServer();
            var udp = new UdpTracker(tracker, 0, IPAddress.Loopback);
            var port = udp.LocalEndPoint.Port;
            try { await using var second = new UdpTracker(tracker, port, IPAddress.Loopback); throw new Exception("a second tracker on the same port"); }
            catch (SocketException) { }
            await udp.DisposeAsync(); await udp.DisposeAsync();
            await using var again = new UdpTracker(tracker, port, IPAddress.Loopback);
            using var client = new Client(again);
            Eq("600 s, 1/0:", await client.AnnounceAsync(1, 2, 0), "after the restart");
        }

        private static void Check(bool ok, string failure) { if (!ok) throw new Exception(failure); }
        private static void Eq(object? expected, object? actual, string what) { if (!Equals(expected, actual)) throw new Exception($"{what}: expected '{expected}', got '{actual}'"); }

        private sealed class Clock : TimeProvider
        {
            public long Seconds;
            public override long TimestampFrequency => 1;
            public override long GetTimestamp() => Volatile.Read(ref Seconds);
        }

        private sealed class Client : IDisposable
        {
            private readonly Socket _socket;
            private readonly IPEndPoint _server;
            private readonly int _peerSize;

            public Client(UdpTracker udp, string address = "127.0.0.1")
            {
                var own = IPAddress.Parse(address);
                _peerSize = own.AddressFamily == AddressFamily.InterNetwork ? 6 : 18;
                _socket = new Socket(own.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
                _socket.Bind(new IPEndPoint(own, 0));
                _server = new IPEndPoint(_peerSize == 6 ? IPAddress.Loopback : IPAddress.IPv6Loopback, udp.LocalEndPoint.Port);
            }

            public static byte[] Connect() => Head(0x41727101980, 0, 16);
            public static byte[] Announce(long id, int port, int announceEvent, long left, int wanted = -1)
            {
                var p = Head(id, 1, 98);
                Hash.CopyTo(p, 16); Encoding.ASCII.GetBytes("-XX0001-abcdefghijkl").CopyTo(p, 36);
                BinaryPrimitives.WriteInt64BigEndian(p.AsSpan(64), left); BinaryPrimitives.WriteInt32BigEndian(p.AsSpan(80), announceEvent);
                BinaryPrimitives.WriteInt32BigEndian(p.AsSpan(92), wanted); BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(96), (ushort)port);
                return p;
            }
            public static byte[] Scrape(long id, params byte[][] hashes)
            {
                var p = Head(id, 2, 16 + 20 * hashes.Length);
                for (var i = 0; i < hashes.Length; i++) hashes[i].CopyTo(p, 16 + 20 * i);
                return p;
            }
            private static byte[] Head(long id, int action, int length)
            {
                var p = new byte[length];
                BinaryPrimitives.WriteInt64BigEndian(p, id); BinaryPrimitives.WriteInt32BigEndian(p.AsSpan(8), action);
                BinaryPrimitives.WriteInt32BigEndian(p.AsSpan(12), Random.Shared.Next());
                return p;
            }

            public void Send(byte[] packet) => _socket.SendTo(packet, _server);

            public async Task<byte[]?> SendAsync(byte[] packet)
            {
                Send(packet);
                var buffer = new byte[65536];
                using var limit = new CancellationTokenSource(5000);
                var got = await _socket.ReceiveFromAsync(buffer, SocketFlags.None, _server, limit.Token);
                Check(got.RemoteEndPoint.Equals(_server), "answered from " + got.RemoteEndPoint);
                Check(buffer.AsSpan(4, 4).SequenceEqual(packet.AsSpan(12, 4)), "the transaction id differs");
                return buffer[..got.ReceivedBytes];
            }

            public async Task<long> ConnectAsync()
            {
                var answer = (await SendAsync(Connect()))!;
                Eq(16, answer.Length, "length of the connect answer"); Eq(0, BinaryPrimitives.ReadInt32BigEndian(answer), "action");
                return BinaryPrimitives.ReadInt64BigEndian(answer.AsSpan(8));
            }

            public async Task<string> AnnounceAsync(int port, int announceEvent, long left) => Read(await SendAsync(Announce(await ConnectAsync(), port, announceEvent, left)), _peerSize);

            public async Task<string> ScrapeAsync(params byte[][] hashes)
            {
                var a = (await SendAsync(Scrape(await ConnectAsync(), hashes)))!;
                Eq(2, BinaryPrimitives.ReadInt32BigEndian(a), "action"); Eq(8 + 12 * hashes.Length, a.Length, "length of the scrape answer");
                return string.Join(" | ", hashes.Select((_, i) => string.Join(' ', Enumerable.Range(0, 3).Select(j => BinaryPrimitives.ReadInt32BigEndian(a.AsSpan(8 + 12 * i + 4 * j))))));
            }

            // "interval s, seeders/leechers: peer peer", or "error: ...".
            public static string Read(byte[]? a, int peerSize = 6)
            {
                var action = BinaryPrimitives.ReadInt32BigEndian(a);
                if (action == 3) return "error: " + Encoding.UTF8.GetString(a.AsSpan(8));
                Eq(1, action, "action"); Eq(0, (a!.Length - 20) % peerSize, "rest of the peer list");
                var text = $"{BinaryPrimitives.ReadInt32BigEndian(a.AsSpan(8))} s, {BinaryPrimitives.ReadInt32BigEndian(a.AsSpan(16))}/{BinaryPrimitives.ReadInt32BigEndian(a.AsSpan(12))}:";
                for (var i = 20; i < a.Length; i += peerSize)
                    text += " " + new IPEndPoint(new IPAddress(a.AsSpan(i, peerSize - 2)), BinaryPrimitives.ReadUInt16BigEndian(a.AsSpan(i + peerSize - 2)));
                return text;
            }

            public void Dispose() => _socket.Dispose();
        }
    }
}
