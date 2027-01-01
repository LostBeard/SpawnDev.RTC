using SpawnDev.RTC.Browser;
using SpawnDev.UnitTesting;

namespace SpawnDev.RTC.Demo.Shared.UnitTests
{
    public abstract partial class RTCTestBase
    {
        /// <summary>
        /// Connections made at the same moment all connect. Safari loses them: of twelve pairs at once not one ever got a packet, so in the browser they take turns to look for their
        /// addresses.
        /// </summary>
        [TestMethod(Timeout = 90000)]
        public async Task ManyConnectionsAtOnce_AllConnect()
        {
            const int pairs = 12;
            var connected = await PairsAtOnceAsync(pairs);
            if (connected != pairs) throw new Exception($"{connected} of {pairs} pairs made at once connected");
        }

        /// <summary>The same with the turns switched off: shows that the test above tests something, and when Safari has mended it.</summary>
        [TestMethod(Timeout = 90000)]
        public async Task<string> ManyConnectionsAtOnce_WithoutTurns_IsReported()
        {
            if (!OperatingSystem.IsBrowser() || !BrowserRTCPeerConnection.TakesTurns) throw new UnsupportedTestException("only Safari needs the turns");
            BrowserRTCPeerConnection.TakesTurns = false;
            try { return $"without turns {await PairsAtOnceAsync(12)} of 12 pairs made at once connected"; }
            finally { BrowserRTCPeerConnection.TakesTurns = true; }
        }

        private static async Task<int> PairsAtOnceAsync(int count)
        {
            var all = new List<IRTCPeerConnection>();
            try
            {
                var offers = await Task.WhenAll(Enumerable.Range(0, count).Select(async _ =>
                {
                    var a = RTCPeerConnectionFactory.Create();
                    all.Add(a);
                    var open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    a.CreateDataChannel("x").OnOpen += () => open.TrySetResult();
                    await a.SetLocalDescription(await a.CreateOffer());
                    return (a, open, sdp: (await a.WaitForCandidatesAsync(null))!);
                }));
                // Every offer is there before the first one is answered, as with a tracker.
                var done = await Task.WhenAll(offers.Select(async o =>
                {
                    var b = RTCPeerConnectionFactory.Create();
                    all.Add(b);
                    await b.SetRemoteDescription(new RTCSessionDescriptionInit { Type = "offer", Sdp = o.sdp });
                    await b.SetLocalDescription(await b.CreateAnswer());
                    await o.a.SetRemoteDescription(new RTCSessionDescriptionInit { Type = "answer", Sdp = (await b.WaitForCandidatesAsync(null))! });
                    return await Task.WhenAny(o.open.Task, Task.Delay(15000)) == o.open.Task;
                }));
                return done.Count(d => d);
            }
            finally
            {
                foreach (var pc in all) pc.Dispose();
            }
        }
    }
}
