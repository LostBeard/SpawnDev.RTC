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
        /// A has the answer to its own offer, which finds no way to B, while it still works on an offer from B. A then has two connections to B, one after
        /// the other, and the channel that arrives belongs to the second.
        /// </summary>
        [TestMethod(Timeout = 60000)]
        public async Task RoomHandler_CrossingOffers_ChannelNamesItsConnection()
        {
            List<IRTCPeerConnection> madeA = new(), madeB = new(); List<string> droppedA = new(), droppedB = new();
            using var a = OfferHandler(TimeSpan.FromMinutes(5), madeA, droppedA);
            using var b = OfferHandler(TimeSpan.FromMinutes(5), madeB, droppedB);
            byte[] idA = RandomNumberGenerator.GetBytes(20), idB = RandomNumberGenerator.GetBytes(20);
            var fromA = (await a.CreateOffersAsync(1, CancellationToken.None))[0];
            var fromB = (await b.CreateOffersAsync(1, CancellationToken.None))[0];

            IRTCPeerConnection? answering = null; var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            a.OnPeerConnectionCreated = async (pc, remote) => { if (remote.Length == 0) return; answering = pc; held.TrySetResult(); await go.Task; };
            var remoteChannels = new List<(IRTCPeerConnection Pc, IRTCDataChannel Channel)>();
            a.OnPeerDataChannel += (pc, ch, _) => { lock (remoteChannels) remoteChannels.Add((pc, ch)); };

            // Without addresses A's own offer cannot connect the two.
            var late = a.HandleOfferAsync(idB, fromB.OfferId, fromB.OfferSdp, CancellationToken.None);
            await held.Task;
            var answerOfB = await b.HandleOfferAsync(idA, fromA.OfferId, Bare(fromA.OfferSdp), CancellationToken.None) ?? throw new Exception("fixture: B gave no answer");
            await a.HandleAnswerAsync(idB, fromA.OfferId, Bare(answerOfB), CancellationToken.None);
            lock (remoteChannels) if (remoteChannels.Count != 1) throw new Exception($"fixture: {remoteChannels.Count} channels after A's own offer was answered");
            await Task.Delay(7500); // now it counts as stuck
            // Firefox gives a connection without addresses up by itself after 5 s ("failed"), and the handler closes it then: nothing is left to drop.
            var own = madeA[0].ConnectionState;
            go.SetResult();
            var answerOfA = await late ?? throw new Exception("A refused the offer though its own connection is stuck");
            if (droppedA.Count != 1 && !(droppedA.Count == 0 && own is "failed" or "closed")) throw new Exception($"A closed {droppedA.Count} connections, not only its own that lost ({own})");
            await b.HandleAnswerAsync(idA, fromB.OfferId, answerOfA, CancellationToken.None);
            if (!await Until(() => { lock (remoteChannels) return remoteChannels.Count == 2 && remoteChannels[1].Channel.ReadyState == "open"; }, 20))
                throw new Exception($"no open channel from B: {remoteChannels.Count} channels, {answering!.ConnectionState}");
            if (ReferenceEquals(remoteChannels[0].Pc, answering)) throw new Exception("the channel of A's own offer names the other connection");
            if (!ReferenceEquals(remoteChannels[1].Pc, answering)) throw new Exception("the channel from B names the connection that was given up");
        }

        // Two handlers with one connection between them, of which B's side then ends. Returns A's connection once A has told that the peer is gone.
        private static async Task<IRTCPeerConnection> LostPeerAsync(RtcPeerConnectionRoomHandler a, RtcPeerConnectionRoomHandler b, List<IRTCPeerConnection> madeA, List<IRTCPeerConnection> madeB)
        {
            byte[] idA = RandomNumberGenerator.GetBytes(20), idB = RandomNumberGenerator.GetBytes(20); int gone = 0;
            a.OnPeerDisconnected += _ => Interlocked.Increment(ref gone);
            var offer = (await a.CreateOffersAsync(1, CancellationToken.None))[0];
            var answer = await b.HandleOfferAsync(idA, offer.OfferId, offer.OfferSdp, CancellationToken.None) ?? throw new Exception("fixture: B gave no answer");
            await a.HandleAnswerAsync(idB, offer.OfferId, answer, CancellationToken.None);
            if (!await Until(() => madeA[0].ConnectionState == "connected", 20)) throw new Exception($"fixture: not connected, {madeA[0].ConnectionState}");
            madeB[0].Close();
            if (!await Until(() => Volatile.Read(ref gone) == 1, 40)) throw new Exception($"A was not told that the peer is gone: {madeA[0].ConnectionState}");
            return madeA[0];
        }

        /// <summary>A connection that failed was forgotten and stayed open until the page was closed (up to 2.5.31). A browser page may have only about 500.</summary>
        [TestMethod(Timeout = 120000)]
        public async Task RoomHandler_ConnectionThatFailed_IsClosed()
        {
            List<IRTCPeerConnection> madeA = new(), madeB = new();
            using var a = OfferHandler(TimeSpan.FromMinutes(5), madeA, new());
            using var b = OfferHandler(TimeSpan.FromMinutes(5), madeB, new());
            var lost = await LostPeerAsync(a, b, madeA, madeB);
            var said = lost.ConnectionState; var clock = System.Diagnostics.Stopwatch.StartNew();
            if (!await Until(() => lost.ConnectionState == "closed", 60)) throw new Exception($"60 s after the peer was gone ({said}) its connection is not closed: {lost.ConnectionState}");
            Console.WriteLine($"[RoomHandler] gone as '{said}', closed {clock.Elapsed.TotalSeconds:F1} s later");
        }

        /// <summary>An app may dispose a connection it was given. The room goes on: the peer counts as missing, and its next offer is answered.</summary>
        [TestMethod(Timeout = 60000)]
        public async Task RoomHandler_ConnectionDisposedByTheApp_RoomGoesOn()
        {
            List<IRTCPeerConnection> madeA = new(), madeB = new();
            using var a = OfferHandler(TimeSpan.FromMinutes(5), madeA, new());
            using var b = OfferHandler(TimeSpan.FromMinutes(5), madeB, new());
            byte[] idA = RandomNumberGenerator.GetBytes(20), idB = RandomNumberGenerator.GetBytes(20);
            var offer = (await b.CreateOffersAsync(1, CancellationToken.None))[0];
            var answer = await a.HandleOfferAsync(idB, offer.OfferId, offer.OfferSdp, CancellationToken.None) ?? throw new Exception("fixture: no answer");
            await b.HandleAnswerAsync(idA, offer.OfferId, answer, CancellationToken.None);
            if (!await Until(() => madeA[0].ConnectionState == "connected", 20)) throw new Exception($"fixture: not connected, {madeA[0].ConnectionState}");
            if (a.Missing(1) != 0) throw new Exception("a connected peer counts as missing");
            madeA[0].Close(); madeA[0].Dispose();
            if (a.Missing(1) != 1) throw new Exception("the peer does not count as missing");
            await Task.Delay(7500); // the age at which a connection without a way gives way to a new one
            var next = (await b.CreateOffersAsync(1, CancellationToken.None))[0];
            if (await a.HandleOfferAsync(idB, next.OfferId, next.OfferSdp, CancellationToken.None) == null) throw new Exception("the peer's next offer was refused");
        }

        /// <summary>One that is only "disconnected" may come back. When the handler ends, it ends too.</summary>
        [TestMethod(Timeout = 120000)]
        public async Task RoomHandler_Dispose_ClosesAConnectionWhosePeerIsGone()
        {
            List<IRTCPeerConnection> madeA = new(), madeB = new();
            var a = OfferHandler(TimeSpan.FromMinutes(5), madeA, new());
            using var b = OfferHandler(TimeSpan.FromMinutes(5), madeB, new());
            var closed = 0;
            try
            {
                a.OnPeerConnection += (pc, _) => pc.OnConnectionStateChange += s => { if (s == "closed") Interlocked.Increment(ref closed); };
                var lost = await LostPeerAsync(a, b, madeA, madeB);
                a.Dispose();
                // (a browser says nothing about a Close() of our own, and a disposed connection has no state to read)
                string state; try { state = lost.ConnectionState; } catch (NullReferenceException) { state = "disposed"; }
                if (closed == 0 && state is not ("closed" or "disposed")) throw new Exception($"the handler is disposed, the connection is still {state}");
            }
            finally { a.Dispose(); }
        }

        private static string Bare(string sdp) => string.Join("\n", sdp.Split('\n').Where(l => !l.StartsWith("a=candidate:")));

        // Of five offers each, one of A's that wins against one of B's.
        private static async Task<(SignalingOffer FromA, SignalingOffer FromB)> OffersAWinsAsync(RtcPeerConnectionRoomHandler a, RtcPeerConnectionRoomHandler b)
        {
            var fromA = (await a.CreateOffersAsync(5, CancellationToken.None)).OrderBy(o => Convert.ToHexString(o.OfferId), StringComparer.Ordinal).First();
            var fromB = (await b.CreateOffersAsync(5, CancellationToken.None)).OrderBy(o => Convert.ToHexString(o.OfferId), StringComparer.Ordinal).Last();
            if (string.CompareOrdinal(Convert.ToHexString(fromA.OfferId), Convert.ToHexString(fromB.OfferId)) >= 0) throw new UnsupportedTestException("the ids fell the other way round (1 in 252)");
            return (fromA, fromB);
        }

        /// <summary>
        /// B has A's answer to its offer, so both have that connection. An offer of A's that was under way comes after it. B took it when its id won and the
        /// first connection was not established for B yet; for A it could be, and A then refused the answer: each had given up what the other one kept.
        /// </summary>
        [TestMethod(Timeout = 60000)]
        public async Task RoomHandler_OfferAfterTheAnswer_ChangesNothing()
        {
            List<IRTCPeerConnection> madeA = new(), madeB = new(); List<string> droppedA = new(), droppedB = new();
            using var a = OfferHandler(TimeSpan.FromMinutes(5), madeA, droppedA);
            using var b = OfferHandler(TimeSpan.FromMinutes(5), madeB, droppedB);
            byte[] idA = RandomNumberGenerator.GetBytes(20), idB = RandomNumberGenerator.GetBytes(20);
            var (fromA, fromB) = await OffersAWinsAsync(a, b);
            // Without addresses the connection stays in the making, as it is for a moment on every real way.
            var answer = await a.HandleOfferAsync(idB, fromB.OfferId, Bare(fromB.OfferSdp), CancellationToken.None) ?? throw new Exception("fixture: A gave no answer");
            await b.HandleAnswerAsync(idA, fromB.OfferId, Bare(answer), CancellationToken.None);
            if (await b.HandleOfferAsync(idA, fromA.OfferId, fromA.OfferSdp, CancellationToken.None) != null) throw new Exception("B changed to another connection, which A cannot know");
            if (droppedB.Count != 0) throw new Exception("B closed the connection both had");
        }

        /// <summary>The other side is 2.5.31 or older and does change: its answer comes while A has the first connection established. A has to follow.</summary>
        [TestMethod(Timeout = 60000)]
        public async Task RoomHandler_AnswerAfterTheConnection_IsFollowed()
        {
            List<IRTCPeerConnection> madeA = new(), madeB = new(), madeC = new(); List<string> droppedA = new(), droppedB = new(), droppedC = new();
            using var a = OfferHandler(TimeSpan.FromMinutes(5), madeA, droppedA);
            using var b = OfferHandler(TimeSpan.FromMinutes(5), madeB, droppedB);
            using var changed = OfferHandler(TimeSpan.FromMinutes(5), madeC, droppedC); // B after it has forgotten the first connection
            byte[] idA = RandomNumberGenerator.GetBytes(20), idB = RandomNumberGenerator.GetBytes(20);
            var (fromA, fromB) = await OffersAWinsAsync(a, b);
            var answer = await a.HandleOfferAsync(idB, fromB.OfferId, fromB.OfferSdp, CancellationToken.None) ?? throw new Exception("fixture: A gave no answer");
            var first = madeA[^1];
            await b.HandleAnswerAsync(idA, fromB.OfferId, answer, CancellationToken.None);
            if (!await Until(() => first.ConnectionState == "connected", 20)) throw new Exception($"fixture: not connected: {first.ConnectionState}");

            IRTCDataChannel? channel = null;
            a.OnPeerDataChannel += (pc, ch, _) => { if (!ReferenceEquals(pc, first)) channel = ch; }; // the first one's may still be on its way
            var second = await changed.HandleOfferAsync(idA, fromA.OfferId, fromA.OfferSdp, CancellationToken.None) ?? throw new Exception("fixture: no second answer");
            await a.HandleAnswerAsync(idB, fromA.OfferId, second, CancellationToken.None);
            if (!await Until(() => channel?.ReadyState == "open", 20)) throw new Exception($"A kept the connection the other side has given up (channel: {channel?.ReadyState ?? "none"})");
        }

        /// <summary>
        /// The answer to B's offer is being used when A's own offer comes: B is taken already. Until then B could finish its answer to A in that moment and give
        /// up the connection A had open. A's offer wins by its id, so only the order can decide for the other one.
        /// </summary>
        [TestMethod(Timeout = 60000)]
        public async Task RoomHandler_AnswerBeingUsed_HasThePlace()
        {
            List<IRTCPeerConnection> madeA = new(), madeB = new(); List<string> droppedA = new(), droppedB = new();
            using var a = OfferHandler(TimeSpan.FromMinutes(5), madeA, droppedA);
            using var b = OfferHandler(TimeSpan.FromMinutes(5), madeB, droppedB);
            byte[] idA = RandomNumberGenerator.GetBytes(20), idB = RandomNumberGenerator.GetBytes(20); var hexA = Convert.ToHexString(idA).ToLowerInvariant();
            var (fromA, fromB) = await OffersAWinsAsync(a, b);
            var answer = await a.HandleOfferAsync(idB, fromB.OfferId, fromB.OfferSdp, CancellationToken.None) ?? throw new Exception("fixture: A gave no answer");
            var using_ = b.HandleAnswerAsync(idA, fromB.OfferId, answer, CancellationToken.None);
            if (!b.ConnectedPeers.Contains(hexA)) throw new Exception("while B uses A's answer, the place is free for another connection");
            var late = await b.HandleOfferAsync(idA, fromA.OfferId, fromA.OfferSdp, CancellationToken.None);
            await using_;
            if (late != null || droppedB.Count != 0) throw new Exception($"B changed to another connection (answer: {late != null}, closed: {droppedB.Count})");
            if (!await Until(() => b.Missing(1) == 0 && a.Missing(1) == 0, 20)) throw new Exception("the two did not connect");
        }

        /// <summary>An answer that cannot be used leaves the place free.</summary>
        [TestMethod(Timeout = 60000)]
        public async Task RoomHandler_UnusableAnswer_LeavesThePlaceFree()
        {
            List<IRTCPeerConnection> madeA = new(), madeB = new(); List<string> droppedA = new(), droppedB = new();
            using var a = OfferHandler(TimeSpan.FromMinutes(5), madeA, droppedA);
            using var b = OfferHandler(TimeSpan.FromMinutes(5), madeB, droppedB);
            byte[] idA = RandomNumberGenerator.GetBytes(20), idB = RandomNumberGenerator.GetBytes(20);
            var fromA = (await a.CreateOffersAsync(1, CancellationToken.None))[0];
            var failed = false;
            try { await a.HandleAnswerAsync(idB, fromA.OfferId, "this is no answer", CancellationToken.None); } catch (Exception) { failed = true; }
            if (!failed || droppedA.Count != 1) throw new Exception($"fixture: the answer was taken (failed: {failed}, closed: {droppedA.Count})");
            if (a.ConnectedPeers.Count != 0) throw new Exception("the place is taken by a connection that is closed");
            var fromB = (await b.CreateOffersAsync(1, CancellationToken.None))[0];
            if (await a.HandleOfferAsync(idB, fromB.OfferId, fromB.OfferSdp, CancellationToken.None) == null) throw new Exception("the peer's next offer was refused");
        }

        /// <summary>
        /// Eight pairs whose offers cross, each at another moment. Whatever comes first, both end on one connection, and what was sent as soon as the channel
        /// opened arrives. The moment that lost it up to 2.5.31 is too short to be met here; <see cref="RoomHandler_OfferAfterTheAnswer_ChangesNothing"/> meets it.
        /// </summary>
        [TestMethod(Timeout = 60000)]
        public async Task RoomHandler_CrossingOffers_TheFirstMessageArrives()
        {
            async Task<string?> Pair(int lag)
            {
                List<IRTCPeerConnection> madeA = new(), madeB = new(); List<string> droppedA = new(), droppedB = new();
                using var a = OfferHandler(TimeSpan.FromMinutes(5), madeA, droppedA);
                using var b = OfferHandler(TimeSpan.FromMinutes(5), madeB, droppedB);
                byte[] idA = RandomNumberGenerator.GetBytes(20), idB = RandomNumberGenerator.GetBytes(20);
                int sentA = 0, sentB = 0, gotA = 0, gotB = 0;
                void Talk(RtcPeerConnectionRoomHandler handler, Action sent, Action got) => handler.OnDataChannel += (ch, _) =>
                {
                    int once = 0;
                    void Hello() { if (Interlocked.Exchange(ref once, 1) == 0) { sent(); ch.Send("hello"); } }
                    ch.OnStringMessage += _ => got();
                    ch.OnOpen += Hello;
                    if (ch.ReadyState == "open") Hello();
                };
                Talk(a, () => Interlocked.Increment(ref sentA), () => Interlocked.Increment(ref gotA));
                Talk(b, () => Interlocked.Increment(ref sentB), () => Interlocked.Increment(ref gotB));
                var fromA = (await a.CreateOffersAsync(1, CancellationToken.None))[0];
                var fromB = (await b.CreateOffersAsync(1, CancellationToken.None))[0];
                async Task Carry(RtcPeerConnectionRoomHandler from, byte[] fromId, RtcPeerConnectionRoomHandler to, byte[] toId, SignalingOffer offer)
                {
                    if (await to.HandleOfferAsync(fromId, offer.OfferId, offer.OfferSdp, CancellationToken.None) is { } answer)
                        await from.HandleAnswerAsync(toId, offer.OfferId, answer, CancellationToken.None);
                }
                var one = Carry(b, idB, a, idA, fromB);
                await Task.Delay(lag);
                await Task.WhenAll(one, Carry(a, idA, b, idB, fromA));
                var ok = await Until(() => Volatile.Read(ref gotA) > 0 && Volatile.Read(ref gotB) > 0, 15);
                await Task.Delay(300);
                return ok && sentA == gotB && sentB == gotA ? null : $"{lag} ms apart: A sent {sentA}, B got {gotB}, B sent {sentB}, A got {gotA}";
            }
            var bad = (await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Pair(i * 12)))).OfType<string>().ToList();
            if (bad.Count != 0) throw new Exception($"{bad.Count} of 8 pairs: {string.Join("; ", bad)}");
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
