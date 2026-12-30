using SpawnDev.RTC.Browser;
using SpawnDev.RTC.Signaling;
using SpawnDev.UnitTesting;

namespace SpawnDev.RTC.Demo.Shared.UnitTests
{
    /// <summary>Addresses that a browser hides behind names (&lt;guid&gt;.local), and a lookup of such a name that fails.</summary>
    public abstract partial class RTCTestBase
    {
        /// <summary>
        /// Two pages of one network whose first lookup of each other's name fails connect all the same, with trickled addresses and with one complete description. They used to stay
        /// "new" until somebody gave up. The failed lookup is made here: the browser does not get the addresses the first time.
        /// </summary>
        [TestMethod(Timeout = 60000)]
        public async Task NameLookup_FirstOneFails_ConnectsAllTheSame()
        {
            if (!OperatingSystem.IsBrowser()) throw new UnsupportedTestException("only a browser hides addresses behind names");
            // A page with permission for the microphone shows its real addresses, so every address of the PC itself counts as a name here.
            BrowserRTCPeerConnection.IsName = c => c.Contains(" typ host");
            BrowserRTCPeerConnection.LosesNames = true;
            var before = BrowserRTCPeerConnection.NamesLookedUpAgain;
            try
            {
                var trickled = ConnectPairAsync(null, 15000);
                var complete = CompleteDescriptionsAsync();
                await Task.WhenAll(trickled, complete);
                var (pc1, pc2) = await trickled;
                pc1.Dispose();
                pc2.Dispose();
                if (BrowserRTCPeerConnection.NamesLookedUpAgain == before) throw new Exception("no name was looked up again, so this has tested nothing");
            }
            finally
            {
                BrowserRTCPeerConnection.LosesNames = false;
                BrowserRTCPeerConnection.IsName = BrowserRTCPeerConnection.DefaultIsName;
            }
        }

        private static async Task CompleteDescriptionsAsync()
        {
            using var a = RTCPeerConnectionFactory.Create();
            using var b = RTCPeerConnectionFactory.Create();
            var channel = a.CreateDataChannel("x");
            var open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            channel.OnOpen += () => open.TrySetResult();
            await a.SetLocalDescription(await a.CreateOffer());
            await b.SetRemoteDescription(new RTCSessionDescriptionInit { Type = "offer", Sdp = (await a.WaitForCandidatesAsync(null))! });
            await b.SetLocalDescription(await b.CreateAnswer());
            await a.SetRemoteDescription(new RTCSessionDescriptionInit { Type = "answer", Sdp = (await b.WaitForCandidatesAsync(null))! });
            if (await Task.WhenAny(open.Task, Task.Delay(15000)) != open.Task)
                throw new Exception($"complete descriptions: not open after 15 s, {a.IceConnectionState} / {b.IceConnectionState}");
        }

        /// <summary>With a TURN server such a pair connects through the relay. It moves to the direct way once the address is known, and used to stay on the relay for good.</summary>
        [TestMethod(Timeout = 90000)]
        public async Task NameLookup_FirstOneFails_LeavesTheRelay()
        {
            if (!OperatingSystem.IsBrowser()) throw new UnsupportedTestException("only a browser hides addresses behind names");
            if (BrowserIs("Firefox")) throw new UnsupportedTestException("Firefox stays with the first way that works");
            var peerId = new byte[20];
            System.Security.Cryptography.RandomNumberGenerator.Fill(peerId);
            var tracker = new TrackerSignalingClient("wss://hub.spawndev.com:44365/announce", peerId);
            var room = RoomKey.FromString($"rtc-name-relay-{Guid.NewGuid():N}");
            IRTCPeerConnection? pc1 = null, pc2 = null;
            BrowserRTCPeerConnection.IsName = c => c.Contains(" typ ") && !c.Contains(" typ relay"); // only the relay is known at first
            BrowserRTCPeerConnection.LosesNames = true;
            try
            {
                var creds = await tracker.PrepareTurnAsync(room, TimeSpan.FromSeconds(15)) ?? throw new Exception("the hub issued no TURN credentials");
                (pc1, pc2) = await ConnectPairAsync(new RTCPeerConnectionConfig().WithTurn(creds), 20000);
                var (r1, r2) = (await WaitForRouteAsync(pc1, "pc1"), await WaitForRouteAsync(pc2, "pc2"));
                if (!r1.IsRelayed || !r2.IsRelayed) throw new Exception($"the pair was not on the relay at first, so this tests nothing: {r1} / {r2}");
                // The side that answered moves over when data reaches it the new way, so something has to be sent, as an app does.
                var traffic = pc1.CreateDataChannel("traffic");
                for (var until = DateTime.UtcNow.AddSeconds(20); r1.IsRelayed || r2.IsRelayed; (r1, r2) = (await WaitForRouteAsync(pc1, "pc1"), await WaitForRouteAsync(pc2, "pc2")))
                {
                    if (DateTime.UtcNow > until) throw new Exception($"still on the relay after 20 s: {r1} / {r2}");
                    if (traffic.ReadyState == "open") traffic.Send("x");
                    await Task.Delay(250);
                }
            }
            finally
            {
                BrowserRTCPeerConnection.LosesNames = false;
                BrowserRTCPeerConnection.IsName = BrowserRTCPeerConnection.DefaultIsName;
                pc1?.Dispose();
                pc2?.Dispose();
                try { await tracker.AnnounceAsync(room, new AnnounceOptions { Event = "stopped", NumWant = 0 }); } catch { }
                await tracker.DisposeAsync();
            }
        }

