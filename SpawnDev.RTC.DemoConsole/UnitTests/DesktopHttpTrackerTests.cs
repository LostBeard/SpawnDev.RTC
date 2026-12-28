using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Logging;
using SpawnDev.RTC.Server;
using SpawnDev.RTC.Server.Extensions;
using SpawnDev.UnitTesting;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace SpawnDev.RTC.DemoConsole.UnitTests
{
    /// <summary>
    /// The tracker's HTTP side (BEP 3, 7, 21, 23, 48) over real requests to a real Kestrel server. Clients get their addresses from
    /// X-Forwarded-For, the way the public hub sees them behind its proxy.
    /// </summary>
    public class DesktopHttpTrackerTests
    {
        // Bytes that break when an escape is read as UTF-8 or a '+', '&' or '%' is taken for syntax.
        private static readonly byte[] Hash = [0x00, 0xFF, 0x80, 0xC3, 0x28, (byte)'&', (byte)'+', (byte)'%', (byte)'=', (byte)' ', 0xE2, 0x82, 0xAC, (byte)'?', (byte)'#', 0x0A, 0x7F, (byte)'a', (byte)'Z', 0x01];

        [TestMethod]
        public async Task HttpTracker_TwoClients_FindEachOther()
        {
            await using var host = await Host.StartAsync();
            var first = await host.AnnounceAsync("203.0.113.5", 6881, "started", left: 0);
            Eq("", Peers(first), "the first client is alone and is not told about itself");
            Counts(first, 1, 0, 0);
            Eq(600L, first["interval"], "interval");

            var second = await host.AnnounceAsync("198.51.100.7", 51413, "started", left: 1000);
            Eq("203.0.113.5:6881", Peers(second), "peers of the second client");
            Counts(second, 1, 1, 1);
            Eq("198.51.100.7:51413", Peers(await host.AnnounceAsync("203.0.113.5", 6881, null, left: 0)), "peers of the first client later");

            var room = host.Server.Rooms.Single();
            Eq(Encoding.Latin1.GetString(Hash), room.Key, "the room key is the info hash, byte for byte");
            Eq(2, host.Server.TotalPeers, "TotalPeers");
        }

        [TestMethod]
        public async Task HttpTracker_StatesOfAClient_AreCounted()
        {
            await using var host = await Host.StartAsync();
            Counts(await host.AnnounceAsync("203.0.113.5", 1, "started", left: 10), 0, 1, 1);
            Counts(await host.AnnounceAsync("203.0.113.5", 1, "paused", left: 10), 0, 1, 0);   // BEP 21
            Counts(await host.AnnounceAsync("203.0.113.5", 1, "completed", left: 0), 1, 0, 0);
            Counts(await host.AnnounceAsync("203.0.113.5", 1, "completed", left: 0), 1, 0, 0);
            var scrape = Scraped(await host.GetAsync("/scrape?info_hash=" + Escape(Hash)), Hash);
            Eq((1L, 1L, 0L), scrape, "scrape (complete, downloaded, incomplete)");   // told twice, finished once
            var stopped = await host.AnnounceAsync("203.0.113.5", 1, "stopped", left: 0);
            Counts(stopped, 0, 0, 0);
            Eq(0, host.Server.Rooms.Count, "an empty room is removed");
            Eq((0L, 0L, 0L), Scraped(await host.GetAsync("/scrape?info_hash=" + Escape(Hash)), Hash), "scrape of an unknown torrent");
        }

        /// <summary>IPv6 clients go into peers6, and an IPv4 address in IPv6 form is an IPv4 address.</summary>
        [TestMethod]
        public async Task HttpTracker_Ipv6()
        {
            await using var host = await Host.StartAsync();
            await host.AnnounceAsync("2001:db8::1", 6881, "started", left: 0);
            await host.AnnounceAsync("::ffff:203.0.113.5", 6882, "started", left: 0);
            var answer = await host.AnnounceAsync("198.51.100.7", 6883, "started", left: 5);
            Eq(18, ((byte[])answer["peers6"]).Length, "bytes in peers6");
            Eq("203.0.113.5:6882 [2001:db8::1]:6881", Peers(answer), "peers");
        }

        [TestMethod]
        public async Task HttpTracker_WithoutCompact_ListsDictionaries()
        {
            await using var host = await Host.StartAsync();
            await host.AnnounceAsync("203.0.113.5", 6881, "started", left: 0);
            var peer = (Dictionary<string, object>)((List<object>)(await host.AnnounceAsync("198.51.100.7", 1, "started", 5, "&compact=0"))["peers"]).Single();
            Eq("203.0.113.5", Text(peer["ip"]), "ip"); Eq(6881L, peer["port"], "port");
            Check(((byte[])peer["peer id"]).SequenceEqual(PeerId("203.0.113.5", 6881)), "peer id");
            peer = (Dictionary<string, object>)((List<object>)(await host.AnnounceAsync("198.51.100.7", 1, null, 5, "&compact=0&no_peer_id=1"))["peers"]).Single();
            Check(!peer.ContainsKey("peer id"), "no_peer_id is ignored");
        }

        /// <summary>Nobody can send a swarm to somebody else's address, and an answer never holds more peers than asked for or allowed.</summary>
        [TestMethod]
        public async Task HttpTracker_AddressAndPeerLimit()
        {
            await using var host = await Host.StartAsync(o => o.MaxPeersPerAnnounce = 7);
            for (var i = 1; i <= 12; i++) await host.AnnounceAsync("203.0.113.5", 1000 + i, "started", 0, "&ip=192.0.2.66");
            foreach (var (query, expected) in new[] { ("", 7), ("&numwant=3", 3), ("&numwant=0", 0), ("&numwant=-1", 7), ("&numwant=5000", 7) })
            {
                var peers = Peers(await host.AnnounceAsync("198.51.100.7", 1, null, 5, query)).Split(' ', StringSplitOptions.RemoveEmptyEntries);
                Eq(expected, peers.Distinct().Count(), $"peers for '{query}'"); Eq(expected, peers.Length, $"entries for '{query}'");
                Check(peers.All(p => p.StartsWith("203.0.113.5:")), "the ip of the query was used: " + string.Join(' ', peers));
            }
            // Every peer is handed out sooner or later, not always the same seven.
            var seen = new HashSet<string>();
            for (var i = 0; i < 60; i++) seen.UnionWith(Peers(await host.AnnounceAsync("198.51.100.7", 1, null, 5)).Split(' '));
            Eq(12, seen.Count, "different peers in 60 answers");
        }

        /// <summary>A client that does not listen gets peers, but is not handed to others.</summary>
        [TestMethod]
        public async Task HttpTracker_PortZero_IsAnsweredButNotRegistered()
        {
            await using var host = await Host.StartAsync();
            await host.AnnounceAsync("198.51.100.7", 0, "started", left: 5);
            Eq(0, host.Server.Rooms.Count, "rooms");
            await host.AnnounceAsync("203.0.113.5", 6881, "started", left: 0);
            Eq("203.0.113.5:6881", Peers(await host.AnnounceAsync("198.51.100.7", 0, null, left: 5)), "peers of the client without a port");
            Eq("", Peers(await host.AnnounceAsync("203.0.113.5", 6881, null, left: 0)), "peers of the other one");
        }

        [TestMethod]
        public async Task HttpTracker_BadRequests_GetAReason()
        {
            await using var host = await Host.StartAsync();
            var id = "&peer_id=" + new string('p', 20); var hash = "info_hash=" + Escape(Hash);
            foreach (var (query, reason) in new[]
            {
                ("", "invalid info_hash"), ("info_hash=short" + id + "&port=1", "invalid info_hash"), (hash + "&port=1", "invalid peer_id"),
                (hash + id, "invalid port"), (hash + id + "&port=65536", "invalid port"), (hash + id + "&port=-1", "invalid port"), (hash + id + "&port=1&event=nonsense", "invalid event"),
            })
                Eq(reason, Text((await host.GetAsync("/announce?" + query))["failure reason"]), $"answer to '{query}'");
            Eq(0, host.Server.Rooms.Count, "rooms after bad requests");
            using var http = new HttpClient();
            Eq(HttpStatusCode.MethodNotAllowed, (await http.PostAsync(host.Url + "/announce?" + hash, null)).StatusCode, "POST");
        }

        /// <summary>Whoever knows the key of a room can join it, so no request may list the rooms. The reference lists all of them here.</summary>
        [TestMethod]
        public async Task HttpTracker_ScrapeWithoutHash_NamesNoRoom()
        {
            await using var host = await Host.StartAsync();
            await host.AnnounceAsync("203.0.113.5", 6881, "started", left: 0);
            foreach (var path in new[] { "/scrape", "/scrape?", "/scrape?info_hash=", "/scrape?info_hash=" + Escape(Hash[..19]) })
            {
                var answer = await host.GetAsync(path);
                Check(answer.ContainsKey("failure reason") && !answer.ContainsKey("files"), $"{path} was answered with {string.Join(", ", answer.Keys)}");
            }
            // Several at once, one of them twice.
            var other = Enumerable.Repeat((byte)'o', 20).ToArray();
            var files = (Dictionary<string, object>)(await host.GetAsync($"/scrape?info_hash={Escape(other)}&info_hash={Escape(Hash)}&info_hash={Escape(other)}"))["files"];
            Eq(2, files.Count, "files");
        }

        /// <summary>
        /// A client that vanished is forgotten, in its own room and in one nobody asks for any more. One that announces stays.
        /// </summary>
        [TestMethod(Timeout = 60000)]
        public async Task HttpTracker_SilentClients_AreForgotten()
        {
            Check(new TrackerServerOptions { BitTorrentAnnounceIntervalSeconds = 900 }.BitTorrentPeerTimeoutSeconds > 900, "clients are dropped between two announces by default");
            await using var host = await Host.StartAsync(o => o.BitTorrentPeerTimeoutSeconds = 3);
            var forgotten = Enumerable.Repeat((byte)'f', 20).ToArray();
            await host.AnnounceAsync("203.0.113.5", 1, "started", 0);
            await host.AnnounceAsync("203.0.113.5", 1, "started", 0, hash: forgotten);
            for (var i = 0; i < 12; i++)
            {
                await Task.Delay(500);
                await host.AnnounceAsync("198.51.100.7", 2, null, 5);
            }
            Eq("", Peers(await host.AnnounceAsync("198.51.100.8", 3, "stopped", 5)), "peers for a client that stops");
            Eq(1, host.Server.Rooms.Count, "rooms"); Eq(1, host.Server.TotalPeers, "TotalPeers");
            Eq("198.51.100.7:2", Peers(await host.AnnounceAsync("198.51.100.8", 3, "started", 5)), "the one that kept announcing");
        }

        [TestMethod]
        public async Task HttpTracker_FullRoomAndFullTracker()
        {
            await using var host = await Host.StartAsync(o => { o.MaxBitTorrentPeersPerRoom = 3; o.MaxBitTorrentPeers = 5; });
            for (var i = 1; i <= 4; i++) { await host.AnnounceAsync("203.0.113.5", i, "started", 0); await Task.Delay(30); }
            Eq("203.0.113.5:2 203.0.113.5:3 203.0.113.5:4", Peers(await host.AnnounceAsync("198.51.100.7", 0, null, 5)), "the one that was silent longest makes room");
            var second = Enumerable.Repeat((byte)'2', 20).ToArray(); var third = Enumerable.Repeat((byte)'3', 20).ToArray();
            await host.AnnounceAsync("203.0.113.5", 1, "started", 0, hash: second); await host.AnnounceAsync("203.0.113.5", 2, "started", 0, hash: second);
            Check((await host.AnnounceAsync("203.0.113.5", 1, "started", 0, hash: third)).ContainsKey("failure reason"), "the sixth client was taken");
            Eq(2, host.Server.Rooms.Count, "rooms");
            Counts(await host.AnnounceAsync("203.0.113.5", 2, null, 0, hash: second), 2, 0, 0);   // those that are in stay
            await host.AnnounceAsync("203.0.113.5", 2, "stopped", 0, hash: second);
            Check(!(await host.AnnounceAsync("203.0.113.5", 1, "started", 0, hash: third)).ContainsKey("failure reason"), "no room after one left");
        }

        /// <summary>
        /// Both kinds of clients share a room and its counts, but neither is handed to the other. A client that announced over HTTP is no
        /// connected peer: it could claim any id, and TURN credentials are bound to a connected one.
        /// </summary>
        [TestMethod]
        public async Task HttpTracker_AndWebSocket_ShareTheRoomButNotThePeers()
        {
            await using var host = await Host.StartAsync();
            var hash = Enumerable.Repeat((byte)'h', 20).ToArray();
            using var ws = new ClientWebSocket();
            await ws.ConnectAsync(new Uri(host.Url.Replace("http:", "ws:") + "/announce"), new CancellationTokenSource(10_000).Token);
            Counts(await WsAnnounceAsync(ws, "started"), 1, 0);

            var answer = await host.AnnounceAsync("203.0.113.5", 6881, "started", 5, hash: hash);
            Counts(answer, 1, 1, 1);
            Eq("", Peers(answer), "a WebSocket peer was handed to a TCP client");
            Counts(await WsAnnounceAsync(ws, null), 1, 1);
            Check(!host.Server.IsPeerConnected(Encoding.Latin1.GetString(PeerId("203.0.113.5", 6881))), "the HTTP client counts as connected");

            await host.AnnounceAsync("203.0.113.5", 6881, "stopped", 5, hash: hash);
            Eq(1, host.Server.Rooms.Count, "the room of the WebSocket peer");
            await host.AnnounceAsync("203.0.113.5", 6881, "started", 5, hash: hash);
            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
            for (var i = 0; i < 50 && host.Server.Rooms.Values.Any(r => !r.Peers.IsEmpty); i++) await Task.Delay(50);
            Counts(await host.AnnounceAsync("203.0.113.5", 6881, null, 5, hash: hash), 0, 1, 1);
        }

        /// <summary>Clients of both kinds that come and go at the same moment, so that the room is removed and made again all the time: nobody who
        /// announced is lost.</summary>
        [TestMethod(Timeout = 60000)]
        public async Task HttpTracker_ComingAndGoingAtOnce_LosesNobody()
        {
            await using var host = await Host.StartAsync();
            var hash = Enumerable.Repeat((byte)'h', 20).ToArray();
            await Task.WhenAll(Enumerable.Range(1, 8).Select(n => Task.Run(async () =>
            {
                for (var i = 0; i < 1500; i++)
                {
                    await host.AnnounceAsync("203.0.113.5", n, "started", 5, hash: hash);
                    if (host.Server.Rooms.Values.All(r => r.BitTorrentPeers.Keys.All(e => e.Port != n))) throw new Exception($"HTTP client {n} is in no room after its announce {i}");
                    await host.AnnounceAsync("203.0.113.5", n, "stopped", 5, hash: hash);
                }
            })).Concat(new[] { 'v', 'w' }.Select(id => Task.Run(async () =>
            {
                using var ws = new ClientWebSocket();
                await ws.ConnectAsync(new Uri(host.Url.Replace("http:", "ws:") + "/announce"), new CancellationTokenSource(10_000).Token);
                for (var i = 0; i < 4000; i++)
                {
                    await WsAnnounceAsync(ws, "started", id);
                    if (host.Server.Rooms.Values.All(r => !r.Peers.ContainsKey(new string(id, 20)))) throw new Exception($"WebSocket client {id} is in no room after its announce {i}");
                    await WsAnnounceAsync(ws, "stopped", id);
                }
                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
            }))));
            for (var i = 0; i < 50 && host.Server.Rooms.Count != 0; i++) await Task.Delay(50);
            Eq(0, host.Server.Rooms.Count, "rooms at the end"); Eq(0, host.Server.TotalPeers, "TotalPeers at the end");
        }

        /// <summary>Without the option nothing changes: a plain GET is refused and there is no scrape.</summary>
        [TestMethod]
        public async Task HttpTracker_IsOffByDefault()
        {
            await using var host = await Host.StartAsync(o => o.HttpTracker = false);
            using var http = new HttpClient();
            Eq(HttpStatusCode.BadRequest, (await http.GetAsync(host.Url + "/announce?info_hash=" + Escape(Hash))).StatusCode, "announce");
            Eq(HttpStatusCode.NotFound, (await http.GetAsync(host.Url + "/scrape?info_hash=" + Escape(Hash))).StatusCode, "scrape");
        }

        private static async Task<Dictionary<string, object>> WsAnnounceAsync(ClientWebSocket ws, string? announceEvent, char id = 'w')
        {
            var text = JsonSerializer.Serialize(new { action = "announce", info_hash = new string('h', 20), peer_id = new string(id, 20), @event = announceEvent, left = 0, numwant = 0 });
            await ws.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, CancellationToken.None);
            var buffer = new byte[8192];
            var got = await ws.ReceiveAsync(buffer, new CancellationTokenSource(10_000).Token);
            using var json = JsonDocument.Parse(buffer.AsMemory(0, got.Count));
            return new() { ["complete"] = json.RootElement.GetProperty("complete").GetInt64(), ["incomplete"] = json.RootElement.GetProperty("incomplete").GetInt64() };
        }

        private static byte[] PeerId(string ip, int port) => Encoding.ASCII.GetBytes($"-XX0001-{port:D5}{ip}".PadRight(20, '.')[..20]);
        private static string Escape(byte[] bytes) => string.Concat(bytes.Select(b => $"%{b:X2}"));
        private static string Text(object value) => Encoding.UTF8.GetString((byte[])value);
        private static void Check(bool ok, string failure) { if (!ok) throw new Exception(failure); }
        private static void Eq(object? expected, object? actual, string what) { if (!Equals(expected, actual)) throw new Exception($"{what}: expected '{expected}', got '{actual}'"); }

        private static void Counts(Dictionary<string, object> answer, long complete, long incomplete, long? downloaders = null)
        {
            Eq(complete, answer["complete"], "complete"); Eq(incomplete, answer["incomplete"], "incomplete");
            if (downloaders != null) Eq(downloaders, answer["downloaders"], "downloaders");
        }

        private static (long, long, long) Scraped(Dictionary<string, object> answer, byte[] hash)
        {
            var file = (Dictionary<string, object>)((Dictionary<string, object>)answer["files"])[Encoding.Latin1.GetString(hash)];
            return ((long)file["complete"], (long)file["downloaded"], (long)file["incomplete"]);
        }

        // The compact lists, sorted: "ip:port ip:port".
        private static string Peers(Dictionary<string, object> answer)
        {
            var found = new List<string>();
            foreach (var (key, size) in new[] { ("peers", 4), ("peers6", 16) })
            {
                var bytes = (byte[])answer[key];
                Eq(0, bytes.Length % (size + 2), $"rest in {key}");
                for (var i = 0; i < bytes.Length; i += size + 2)
                    found.Add(new IPEndPoint(new IPAddress(bytes.AsSpan(i, size)), bytes[i + size] << 8 | bytes[i + size + 1]).ToString());
            }
            return string.Join(' ', found.Order(StringComparer.Ordinal));
        }

        // Strict: keys in ascending order and each once, nothing after the end.
        private static Dictionary<string, object> Decode(byte[] data)
        {
            var at = 0;
            var result = (Dictionary<string, object>)Next();
            Eq(data.Length, at, "bytes read");
            return result;

            object Next()
            {
                switch (data[at])
                {
                    case (byte)'i': { at++; return Number('e'); }
                    case (byte)'l': { var list = new List<object>(); at++; while (data[at] != 'e') list.Add(Next()); at++; return list; }
                    case (byte)'d':
                    {
                        var dictionary = new Dictionary<string, object>(); string? last = null; at++;
                        while (data[at] != 'e')
                        {
                            var key = Encoding.Latin1.GetString((byte[])Next());
                            Check(last == null || string.CompareOrdinal(last, key) < 0, $"key '{key}' after '{last}'");
                            dictionary[last = key] = Next();
                        }
                        at++; return dictionary;
                    }
                    default: { var length = (int)Number(':'); at += length; return data[(at - length)..at]; }
                }
            }
            long Number(char end) { var start = at; while (data[at] != end) at++; return long.Parse(Encoding.ASCII.GetString(data, start, at++ - start)); }
        }

        private sealed class Host(WebApplication app, TrackerSignalingServer server) : IAsyncDisposable
        {
            private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(20) };
            public TrackerSignalingServer Server => server;
            public string Url { get; } = app.Urls.First();

            public static async Task<Host> StartAsync(Action<TrackerServerOptions>? configure = null)
            {
                var builder = WebApplication.CreateBuilder();
                builder.Logging.ClearProviders();   // four lines a request
                builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
                var app = builder.Build();
                app.UseForwardedHeaders(new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor });
                app.UseWebSockets();
                var options = new TrackerServerOptions { HttpTracker = true };
                configure?.Invoke(options);
                var server = app.UseRtcSignaling("/announce", options);
                await app.StartAsync();
                return new Host(app, server);
            }

            public Task<Dictionary<string, object>> AnnounceAsync(string ip, int port, string? announceEvent, long left, string more = "", byte[]? hash = null)
                => GetAsync($"/announce?info_hash={Escape(hash ?? Hash)}&peer_id={Escape(PeerId(ip, port))}&port={port}&uploaded=0&downloaded=0&left={left}"
                    + (more.Contains("compact=") ? "" : "&compact=1") + (announceEvent == null ? "" : "&event=" + announceEvent) + more, ip);

            public async Task<Dictionary<string, object>> GetAsync(string path, string? ip = null)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, Url + path);
                if (ip != null) request.Headers.TryAddWithoutValidation("X-Forwarded-For", ip);
                using var answer = await _http.SendAsync(request);
                Eq(HttpStatusCode.OK, answer.StatusCode, "status of " + path);
                return Decode(await answer.Content.ReadAsByteArrayAsync());
            }

            public async ValueTask DisposeAsync()
            {
                _http.Dispose();
                await app.StopAsync();
                await app.DisposeAsync();
            }
        }
    }
}
