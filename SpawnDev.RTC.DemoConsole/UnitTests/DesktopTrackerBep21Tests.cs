using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using SpawnDev.RTC.Server;
using SpawnDev.RTC.Signaling;
using SpawnDev.UnitTesting;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace SpawnDev.RTC.DemoConsole.UnitTests
{
    /// <summary>
    /// BEP 21 partial-seed accounting in the tracker (https://www.bittorrent.org/beps/bep_0021.html), over a real
    /// <see cref="TrackerSignalingServer"/> on a local Kestrel listener and real WebSockets - no mocks.
    /// Contributed by jasminsehic (PR #1, merged 2026-12-07); moved here from PlaywrightMultiTest so the desktop lane
    /// runs them. Red-checked: with <c>TrackerPeerState.FromAnnounce</c> ignoring "paused" all five fail; with the
    /// client re-announce dropping "paused" the client test fails on its post-re-announce PartialSeedCount check.
    /// </summary>
    public class DesktopTrackerBep21Tests
    {
        private const string RoomA = "bbbbbbbbbbbbbbbbbbbb";
        private const string RoomB = "cccccccccccccccccccc";

        [TestMethod]
        public Task Bep21_StateTransitions_ReplaceStickySeederStateAndHandleMissingLeft()
        {
            var seed = TrackerPeerState.FromAnnounce("completed", 0);
            Check(seed.IsSeeder && !seed.IsPartialSeed, "completed/left=0 must be a seeder");

            var active = TrackerPeerState.FromAnnounce(null, 4, seed);
            Check(!active.IsSeeder && !active.IsPartialSeed, "left>0 after seeding must be an active downloader");

            var paused = TrackerPeerState.FromAnnounce("paused", 4, active);
            Check(!paused.IsSeeder && paused.IsPartialSeed, "paused must be a partial seed");

            var resumed = TrackerPeerState.FromAnnounce(null, 4, paused);
            Check(!resumed.IsPartialSeed, "a normal announce must clear partial seed");

            // Event has priority: never count a peer explicitly saying paused as a full seed.
            var inconsistent = TrackerPeerState.FromAnnounce("paused", 0);
            Check(inconsistent.IsPartialSeed && !inconsistent.IsSeeder, "paused with left=0 must stay a partial seed");

            Check(TrackerPeerState.FromAnnounce(null, null, seed).IsSeeder, "missing left must keep the previous seeder state");
            Check(TrackerPeerState.FromAnnounce("started", 0).IsSeeder, "started with left=0 must be a seeder");
            return Task.CompletedTask;
        }

        [TestMethod]
        public async Task Bep21_WebSocketTracker_TracksPartialSeedsAndTransitionsInAnnounceResponses()
        {
            await using var host = await TrackerHost.StartAsync();
            using var seed = await host.ConnectAsync();
            using var partial = await host.ConnectAsync();
            using var downloader = await host.ConnectAsync();

            await host.AnnounceAsync(seed, RoomA, "aaaaaaaaaaaaaaaaaaaa", "started", 0);
            await host.AnnounceAsync(partial, RoomA, "dddddddddddddddddddd", "paused", 1024);
            var totals = await host.AnnounceAsync(downloader, RoomA, "eeeeeeeeeeeeeeeeeeee", "started", 8192);
            CheckCounts(totals, complete: 1, incomplete: 2, downloaders: 1);
            var room = host.Server.Rooms[RoomA];
            Eq(1, room.PartialSeedCount, "PartialSeedCount");

            // Repeated paused announces must NOT increment downloaders.
            totals = await host.AnnounceAsync(partial, RoomA, "dddddddddddddddddddd", "paused", 1024);
            CheckCounts(totals, 1, 2, 1);

            totals = await host.AnnounceAsync(partial, RoomA, "dddddddddddddddddddd", null, 1024);
            CheckCounts(totals, 1, 2, 2);

            // A former full seed can become incomplete; the seeder bit is not sticky.
            totals = await host.AnnounceAsync(seed, RoomA, "aaaaaaaaaaaaaaaaaaaa", null, 64);
            CheckCounts(totals, 0, 3, 3);

            totals = await host.AnnounceAsync(downloader, RoomA, "eeeeeeeeeeeeeeeeeeee", "stopped", 8192);
            CheckCounts(totals, 0, 2, 2);
            Eq(2, room.Peers.Count, "room peer count after stopped");
        }

        [TestMethod]
        public async Task Bep21_SharedWebSocket_TracksIndependentCompletionStatePerRoom()
        {
            await using var host = await TrackerHost.StartAsync();
            using var peer = await host.ConnectAsync();

            CheckCounts(await host.AnnounceAsync(peer, RoomA, "aaaaaaaaaaaaaaaaaaaa", "completed", 0), 1, 0, 0);
            CheckCounts(await host.AnnounceAsync(peer, RoomB, "aaaaaaaaaaaaaaaaaaaa", "paused", 17), 0, 1, 0);
            CheckCounts(await host.AnnounceAsync(peer, RoomA, "aaaaaaaaaaaaaaaaaaaa", null, 0), 1, 0, 0);
            CheckCounts(await host.AnnounceAsync(peer, RoomB, "aaaaaaaaaaaaaaaaaaaa", "paused", 17), 0, 1, 0);
            Eq(1, host.Server.Rooms[RoomA].SeederCount, "RoomA SeederCount");
            Eq(1, host.Server.Rooms[RoomB].PartialSeedCount, "RoomB PartialSeedCount");
        }

        [TestMethod]
        public async Task Bep21_PartialSeed_RemainsDiscoverableAndReceivesForwardedOffers()
        {
            await using var host = await TrackerHost.StartAsync();
            using var partial = await host.ConnectAsync();
            using var active = await host.ConnectAsync();

            await host.AnnounceAsync(partial, RoomA, "pppppppppppppppppppp", "paused", 123);
            var announce = new
            {
                action = "announce", info_hash = RoomA, peer_id = "aaaaaaaaaaaaaaaaaaaa",
                @event = "started", left = 321, numwant = 1,
                offers = new[] { new { offer_id = "offer-01", offer = new { type = "offer", sdp = "test-sdp" } } }
            };
            await TrackerHost.SendAsync(active, JsonSerializer.Serialize(announce));
            using var response = await TrackerHost.ReceiveAsync(active);
            CheckCounts(response.RootElement, 0, 2, 1);

            using var relay = await TrackerHost.ReceiveAsync(partial);
            var frame = relay.RootElement;
            Eq("announce", frame.GetProperty("action").GetString(), "relayed action");
            Eq("aaaaaaaaaaaaaaaaaaaa", frame.GetProperty("peer_id").GetString(), "relayed peer_id");
            Eq("offer-01", frame.GetProperty("offer_id").GetString(), "relayed offer_id");
            Eq("test-sdp", frame.GetProperty("offer").GetProperty("sdp").GetString(), "relayed sdp");
        }

        [TestMethod]
        public async Task Bep21_RtcSignalingClient_ReannouncePreservesPausedAndReportsDownloaderStats()
        {
            await using var host = await TrackerHost.StartAsync(intervalSeconds: 1);
            var room = RoomKey.FromBytes(Encoding.ASCII.GetBytes(RoomA));
            await using var client = new TrackerSignalingClient(host.Endpoint.ToString(),
                Enumerable.Repeat((byte)'c', 20).ToArray());
            var stats = new System.Collections.Concurrent.ConcurrentQueue<SignalingSwarmStats>();
            client.OnSwarmStats += (key, value) =>
            {
                if (key == room) stats.Enqueue(value);
            };
            for (int i = 0; i < 50 && !client.IsConnected; i++)
                await Task.Delay(100);
            Check(client.IsConnected, "RTC signaling socket did not connect");

            await client.AnnounceAsync(room, new AnnounceOptions { Event = "paused", Left = 77, NumWant = 0 });

            for (int i = 0; i < 50 &&
                (!host.Server.Rooms.TryGetValue(RoomA, out var r) || r.PartialSeedCount != 1); i++)
                await Task.Delay(100);
            Eq(1, host.Server.Rooms[RoomA].PartialSeedCount, "PartialSeedCount after paused");
            // The tracker re-announce interval is 1 s: after two periodic announces the peer must still be paused,
            // not reclassified as a downloader.
            await Task.Delay(2200);
            Eq(1, host.Server.Rooms[RoomA].PartialSeedCount, "PartialSeedCount after periodic re-announce");
            Eq(0, host.Server.Rooms[RoomA].DownloaderCount, "DownloaderCount after periodic re-announce");
            Check(stats.Any(s => s.Downloaders == 0), "no swarm stats with downloaders=0 were reported");

            await client.AnnounceAsync(room, new AnnounceOptions { Left = 77, NumWant = 0 });
            for (int i = 0; i < 50 && host.Server.Rooms[RoomA].DownloaderCount != 1; i++)
                await Task.Delay(100);
            Eq(0, host.Server.Rooms[RoomA].PartialSeedCount, "PartialSeedCount after resume");
            Eq(1, host.Server.Rooms[RoomA].DownloaderCount, "DownloaderCount after resume");
            for (int i = 0; i < 50 && !stats.Any(s => s.Downloaders == 1); i++)
                await Task.Delay(100);
            Check(stats.Any(s => s.Downloaders == 1), "no swarm stats with downloaders=1 were reported");
        }

        /// <summary>
        /// An announce whose offers are still being built must not land on the tracker AFTER a newer announce with
        /// its older stats: a download that completes (announces "completed", left=0) while a regular announce is
        /// gathering offers must stay a seeder. Found in the WebTorrent 4.2.14 gate on SpawnDev.RTC.Server 2.5.13,
        /// whose per-announce seeder state made the stale left visible.
        /// </summary>
        [TestMethod]
        public async Task Bep21_RtcSignalingClient_SlowOffers_SendTheNewestStats()
        {
            await using var host = await TrackerHost.StartAsync();
            var room = RoomKey.FromBytes(Encoding.ASCII.GetBytes(RoomA));
            await using var client = new TrackerSignalingClient(host.Endpoint.ToString(),
                Enumerable.Repeat((byte)'s', 20).ToArray());
            var handler = new GatedOfferHandler();
            client.Subscribe(room, handler);
            for (int i = 0; i < 50 && !client.IsConnected; i++)
                await Task.Delay(100);
            Check(client.IsConnected, "RTC signaling socket did not connect");

            // A regular announce while downloading (left 500) starts building offers, and is held there.
            var slow = client.AnnounceAsync(room, new AnnounceOptions { Left = 500, NumWant = 5 });
            await handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // The download completes meanwhile: "completed" builds no offers, so it reaches the tracker first.
            await client.AnnounceAsync(room, new AnnounceOptions { Event = "completed", Left = 0, NumWant = 5 });
            for (int i = 0; i < 50 && (!host.Server.Rooms.TryGetValue(RoomA, out var r) || r.SeederCount != 1); i++)
                await Task.Delay(100);
            Eq(1, host.Server.Rooms[RoomA].SeederCount, "SeederCount after completed");

            // The held announce now goes out. It must carry the newest stats (left 0), not the left 500 it started with.
            handler.Release.SetResult();
            await slow.WaitAsync(TimeSpan.FromSeconds(10));
            for (int i = 0; i < 20; i++)
            {
                Eq(1, host.Server.Rooms[RoomA].SeederCount, "SeederCount after the held announce landed");
                await Task.Delay(50);
            }
            Eq(0, host.Server.Rooms[RoomA].DownloaderCount, "DownloaderCount after the held announce landed");
        }

        /// <summary>
        /// A room that is LEFT ("stopped" then Unsubscribe, as SpawnDev.WebTorrent does when a torrent is removed) while
        /// an announce is still building its offers must stay left: the held announce must not put the peer back into
        /// the room. Found in the SpawnDev.WebTorrent 4.2.14 gate (a removed seeder reappeared on the tracker).
        /// </summary>
        [TestMethod]
        public async Task RtcSignalingClient_SlowOffers_AfterStoppedAndUnsubscribe_DoNotRejoin()
        {
            await using var host = await TrackerHost.StartAsync();
            var room = RoomKey.FromBytes(Encoding.ASCII.GetBytes(RoomA));
            await using var client = new TrackerSignalingClient(host.Endpoint.ToString(),
                Enumerable.Repeat((byte)'g', 20).ToArray());
            var handler = new GatedOfferHandler();
            client.Subscribe(room, handler);
            for (int i = 0; i < 50 && !client.IsConnected; i++)
                await Task.Delay(100);
            Check(client.IsConnected, "RTC signaling socket did not connect");

            await client.AnnounceAsync(room, new AnnounceOptions { Event = "completed", Left = 0, NumWant = 5 });
            for (int i = 0; i < 50 && (!host.Server.Rooms.TryGetValue(RoomA, out var r) || r.Peers.Count != 1); i++)
                await Task.Delay(100);
            Eq(1, host.Server.Rooms[RoomA].Peers.Count, "room peers after joining");

            // A regular announce starts building offers and is held there...
            var slow = client.AnnounceAsync(room, new AnnounceOptions { Left = 0, NumWant = 5 });
            await handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // ...while the consumer leaves the room.
            await client.AnnounceAsync(room, new AnnounceOptions { Event = "stopped", Left = 0 });
            client.Unsubscribe(room);
            for (int i = 0; i < 50 && host.Server.Rooms.TryGetValue(RoomA, out var r2) && r2.Peers.Count != 0; i++)
                await Task.Delay(100);
            Eq(0, host.Server.Rooms.TryGetValue(RoomA, out var left) ? left.Peers.Count : 0, "room peers after stopped");

            handler.Release.SetResult();
            await slow.WaitAsync(TimeSpan.FromSeconds(10));
            for (int i = 0; i < 20; i++)
            {
                Eq(0, host.Server.Rooms.TryGetValue(RoomA, out var after) ? after.Peers.Count : 0,
                    "room peers after the held announce (the peer rejoined the room it left)");
                await Task.Delay(50);
            }
        }

        /// <summary>A room handler whose offer generation waits until released (a slow ICE gather), producing no offers.</summary>
        private sealed class GatedOfferHandler : ISignalingRoomHandler
        {
            public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public async Task<IReadOnlyList<SignalingOffer>> CreateOffersAsync(int count, CancellationToken ct)
            {
                Entered.TrySetResult();
                await Release.Task.WaitAsync(ct);
                return Array.Empty<SignalingOffer>();
            }

            public Task<string?> HandleOfferAsync(byte[] remotePeerId, byte[] offerId, string offerSdp, CancellationToken ct)
                => Task.FromResult<string?>(null);

            public Task HandleAnswerAsync(byte[] remotePeerId, byte[] offerId, string answerSdp, CancellationToken ct)
                => Task.CompletedTask;
        }

        private static void Check(bool condition, string failure)
        {
            if (!condition) throw new Exception(failure);
        }

        /// <summary>
        /// A live peer between two announces is never cut off because someone else announces. hub.spawndev.com asked for an announce
        /// every 120 s and evicted after a fixed 60 s: a seeder quiet for 71 s lost its socket the second a downloader joined, and
        /// the downloader found nobody (2026-12-15).
        /// </summary>
        [TestMethod(Timeout = 120000)]
        public async Task Tracker_QuietPeerWithinTheInterval_KeepsItsSocketAndGetsTheOffer()
        {
            foreach (var interval in new[] { 10, 30, 120, 600 })
                if (new TrackerServerOptions { AnnounceIntervalSeconds = interval }.PeerTimeoutSeconds is var t && t < interval * 2)
                    throw new Exception($"interval {interval} s gives a default peer timeout of {t} s: healthy peers are evicted between announces");

            await using var host = await TrackerHost.StartAsync(intervalSeconds: 120, useDefaultPeerTimeout: true);
            var hash = new string('q', 20);
            using var seeder = await host.ConnectAsync();
            await host.AnnounceAsync(seeder, hash, new string('s', 20), "started", 0);
            await Task.Delay(TimeSpan.FromSeconds(65));   // past the old fixed 60 s, well within the 120 s interval

            using var joiner = await host.ConnectAsync();
            await TrackerHost.SendAsync(joiner, JsonSerializer.Serialize(new
            {
                action = "announce", info_hash = hash, peer_id = new string('j', 20), @event = "started", left = 1, numwant = 1,
                offers = new[] { new { offer = new { type = "offer", sdp = "v=0" }, offer_id = new string('o', 20) } }
            }));
            using (var reply = await TrackerHost.ReceiveAsync(joiner))
                CheckCounts(reply.RootElement, 1, 1, 1);
            using var offer = await TrackerHost.ReceiveAsync(seeder);   // throws when the tracker closed the seeder's socket
            Eq(new string('j', 20), offer.RootElement.GetProperty("peer_id").GetString(), "the seeder must receive the joiner's offer");
        }

        /// <summary>
        /// A peer that reconnected stays in its room when its old socket ends later. The old socket's end used to remove the peer by its id,
        /// so the new registration went with it and nobody found the peer until its next announce.
        /// </summary>
        [TestMethod(Timeout = 30000)]
        public async Task Tracker_OldSocketEndsAfterThePeerReconnected_PeerStays()
        {
            await using var host = await TrackerHost.StartAsync(intervalSeconds: 120, useDefaultPeerTimeout: true);
            var hash = new string('r', 20);
            var seederId = new string('s', 20);
            using var oldSocket = await host.ConnectAsync();
            await host.AnnounceAsync(oldSocket, hash, seederId, "started", 0);
            using var newSocket = await host.ConnectAsync();
            await host.AnnounceAsync(newSocket, hash, seederId, "started", 0);
            await oldSocket.CloseAsync(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
            await Task.Delay(500);   // the server cleans up right after its half of the close

            using var joiner = await host.ConnectAsync();
            await TrackerHost.SendAsync(joiner, JsonSerializer.Serialize(new
            {
                action = "announce", info_hash = hash, peer_id = new string('j', 20), @event = "started", left = 1, numwant = 1,
                offers = new[] { new { offer = new { type = "offer", sdp = "v=0" }, offer_id = new string('o', 20) } }
            }));
            using (var reply = await TrackerHost.ReceiveAsync(joiner))
                CheckCounts(reply.RootElement, 1, 1, 1);
            using var offer = await TrackerHost.ReceiveAsync(newSocket);
            Eq(new string('j', 20), offer.RootElement.GetProperty("peer_id").GetString(), "the reconnected seeder must receive the joiner's offer");
        }

        private static void Eq<T>(T expected, T actual, string what)
        {
            if (!EqualityComparer<T>.Default.Equals(expected, actual))
                throw new Exception($"{what}: expected {expected}, got {actual}");
        }

        private static void CheckCounts(JsonElement e, int complete, int incomplete, int downloaders)
        {
            Eq(complete, e.GetProperty("complete").GetInt32(), "complete");
            Eq(incomplete, e.GetProperty("incomplete").GetInt32(), "incomplete");
            Eq(downloaders, e.GetProperty("downloaders").GetInt32(), "downloaders");
        }

        private sealed class TrackerHost : IAsyncDisposable
        {
            private readonly WebApplication _app;
            public TrackerSignalingServer Server { get; }
            public Uri Endpoint { get; }

            private TrackerHost(WebApplication app, TrackerSignalingServer server, Uri endpoint)
            {
                _app = app;
                Server = server;
                Endpoint = endpoint;
            }

            public static async Task<TrackerHost> StartAsync(int intervalSeconds = 600, bool useDefaultPeerTimeout = false)
            {
                var builder = WebApplication.CreateBuilder();
                builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
                var app = builder.Build();
                var options = new TrackerServerOptions { AnnounceIntervalSeconds = intervalSeconds };
                if (!useDefaultPeerTimeout) options.PeerTimeoutSeconds = 120;
                var server = new TrackerSignalingServer(options);
                app.UseWebSockets();
                app.Map("/announce", server.HandleWebSocketAsync);
                await app.StartAsync();

                var addresses = app.Services.GetRequiredService<IServer>()
                    .Features.Get<IServerAddressesFeature>()?.Addresses;
                var address = addresses?.FirstOrDefault(a => a.StartsWith("http://127.0.0.1:"))
                    ?? throw new Exception("Local Kestrel listener did not bind");
                return new TrackerHost(app, server, new Uri(address.Replace("http:", "ws:") + "/announce"));
            }

            public async Task<ClientWebSocket> ConnectAsync()
            {
                var ws = new ClientWebSocket();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await ws.ConnectAsync(Endpoint, timeout.Token);
                return ws;
            }

            public async Task<JsonElement> AnnounceAsync(ClientWebSocket ws, string infoHash,
                string peerId, string? announceEvent, long left)
            {
                await SendAsync(ws, JsonSerializer.Serialize(new
                {
                    action = "announce", info_hash = infoHash, peer_id = peerId,
                    @event = announceEvent, left, numwant = 0
                }));
                using var document = await ReceiveAsync(ws);
                return document.RootElement.Clone();
            }

            public static async Task SendAsync(ClientWebSocket ws, string json)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var bytes = Encoding.UTF8.GetBytes(json);
                await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, timeout.Token);
            }

            public static async Task<JsonDocument> ReceiveAsync(ClientWebSocket ws)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                using var stream = new MemoryStream();
                var buffer = new byte[4096];
                WebSocketReceiveResult result;
                do
                {
                    result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), timeout.Token);
                    if (result.MessageType == WebSocketMessageType.Close)
                        throw new Exception("Tracker closed the WebSocket without a response");
                    stream.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);
                return JsonDocument.Parse(stream.ToArray());
            }

            public async ValueTask DisposeAsync() => await _app.DisposeAsync();
        }
    }
}
