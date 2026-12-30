using SpawnDev.RTC.Browser;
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
