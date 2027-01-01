using SpawnDev.SpawnJS;
using SpawnDev.SpawnJS.JSObjects;
using SpawnDev.RTC.Demo.Shared.UnitTests;
using SpawnDev.UnitTesting;

namespace SpawnDev.RTC.Demo.UnitTests
{
    public class WasmRTCTests : RTCTestBase
    {
        public WasmRTCTests() : base()
        {

        }

        protected override Task<(string Url, IAsyncDisposable? Server)?> StartTrackerAsync()
            => Task.FromResult<(string, IAsyncDisposable?)?>((AtHome ? SpawnJSRuntime.Instance.Get<string>("window.location.origin").Replace("https://", "wss://").Replace("http://", "ws://") + "/announce" : "wss://hub.spawndev.com:44365/announce", null));

        /// <summary>
        /// Diagnostic: does RtcPeerConnectionRoomHandler.CreateOffersAsync actually work on
        /// a Blazor WASM browser context? The library-level SignalingEmbeddedTest runs on
        /// desktop SipSorcery which has different type-loading behavior. This test proves
        /// whether the browser can JIT the factory-call path without tripping over the
        /// Desktop-branch SIPSorcery type metadata.
        /// </summary>
        [TestMethod(Timeout = 15_000)]
        public async Task Signaling_CreateOffers_WorksOnBrowser()
        {
            var config = new RTCPeerConnectionConfig
            {
                IceServers = new[] { new RTCIceServerConfig { Urls = new[] { "stun:stun.l.google.com:19302" } } }
            };
            using var handler = new SpawnDev.RTC.Signaling.RtcPeerConnectionRoomHandler(config);
            var offers = await handler.CreateOffersAsync(1, CancellationToken.None);
            if (offers == null || offers.Count == 0) throw new Exception("Handler returned no offers");
            var offer = offers[0];
            if (offer.OfferId is null || offer.OfferId.Length != 20) throw new Exception($"OfferId length {offer.OfferId?.Length ?? -1}, expected 20");
            if (string.IsNullOrEmpty(offer.OfferSdp)) throw new Exception("Offer Sdp is empty");
            if (!offer.OfferSdp.Contains("webrtc-datachannel")) throw new Exception("Offer Sdp missing data channel section");
        }

        /// <summary>
        /// Diagnostic: verify that two Browser RTCPeerConnections can complete ICE/DTLS and
        /// open a data channel inside this Playwright Chromium context. If this passes but the
        /// ChatDemo test doesn't, the bottleneck is somewhere in the tracker/signaling/popup
        /// layer rather than raw WebRTC.
        /// </summary>
        [TestMethod(Timeout = 15_000)]
        public async Task Signaling_BrowserLoopback_DataChannelOpens()
        {
            var config = new RTCPeerConnectionConfig();
            using var pcA = RTCPeerConnectionFactory.Create(config);
            using var pcB = RTCPeerConnectionFactory.Create(config);
            using var dcA = pcA.CreateDataChannel("diag");

            pcA.OnIceCandidate += c => { if (c != null) pcB.AddIceCandidate(c); };
            pcB.OnIceCandidate += c => { if (c != null) pcA.AddIceCandidate(c); };

            var opened = new TaskCompletionSource<bool>();
            IRTCDataChannel? dcB = null;
            pcB.OnDataChannel += ch => { dcB = ch; ch.OnOpen += () => opened.TrySetResult(true); };
            dcA.OnOpen += () => opened.TrySetResult(true);

            var offer = await pcA.CreateOffer();
            await pcA.SetLocalDescription(offer);
            await pcB.SetRemoteDescription(new RTCSessionDescriptionInit { Type = "offer", Sdp = offer.Sdp });
            var answer = await pcB.CreateAnswer();
            await pcB.SetLocalDescription(answer);
            await pcA.SetRemoteDescription(new RTCSessionDescriptionInit { Type = "answer", Sdp = answer.Sdp });

            var winner = await Task.WhenAny(opened.Task, Task.Delay(10_000));
            if (winner != opened.Task) throw new Exception("data channel never opened (10s)");
        }

