using System.Security.Cryptography;
using SpawnDev.RTC.Signaling;
using SpawnDev.UnitTesting;

namespace SpawnDev.RTC.Demo.Shared.UnitTests
{
    /// <summary>
    /// RtcPeerConnectionRoomHandler closes what serves no peer (2.5.23). Every announce makes up to five offers, and those that nobody answered stayed
    /// open until the handler was disposed: about 150 an hour on a tracker with an interval of 120 s, and Chrome allows about 500 for a page.
    /// </summary>
    public abstract partial class RTCTestBase
    {
        private static RtcPeerConnectionRoomHandler OfferHandler(TimeSpan lifetime, List<IRTCPeerConnection> made, List<string> dropped)
        {
            var handler = new RtcPeerConnectionRoomHandler(new RTCPeerConnectionConfig()) { OfferLifetime = lifetime };
            handler.OnPeerConnectionCreated = (pc, _) => { lock (made) made.Add(pc); return Task.CompletedTask; };
            handler.OnPeerConnectionDropped += pc => { var state = pc.SignalingState; lock (dropped) dropped.Add(state); };
            return handler;
        }

        private static async Task<bool> Until(Func<bool> condition, int seconds)
        {
            var until = DateTime.UtcNow.AddSeconds(seconds);
            while (!condition()) { if (DateTime.UtcNow > until) return false; await Task.Delay(50); }
            return true;
        }

        /// <summary>
        /// One of two TURN addresses never answers, so the browser does not say that it has all candidates. Five offers and an answer must not wait for
        /// that: they took 25 s and 5 s on an iPhone, which found its devices only after 26 or 51 s (2026-12-29). The other address is the live hub's,
        /// because Chrome does not reach a TURN server on 127.0.0.1.
        /// </summary>
        [TestMethod(Timeout = 60000)]
        public async Task RoomHandler_SilentRelay_OffersDoNotWait()
        {
            await using var tracker = new TrackerSignalingClient("wss://hub.spawndev.com:44365/announce", RandomNumberGenerator.GetBytes(20));
            var room = RoomKey.FromString($"rtc-silent-relay-{Guid.NewGuid():N}");
            var creds = await tracker.PrepareTurnAsync(room, TimeSpan.FromSeconds(15)) ?? throw new Exception("the hub issued no TURN credentials");
            // 203.0.113.0/24 is for documentation: nobody answers there.
            var silent = new RTCIceServerConfig { Urls = new[] { "turn:203.0.113.1:3478?transport=udp" }, Username = "nobody", Credential = "nobody" };
            var config = new RTCPeerConnectionConfig { IceServers = new[] { silent } }.WithTurn(creds);
            using var a = new RtcPeerConnectionRoomHandler(config);
            using var b = new RtcPeerConnectionRoomHandler(config);
            try
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var offers = await a.CreateOffersAsync(5, CancellationToken.None);
                var made = sw.Elapsed.TotalSeconds;
                if (offers.Count != 5) throw new Exception($"{offers.Count} offers of 5");
                if (offers.Select(o => Convert.ToHexString(o.OfferId)).Distinct().Count() != 5) throw new Exception("two offers have the same id");
                if (offers.Count(o => o.OfferSdp.Contains(" typ relay")) is var relayed and not 5) throw new Exception($"{relayed} of 5 offers have the relay's address, after {made:0.0} s");
                // Without the addresses of the offer: here on one machine the two would connect within milliseconds, and the browser stops gathering then.
                var far = string.Join('\n', offers[0].OfferSdp.Split('\n').Where(l => !l.StartsWith("a=candidate") && !l.StartsWith("a=end-of-candidates")));
                sw.Restart();
                var answer = await b.HandleOfferAsync(RandomNumberGenerator.GetBytes(20), offers[0].OfferId, far, CancellationToken.None);
                var answered = sw.Elapsed.TotalSeconds;
                if (answer?.Contains(" typ relay") != true) throw new Exception($"the answer does not have the relay's address, after {answered:0.0} s: {(answer == null ? "none" : string.Join(", ", answer.Split('\n').Where(l => l.StartsWith("a=candidate")).Select(l => l.Split(" typ ")[1].Split(' ')[0])))}");
                Console.WriteLine($"five offers {made:0.00} s, answer {answered:0.00} s");
                if (made > 3 || answered > 3) throw new Exception($"five offers took {made:0.0} s, the answer {answered:0.0} s");
            }
            finally { try { await tracker.AnnounceAsync(room, new AnnounceOptions { Event = "stopped", NumWant = 0 }); } catch { } }
        }

