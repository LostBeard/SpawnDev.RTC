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

        /// <summary>When two connections are closed in the same moment, both other sides hear of it. Safari lost the goodbye of one of them, and the other side kept a peer that had left.</summary>
        [TestMethod(Timeout = 90000)]
        public async Task TwoClosedAtOnce_BothOtherSidesHearOfIt()
        {
            var (heard, of) = await CloseTwoAtOnceAsync(6);
            if (heard != of) throw new Exception($"{heard} of {of} other sides heard within 2 s that the connection was closed");
        }

        /// <summary>The same without the closing of the channels first: shows that the test above tests something, and when Safari has mended it.</summary>
        [TestMethod(Timeout = 90000)]
        public async Task<string> TwoClosedAtOnce_WithoutGoodbye_IsReported()
        {
            if (!OperatingSystem.IsBrowser() || !BrowserRTCPeerConnection.TakesTurns) throw new UnsupportedTestException("only Safari needs it");
            BrowserRTCPeerConnection.TakesTurns = false;
            try { var (heard, of) = await CloseTwoAtOnceAsync(6); return $"without it {heard} of {of} other sides heard that the connection was closed"; }
            finally { BrowserRTCPeerConnection.TakesTurns = true; }
        }

        private async Task<(int Heard, int Of)> CloseTwoAtOnceAsync(int rounds)
        {
            var heard = 0;
            for (var round = 0; round < rounds; round++)
            {
                var pairs = new List<(IRTCPeerConnection A, IRTCPeerConnection B, IRTCDataChannel Channel, Task Closed)>();
                for (var i = 0; i < 2; i++)
                {
                    var a = RTCPeerConnectionFactory.Create();
                    var b = RTCPeerConnectionFactory.Create();
                    TaskCompletionSource New() => new(TaskCreationOptions.RunContinuationsAsynchronously);
                    TaskCompletionSource open = New(), theirs = New(), closed = New();
                    b.OnDataChannel += c => { c.OnClose += () => closed.TrySetResult(); theirs.TrySetResult(); };
                    var channel = a.CreateDataChannel("x");
                    channel.OnOpen += () => open.TrySetResult();
                    await a.SetLocalDescription(await a.CreateOffer());
                    await b.SetRemoteDescription(new RTCSessionDescriptionInit { Type = "offer", Sdp = (await a.WaitForCandidatesAsync(null))! });
                    await b.SetLocalDescription(await b.CreateAnswer());
                    await a.SetRemoteDescription(new RTCSessionDescriptionInit { Type = "answer", Sdp = (await b.WaitForCandidatesAsync(null))! });
                    await Task.WhenAll(open.Task, theirs.Task).WaitAsync(TimeSpan.FromSeconds(15));
                    pairs.Add((a, b, channel, closed.Task));
                }
                await Task.Delay(200);
                foreach (var p in pairs)
                {
                    if (round % 2 == 0) p.Channel.Dispose(); // as SpawnDev.WebTorrent does
                    p.A.Close();
                    if (p.A.ConnectionState != "closed") throw new Exception($"our own side is \"{p.A.ConnectionState}\" after Close()");
                    p.A.Dispose();
                }
                await Task.WhenAny(Task.WhenAll(pairs.Select(p => p.Closed)), Task.Delay(2000));
                heard += pairs.Count(p => p.Closed.IsCompleted);
                foreach (var p in pairs) p.B.Dispose();
            }
            return (heard, rounds * 2);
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