        /// <summary>
        /// Firefox ends its search for addresses with an empty one, "there will be no more". That is not reported as a new address, and a connection that is given one, from
        /// a page that passes it on, connects all the same.
        /// </summary>
        [TestMethod(Timeout = 60000)]
        public async Task EmptyCandidate_IsNoCandidate()
        {
            using var a = RTCPeerConnectionFactory.Create();
            using var b = RTCPeerConnectionFactory.Create();
            var empty = 0;
            var channel = a.CreateDataChannel("x");
            var open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            channel.OnOpen += () => open.TrySetResult();
            a.OnIceCandidate += c => { if (string.IsNullOrEmpty(c?.Candidate)) empty++; };
            b.OnIceCandidate += c => { if (string.IsNullOrEmpty(c?.Candidate)) empty++; };
            await a.SetLocalDescription(await a.CreateOffer());
            await b.SetRemoteDescription(new RTCSessionDescriptionInit { Type = "offer", Sdp = (await a.WaitForCandidatesAsync(null))! });
            await b.AddIceCandidate(new RTCIceCandidateInit { Candidate = "", SdpMid = "0", SdpMLineIndex = 0 });
            await b.SetLocalDescription(await b.CreateAnswer());
            await a.SetRemoteDescription(new RTCSessionDescriptionInit { Type = "answer", Sdp = (await b.WaitForCandidatesAsync(null))! });
            await a.AddIceCandidate(new RTCIceCandidateInit { Candidate = "", SdpMid = "0", SdpMLineIndex = 0 });
            if (await Task.WhenAny(open.Task, Task.Delay(15000)) != open.Task) throw new Exception($"not open after 15 s: {a.IceConnectionState} / {b.IceConnectionState}");
            if (empty > 0) throw new Exception($"{empty} empty candidates were reported");
        }

        /// <summary>The names in a description come with what the browser needs to take them again: the part they belong to and its user name.</summary>
        [TestMethod(Timeout = 10000)]
        public Task NameLookup_NamesOfADescription_AreFound()
        {
            const string Sdp = "v=0\r\na=ice-ufrag:all\r\nm=audio 9 X 0\r\na=candidate:1 1 udp 5 aaa.local 1000 typ host\r\na=candidate:2 1 udp 4 192.0.2.1 1001 typ srflx\r\na=mid:0\r\n"
                + "m=application 9 X 1\r\na=mid:data\r\na=ice-ufrag:own\r\na=candidate:3 1 udp 3 bbb.local 1002 typ host\r\na=candidate:4 1 udp 3 ccc.local 1003 typ host\r\n";
#pragma warning disable CA1416 // reads text only
            var got = string.Join(" | ", BrowserRTCPeerConnection.NamedAddresses(Sdp).Select(c => $"{c.Candidate.Split(' ')[4]} {c.SdpMid} {c.SdpMLineIndex} {c.UsernameFragment}"));
#pragma warning restore CA1416
            const string Expected = "aaa.local 0 0 all | bbb.local data 1 own | ccc.local data 1 own";
            if (got != Expected) throw new Exception($"expected '{Expected}', got '{got}'");
            return Task.CompletedTask;
        }
    }
}