        [TestMethod(Timeout = 60000)]
        public async Task RoomHandler_OffersNobodyAnswers_AreClosed()
        {
            List<IRTCPeerConnection> made = new(); List<string> dropped = new();
            using var handler = OfferHandler(TimeSpan.FromSeconds(3), made, dropped);
            var offers = await handler.CreateOffersAsync(5, CancellationToken.None);
            if (offers.Count != 5 || made.Count != 5) throw new Exception($"fixture: {offers.Count} offers on {made.Count} connections");
            if (made[4].SignalingState != "have-local-offer") throw new Exception($"the newest offer is not open: {made[4].SignalingState}");
            if (!await Until(() => { lock (dropped) return dropped.Count == 5; }, 15)) throw new Exception($"15 s after offers that live 3 s, {dropped.Count} of 5 are closed");
            if (dropped.Any(s => s != "closed")) throw new Exception($"reported before they were closed: {string.Join(", ", dropped)}");
            // An answer that comes too late finds nothing, and does no harm.
            await handler.HandleAnswerAsync(RandomNumberGenerator.GetBytes(20), offers[0].OfferId, "v=0", CancellationToken.None);
            if (handler.ConnectedPeers.Count != 0) throw new Exception("a late answer made a peer");
        }

        [TestMethod(Timeout = 60000)]
        public async Task RoomHandler_AnsweredOffer_OutlivesItsLifetime()
        {
            List<IRTCPeerConnection> madeA = new(), madeB = new(); List<string> droppedA = new(), droppedB = new();
            using var a = OfferHandler(TimeSpan.FromSeconds(4), madeA, droppedA);
            using var b = OfferHandler(TimeSpan.FromSeconds(4), madeB, droppedB);
            IRTCDataChannel? channel = null; var got = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            a.OnDataChannel += (ch, _) => channel = ch;
            b.OnDataChannel += (ch, _) => ch.OnStringMessage += m => got.TrySetResult(m);
            byte[] idA = RandomNumberGenerator.GetBytes(20), idB = RandomNumberGenerator.GetBytes(20);
            var offer = (await a.CreateOffersAsync(1, CancellationToken.None))[0];
            var answer = await b.HandleOfferAsync(idA, offer.OfferId, offer.OfferSdp, CancellationToken.None) ?? throw new Exception("fixture: no answer");
            await a.HandleAnswerAsync(idB, offer.OfferId, answer, CancellationToken.None);
            if (!await Until(() => channel?.ReadyState == "open", 20)) throw new Exception($"fixture: not connected: {madeA[0].ConnectionState} / {madeB[0].ConnectionState}");
            await Task.Delay(6000); // past the lifetime of the offer
            if (droppedA.Count + droppedB.Count != 0) throw new Exception("an answered offer was closed at the end of its lifetime");
            channel!.Send("still here");
            if (await Task.WhenAny(got.Task, Task.Delay(10000)) != got.Task) throw new Exception($"nothing arrives any more: {channel.ReadyState}");
        }