        /// <summary>
        /// Diagnostic: isolate whether the SIPSorcery load error is triggered by
        /// RTCPeerConnectionFactory.Create itself, or by something the handler does around it.
        /// The existing PeerConnection_CanCreate test calls Create() directly and passes
        /// on browser, so this SHOULD also pass. If it fails, Create() is the culprit.
        /// </summary>
        [TestMethod(Timeout = 15_000)]
        public async Task Signaling_FactoryCreate_WithConfig_WorksOnBrowser()
        {
            var config = new RTCPeerConnectionConfig
            {
                IceServers = new[] { new RTCIceServerConfig { Urls = new[] { "stun:stun.l.google.com:19302" } } }
            };
            using var pc = RTCPeerConnectionFactory.Create(config);
            using var dc = pc.CreateDataChannel("diag");
            var offer = await pc.CreateOffer();
            if (string.IsNullOrEmpty(offer.Sdp)) throw new Exception("Offer Sdp empty");
        }

        /// <summary>
        /// End-to-end test of the ChatRoom.razor demo page. Spawns two iframes pointed at
        /// <c>/chat</c> with opposite auto-play query params (one auto-sends, one auto-replies)
        /// against the live openwebtorrent tracker, then waits for the round-trip to complete.
        ///
        /// <para>Purpose: cover the component-level wiring (InvokeAsync ordering, _peers dict,
        /// peer.ChatChannel.Send) that library-level signaling tests miss because they run in
        /// desktop SipSorcery with no Blazor dispatcher.</para>
        /// </summary>
        [TestMethod(Timeout = 120_000)]
        public async Task ChatDemo_TextChat_RoundTrips_BetweenTwoIframes()
        {
            var JS = SpawnJSRuntime.Instance;
            if (BrowserIs("Mobile")) throw new UnsupportedTestException("a second window would send this page to the background, where a phone stops it");

            var room = "testroom-" + Guid.NewGuid().ToString("N")[..8];
            // Use the test server's embedded tracker (mounted via UseRtcSignaling) instead of
            // the live openwebtorrent.com tracker - faster, deterministic, no internet dep.
            var origin = JS.Get<string>("window.location.origin");
            var tracker = AtHome ? origin.Replace("https://", "wss://").Replace("http://", "ws://") + "/announce" : "wss://hub.spawndev.com:44365/announce";
            var idA = "A" + Guid.NewGuid().ToString("N")[..6];
            var idB = "B" + Guid.NewGuid().ToString("N")[..6];
            var pingFromA = $"PING-FROM-{idA}";
            var pongFromB = $"PONG-FROM-{idB}";

            // Resolve /chat against document.baseURI so it works under GitHub Pages subpaths too
            var baseUri = JS.Get<string>("document.baseURI");
            string BuildUrl(string id, string autoSend, string autoReply) =>
                baseUri.TrimEnd('/') + "/chat?"
                    + $"room={Uri.EscapeDataString(room)}"
                    + $"&tracker={Uri.EscapeDataString(tracker)}"
                    + $"&testId={Uri.EscapeDataString(id)}"
                    + $"&noMedia=true&autoJoin=true"
                    + (string.IsNullOrEmpty(autoSend) ? "" : $"&autoSend={Uri.EscapeDataString(autoSend)}")
                    + (string.IsNullOrEmpty(autoReply) ? "" : $"&autoReply={Uri.EscapeDataString(autoReply)}");

            var urlA = BuildUrl(idA, autoSend: pingFromA, autoReply: "");
            var urlB = BuildUrl(idB, autoSend: "", autoReply: pongFromB);

            // Clear any prior test state / diagnostic slots
            string[] slots =
            {
                $"chatRoomState_{idA}", $"chatRoomState_{idB}",
                $"chatRoomAlive_{idA}", $"chatRoomAlive_{idB}",
                $"chatRoomJoinStart_{idA}", $"chatRoomJoinStart_{idB}",
                $"chatRoomTrackerConnected_{idA}", $"chatRoomTrackerConnected_{idB}",
                $"chatRoomAnnounced_{idA}", $"chatRoomAnnounced_{idB}",
                $"chatRoomError_{idA}", $"chatRoomError_{idB}",
                $"chatRoomTrackerWarning_{idA}", $"chatRoomTrackerWarning_{idB}",
            };
            foreach (var k in slots) JS.Set(k, (object?)null);

            // Use window.open popups instead of iframes. Top-level browsing contexts load
            // Blazor WASM the same way the parent /tests page does - in testing iframes
            // hit mysterious resource 404s on SIPSorcery type metadata that popups don't.
            using var winA = JS.Call<string, string, string, Window>("window.open", urlA, "_blank", "width=320,height=240");
            using var winB = JS.Call<string, string, string, Window>("window.open", urlB, "_blank", "width=320,height=240");
            if (winA == null || winB == null)
            {
                winA?.Close();
                winB?.Close();
                if (!AtHome) throw new UnsupportedTestException("the browser opens no window without a click");
                throw new Exception("window.open returned null - popup blocked?");
            }

            try
            {
                string Ph(string id)
                {
                    var alive = JS.Get<long?>($"chatRoomAlive_{id}") != null ? "Init" : "-";
                    var join = JS.Get<long?>($"chatRoomJoinStart_{id}") != null ? "Join" : "-";
                    var trCon = JS.Get<long?>($"chatRoomTrackerConnected_{id}") != null ? "TrCon" : "-";
                    var ann = JS.Get<long?>($"chatRoomAnnounced_{id}") != null ? "Ann" : "-";
                    var err = JS.Get<string?>($"chatRoomError_{id}");
                    var warn = JS.Get<string?>($"chatRoomTrackerWarning_{id}");
                    var e = err != null ? $" ERR:{err}" : "";
                    var w = !string.IsNullOrEmpty(warn) ? $" WARN:{warn}" : "";
                    return $"{alive}/{join}/{trCon}/{ann}{e}{w}";
                }
                string Diag()
                {
                    var a = GetState(JS, idA);
                    var b = GetState(JS, idB);
                    return $"A[{Ph(idA)}] {{j={a?.Joined},p={a?.PeerCount},o={a?.OpenChannels},in={a?.LastIncoming ?? "(null)"}}} | " +
                           $"B[{Ph(idB)}] {{j={b?.Joined},p={b?.PeerCount},o={b?.OpenChannels},in={b?.LastIncoming ?? "(null)"}}}";
                }

                await WaitFor(
                    () => GetState(JS, idA)?.OpenChannels >= 1 && GetState(JS, idB)?.OpenChannels >= 1,
                    timeoutSeconds: 60,
                    label: "both windows have at least one open data channel",
                    diagDump: Diag);

                await WaitFor(
                    () => GetState(JS, idA)?.LastIncoming == pongFromB,
                    timeoutSeconds: 20,
                    label: $"iframe A received '{pongFromB}' (auto-reply from B)",
                    diagDump: Diag);

                await WaitFor(
                    () => GetState(JS, idB)?.LastIncoming == pingFromA,
                    timeoutSeconds: 5,
                    label: $"iframe B received '{pingFromA}' (auto-send from A)",
                    diagDump: Diag);
            }
            finally
            {
                try { winA.Close(); } catch { }
                try { winB.Close(); } catch { }
                foreach (var k in slots) JS.Set(k, (object?)null);
            }
        }

