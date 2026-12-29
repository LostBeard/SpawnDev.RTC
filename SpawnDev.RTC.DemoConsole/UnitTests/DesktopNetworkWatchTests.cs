using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using SpawnDev.RTC.Server;
using SpawnDev.RTC.Server.Extensions;
using SpawnDev.RTC.Signaling;
using SpawnDev.UnitTesting;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace SpawnDev.RTC.DemoConsole.UnitTests
{
    /// <summary>
    /// A phone that wakes up, a network that changed: the tracker's client is back in seconds. A real tracker, and between it and the client a relay that can
    /// swallow everything without closing anything, or refuse.
    /// </summary>
    public class DesktopNetworkWatchTests
    {
        [TestMethod(Timeout = 60000)]
        public async Task NetworkWatch_SocketThatOnlyLooksOpen_IsReplaced()
        {
            await using var way = await Way.StartAsync();
            await using var client = way.Client(TimeSpan.FromMinutes(10));   // the usual wait before an attempt: this one is made at once
            await AnnouncedAsync(client);
            way.Swallow();
            await Task.Delay(500);
            Check(client.IsConnected, "fixture: the client noticed by itself");
            var watch = Stopwatch.StartNew();
            NetworkWatch.Raise();
            await UntilAsync(() => way.Accepted == 2 && client.IsConnected && way.Answers == 2, 15, "a second connection with the peer announced on it");
            Console.WriteLine($"back after {watch.Elapsed.TotalSeconds:0.0} s");
            await Task.Delay(1500);
            Check(way.Accepted == 2, $"{way.Accepted} connections: one end was counted twice");
        }

        /// <summary>One that answers is kept: no new connection, only an announce.</summary>
        [TestMethod(Timeout = 60000)]
        public async Task NetworkWatch_HealthySocket_IsKept()
        {
            await using var way = await Way.StartAsync();
            await using var client = way.Client();
            await AnnouncedAsync(client);
            var answers = 0;
            client.OnSwarmStats += (_, _) => Interlocked.Increment(ref answers);
            for (var i = 0; i < 5; i++) NetworkWatch.Raise(); // they come together, and count as one
            await UntilAsync(() => Volatile.Read(ref answers) > 0, 5, "an announce after the event");
            await Task.Delay(client.AnswerTimeout + TimeSpan.FromSeconds(1));
            Check(way.Accepted == 1 && client.IsConnected, $"{way.Accepted} connections");
            Check(answers == 1, $"{answers} announces for events that came together");
        }

        /// <summary>After the third failure the next attempt is minutes away. When the network is back it is made at once.</summary>
        [TestMethod(Timeout = 60000)]
        public async Task NetworkWatch_WaitingClient_ConnectsAtOnce()
        {
            await using var way = await Way.StartAsync();
            await using var client = way.Client(TimeSpan.FromMinutes(10));
            await AnnouncedAsync(client);
            way.Refuse = true;
            way.Cut();
            await UntilAsync(() => client.Reconnecting, 10, "the drop");
            way.Refuse = false;
            await Task.Delay(1500);
            Check(!client.IsConnected, "fixture: the client did not wait");
            NetworkWatch.Raise();
            await UntilAsync(() => client.IsConnected && way.Answers == 2, 5, "the connection, with the peer announced on it");
        }

        /// <summary>An attempt that began on the network of before hangs, and is given up.</summary>
        [TestMethod(Timeout = 60000)]
        public async Task NetworkWatch_HangingAttempt_IsGivenUp()
        {
            await using var way = await Way.StartAsync();
            await using var client = way.Client(TimeSpan.FromMilliseconds(200));
            await AnnouncedAsync(client);
            way.Swallow(alsoNew: true);
            way.Cut();
            await UntilAsync(() => way.Accepted == 2, 10, "the attempt that hangs");
            await Task.Delay(3500);
            way.Answer();
            await Task.Delay(1000);
            Check(!client.IsConnected && way.Accepted == 2, "fixture: the attempt did not hang");
            client.ReconnectDelayOverride = TimeSpan.FromMinutes(10);   // the next one is made at once
            NetworkWatch.Raise();
            await UntilAsync(() => client.IsConnected && way.Answers == 2, 10, "a new attempt");
        }

        [TestMethod(Timeout = 60000)]
        public async Task NetworkWatch_DisposedClient_StaysAway()
        {
            await using var way = await Way.StartAsync();
            var client = way.Client();
            await AnnouncedAsync(client);
            await client.DisposeAsync();
            NetworkWatch.Raise();
            client.CheckConnection();
            await Task.Delay(1500);
            Check(way.Accepted == 1, "a disposed client connected again");
        }

        private static async Task AnnouncedAsync(TrackerSignalingClient client)
        {
            var answered = new TaskCompletionSource();
            void Got(RoomKey room, SignalingSwarmStats stats) => answered.TrySetResult();
            client.OnSwarmStats += Got;
            await client.AnnounceAsync(RoomKey.FromBytes(RandomNumberGenerator.GetBytes(20)), new AnnounceOptions { Event = "started", NumWant = 0 });
            await answered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            client.OnSwarmStats -= Got;
        }

        private static async Task UntilAsync(Func<bool> done, int seconds, string what)
        {
            for (var watch = Stopwatch.StartNew(); !done(); await Task.Delay(50))
                if (watch.Elapsed.TotalSeconds > seconds) throw new Exception($"not within {seconds} s: {what}");
        }

        private static void Check(bool ok, string failure) { if (!ok) throw new Exception(failure); }

        /// <summary>The tracker and the way to it.</summary>
        private sealed class Way : IAsyncDisposable
        {
            private sealed class Pair { public required TcpClient Near; public TcpClient? Far; public volatile bool Swallows; }
            private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
            private readonly ConcurrentBag<Pair> _pairs = [];
            private WebApplication _app = null!;
            private int _port, _accepted, _answers;
            private volatile bool _swallowNew;
            public volatile bool Refuse;
            public int Accepted => Volatile.Read(ref _accepted);
            /// <summary>Announces the tracker has answered: the first one, and one more on the next connection.</summary>
            public int Answers => Volatile.Read(ref _answers);

            public static async Task<Way> StartAsync()
            {
                var way = new Way();
                var builder = WebApplication.CreateBuilder();
                builder.Logging.ClearProviders();
                builder.WebHost.UseUrls("http://127.0.0.1:0");
                way._app = builder.Build();
                way._app.UseWebSockets();
                TrackerSignalingServer _ = way._app.UseRtcSignaling("/announce");
                await way._app.StartAsync();
                way._port = new Uri(way._app.Urls.First()).Port;
                way._listener.Start();
                var accepting = way.AcceptAsync();
                return way;
            }

            public TrackerSignalingClient Client(TimeSpan? delay = null)
            {
                var client = new TrackerSignalingClient($"ws://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/announce", RandomNumberGenerator.GetBytes(20)) { ReconnectDelayOverride = delay };
                client.OnSwarmStats += (_, _) => Interlocked.Increment(ref _answers);
                return client;
            }

            /// <summary>Nothing passes any more on the connections there are, and nothing is closed.</summary>
            public void Swallow(bool alsoNew = false) { _swallowNew = alsoNew; foreach (var pair in _pairs) pair.Swallows = true; }
            /// <summary>New connections work again.</summary>
            public void Answer() => _swallowNew = false;
            public void Cut() { foreach (var pair in _pairs) { pair.Near.Dispose(); pair.Far?.Dispose(); } }

            private async Task AcceptAsync()
            {
                try
                {
                    while (true)
                    {
                        var near = await _listener.AcceptTcpClientAsync();
                        if (Refuse) { near.Dispose(); continue; }
                        var pair = new Pair { Near = near, Swallows = _swallowNew };
                        _pairs.Add(pair);
                        Interlocked.Increment(ref _accepted);
                        pair.Far = new TcpClient();
                        await pair.Far.ConnectAsync(IPAddress.Loopback, _port);
                        _ = PumpAsync(pair, near.GetStream(), pair.Far.GetStream());
                        _ = PumpAsync(pair, pair.Far.GetStream(), near.GetStream());
                    }
                }
                catch { } // the listener has ended
            }

            private static async Task PumpAsync(Pair pair, NetworkStream from, NetworkStream to)
            {
                try
                {
                    var buffer = new byte[16384];
                    while (await from.ReadAsync(buffer) is > 0 and var n) if (!pair.Swallows) await to.WriteAsync(buffer.AsMemory(0, n));
                }
                catch { }
                if (!pair.Swallows) { pair.Near.Dispose(); pair.Far!.Dispose(); }
            }

            public async ValueTask DisposeAsync()
            {
                _listener.Stop();
                Cut();
                using var limit = new CancellationTokenSource(1000);
                try { await _app.StopAsync(limit.Token); } catch (OperationCanceledException) { }
                await _app.DisposeAsync();
            }
        }
    }
}