        /// <summary>
        /// Two offers cross, and A has the answer to its own offer while it still works on the one from B, which wins. A then has two connections to B, one
        /// after the other, and the channel that arrives belongs to the second.
        /// </summary>
        [TestMethod(Timeout = 60000)]
        public async Task RoomHandler_CrossingOffers_ChannelNamesItsConnection()
        {
            List<IRTCPeerConnection> madeA = new(), madeB = new(); List<string> droppedA = new(), droppedB = new();
            using var a = OfferHandler(TimeSpan.FromMinutes(5), madeA, droppedA);
            using var b = OfferHandler(TimeSpan.FromMinutes(5), madeB, droppedB);
            byte[] idA = RandomNumberGenerator.GetBytes(20), idB = RandomNumberGenerator.GetBytes(20);
            // The lower offer id wins: A's highest against B's lowest of five.
            var fromA = (await a.CreateOffersAsync(5, CancellationToken.None)).OrderBy(o => Convert.ToHexString(o.OfferId), StringComparer.Ordinal).Last();
            var fromB = (await b.CreateOffersAsync(5, CancellationToken.None)).OrderBy(o => Convert.ToHexString(o.OfferId), StringComparer.Ordinal).First();
            if (string.CompareOrdinal(Convert.ToHexString(fromB.OfferId), Convert.ToHexString(fromA.OfferId)) >= 0) throw new UnsupportedTestException("the ids fell the other way round (1 in 252)");

            IRTCPeerConnection? answering = null; var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            a.OnPeerConnectionCreated = async (pc, remote) => { if (remote.Length == 0) return; answering = pc; held.TrySetResult(); await go.Task; };
            var remoteChannels = new List<(IRTCPeerConnection Pc, IRTCDataChannel Channel)>();
            a.OnPeerDataChannel += (pc, ch, _) => { lock (remoteChannels) remoteChannels.Add((pc, ch)); };

            // Without addresses A's own offer cannot connect the two before the other one is through: a connected peer is never displaced.
            static string Bare(string sdp) => string.Join("\n", sdp.Split('\n').Where(l => !l.StartsWith("a=candidate:")));
            var late = a.HandleOfferAsync(idB, fromB.OfferId, fromB.OfferSdp, CancellationToken.None);
            await held.Task;
            var answerOfB = await b.HandleOfferAsync(idA, fromA.OfferId, Bare(fromA.OfferSdp), CancellationToken.None) ?? throw new Exception("fixture: B gave no answer");
            await a.HandleAnswerAsync(idB, fromA.OfferId, Bare(answerOfB), CancellationToken.None);
            lock (remoteChannels) if (remoteChannels.Count != 1) throw new Exception($"fixture: {remoteChannels.Count} channels after A's own offer was answered");
            go.SetResult();
            var answerOfA = await late ?? throw new Exception("A refused the offer that wins");
            if (droppedA.Count != 1) throw new Exception($"A closed {droppedA.Count} connections, not only its own that lost");
            await b.HandleAnswerAsync(idA, fromB.OfferId, answerOfA, CancellationToken.None);
            if (!await Until(() => { lock (remoteChannels) return remoteChannels.Count == 2 && remoteChannels[1].Channel.ReadyState == "open"; }, 20))
                throw new Exception($"no open channel from B: {remoteChannels.Count} channels, {answering!.ConnectionState}");
            if (ReferenceEquals(remoteChannels[0].Pc, answering)) throw new Exception("the channel of A's own offer names the other connection");
            if (!ReferenceEquals(remoteChannels[1].Pc, answering)) throw new Exception("the channel from B names the connection that was given up");
        }

        [TestMethod(Timeout = 60000)]
        public async Task RoomHandler_UnusableDescriptions_LeaveNoConnection()
        {
            List<IRTCPeerConnection> made = new(); List<string> dropped = new();
            using var handler = OfferHandler(TimeSpan.FromMinutes(5), made, dropped);
            var peer = RandomNumberGenerator.GetBytes(20);
            bool threw = false;
            try { await handler.HandleOfferAsync(peer, RandomNumberGenerator.GetBytes(20), "this is no session description", CancellationToken.None); } catch { threw = true; }
            if (!threw) throw new Exception("fixture: the offer was accepted");
            if (made.Count != 1 || dropped.Count != 1) throw new Exception($"offer: {made.Count} connections made, {dropped.Count} closed");
            var offer = (await handler.CreateOffersAsync(1, CancellationToken.None))[0];
            threw = false;
            try { await handler.HandleAnswerAsync(peer, offer.OfferId, "this is no session description", CancellationToken.None); } catch { threw = true; }
            if (!threw) throw new Exception("fixture: the answer was accepted");
            if (made.Count != 2 || dropped.Count != 2) throw new Exception($"answer: {made.Count} connections made, {dropped.Count} closed");
            if (handler.ConnectedPeers.Count != 0) throw new Exception("a peer without a connection is listed");
        }
    }
}