        /// <summary>
        /// A phone stops a page in the background, and its sockets can be dead when it is shown again. The tracker is asked at once when the page goes online,
        /// comes back from the back/forward cache, goes on after it was frozen or is shown after more than 5 seconds, and is left alone after a short look at another tab.
        /// </summary>
        [TestMethod(Timeout = 60_000)]
        public async Task Tracker_PageComesBack_AsksTheTrackerAtOnce()
        {
            var JS = SpawnJSRuntime.Instance;
            var peerId = new byte[20];
            System.Security.Cryptography.RandomNumberGenerator.Fill(peerId);
            var url = AtHome ? JS.Get<string>("window.location.origin").Replace("https://", "wss://").Replace("http://", "ws://") + "/announce" : "wss://hub.spawndev.com:44365/announce";
            await using var tracker = new SpawnDev.RTC.Signaling.TrackerSignalingClient(url, peerId);
            var answers = 0;
            tracker.OnSwarmStats += (_, _) => Interlocked.Increment(ref answers);
            await tracker.AnnounceAsync(SpawnDev.RTC.Signaling.RoomKey.FromString($"rtc-page-back-{Guid.NewGuid():N}"), new SpawnDev.RTC.Signaling.AnnounceOptions { Event = "started", NumWant = 0 });
            await WaitFor(() => Volatile.Read(ref answers) == 1, 15, "the answer to the first announce");

            async Task Expect(string what, int more, string script)
            {
                var before = Volatile.Read(ref answers);
                JS.CallVoid("eval", script);
                if (more > 0) await WaitFor(() => Volatile.Read(ref answers) > before, 5, $"an answer after: {what}");
                await Task.Delay(1500);   // and no more than that
                var got = Volatile.Read(ref answers) - before;
                if (got != more) throw new Exception($"{what}: {got} answers, expected {more}");
            }
            // The page of the test stays visible: only what it says about itself changes.
            const string Hide = "Object.defineProperty(document, 'visibilityState', { configurable: true, get: () => 'hidden' }); document.dispatchEvent(new Event('visibilitychange'));";
            const string Show = "delete document.visibilityState; document.dispatchEvent(new Event('visibilitychange'));";
            try
            {
                await Expect("nothing happened", 0, "0");
                await Expect("online", 1, "window.dispatchEvent(new Event('online'))");
                await Expect("shown from the back/forward cache", 1, "window.dispatchEvent(new PageTransitionEvent('pageshow', { persisted: true }))");
                await Expect("an ordinary pageshow", 0, "window.dispatchEvent(new PageTransitionEvent('pageshow', { persisted: false }))");
                await Expect("goes on after it was frozen", 1, "document.dispatchEvent(new Event('resume'))");
                await Expect("hidden", 0, Hide);
                await Expect("shown after a short look elsewhere", 0, Show);
                await Expect("hidden again", 0, Hide);
                await Task.Delay(5000);
                await Expect("shown after a while, and online", 1, Show + "window.dispatchEvent(new Event('online'))");
                await Expect("hidden a third time", 0, Hide);
                await Task.Delay(5000);
                await Expect("shown after a while", 1, Show);
            }
            finally { JS.CallVoid("eval", "delete document.visibilityState"); }
        }

        private record ChatState(bool Joined, int PeerCount, int OpenChannels, string? LastIncoming, int IncomingCount);

        // SpawnJS marshals nothing through JSON and has no JsonElement marshaller, so the state
        // object published by ChatRoom.razor is read field by field through the typed marshallers.
        // Reading it as a JsonElement silently yielded null for every poll, which made this test
        // fail on its own instrument no matter what the chat wiring was actually doing.
        private static ChatState? GetState(SpawnJSRuntime js, string id)
        {
            using var state = js.Get<SpawnJSObject?>($"chatRoomState_{id}");
            if (state?.JSRef is not { } r) return null;
            return new ChatState(
                Joined: r.Get<bool?>("joined") ?? false,
                PeerCount: r.Get<int?>("peerCount") ?? 0,
                OpenChannels: r.Get<int?>("openChannels") ?? 0,
                LastIncoming: r.Get<string?>("lastIncoming"),
                IncomingCount: r.Get<int?>("incomingCount") ?? 0);
        }

        private static async Task WaitFor(Func<bool> predicate, int timeoutSeconds, string label, Func<string>? diagDump = null)
        {
            var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
            var nextDiag = DateTime.UtcNow.AddSeconds(3);
            while (DateTime.UtcNow < deadline)
            {
                try { if (predicate()) return; } catch { }
                if (diagDump != null && DateTime.UtcNow >= nextDiag)
                {
                    try { Console.WriteLine($"[WaitFor] {label}: {diagDump()}"); } catch { }
                    nextDiag = DateTime.UtcNow.AddSeconds(3);
                }
                await Task.Delay(200);
            }
            var final = diagDump != null ? $" (final state: {diagDump()})" : "";
            throw new Exception($"Timeout ({timeoutSeconds}s) waiting for: {label}{final}");
        }
    }
}
