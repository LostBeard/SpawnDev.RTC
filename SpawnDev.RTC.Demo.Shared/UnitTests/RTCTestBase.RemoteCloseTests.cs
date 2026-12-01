using SpawnDev.RTC;
using SpawnDev.UnitTesting;

namespace SpawnDev.RTC.Demo.Shared.UnitTests
{
    /// <summary>
    /// When one side closes its peer connection, the other side's data channels must close promptly. Browsers do this
    /// through SCTP. Upstream SIPSorcery did not: it sent SHUTDOWN only after tearing down DTLS (so it never left), and it
    /// ignored a received ABORT or SHUTDOWN, so the remote's channels stayed "open" until ICE failed about 20 s later
    /// (found by Data through SpawnDev.Swarm, 2026-11-29). The fork now sends ABORT first and closes channels on receipt.
    /// </summary>
    public abstract partial class RTCTestBase
    {
        private static async Task<(IRTCPeerConnection pc1, IRTCPeerConnection pc2, IRTCDataChannel dc1, IRTCDataChannel dc2)> ConnectForCloseTest()
        {
            var pc1 = RTCPeerConnectionFactory.Create(new RTCPeerConnectionConfig());
            var pc2 = RTCPeerConnectionFactory.Create(new RTCPeerConnectionConfig());
            pc1.OnIceCandidate += c => { if (c != null) _ = pc2.AddIceCandidate(c); };
            pc2.OnIceCandidate += c => { if (c != null) _ = pc1.AddIceCandidate(c); };
            var dc2Task = new TaskCompletionSource<IRTCDataChannel>(TaskCreationOptions.RunContinuationsAsynchronously);
            pc2.OnDataChannel += ch =>
            {
                if (ch.ReadyState == "open") dc2Task.TrySetResult(ch);
                else ch.OnOpen += () => dc2Task.TrySetResult(ch);
            };
            var dc1 = pc1.CreateDataChannel("close-test");
            var dc1Open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            dc1.OnOpen += () => dc1Open.TrySetResult();
            var offer = await pc1.CreateOffer();
            await pc1.SetLocalDescription(offer);
            await pc2.SetRemoteDescription(offer);
            var answer = await pc2.CreateAnswer();
            await pc2.SetLocalDescription(answer);
            await pc1.SetRemoteDescription(answer);
            if (dc1.ReadyState == "open") dc1Open.TrySetResult();
            var both = Task.WhenAll(dc1Open.Task, dc2Task.Task);
            if (await Task.WhenAny(both, Task.Delay(20000)) != both) throw new Exception($"data channels did not open within 20 s ({LinkDiagnostics(pc1, pc2)})");
            return (pc1, pc2, dc1, await dc2Task.Task);
        }

        /// <summary>The offerer closes its peer connection: the answerer's data channel closes within 5 s.</summary>
        [TestMethod(Timeout = 60_000)]
        public async Task RemoteClose_OffererCloses_AnswererChannelCloses()
        {
            var (pc1, pc2, _, dc2) = await ConnectForCloseTest();
            try
            {
                var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                dc2.OnClose += () => closed.TrySetResult();
                var sw = System.Diagnostics.Stopwatch.StartNew();
                pc1.Close();
                if (await Task.WhenAny(closed.Task, Task.Delay(5000)) != closed.Task)
                    throw new Exception($"the remote data channel was still '{dc2.ReadyState}' 5 s after the peer closed");
                Console.WriteLine($"remote channel closed {sw.ElapsedMilliseconds} ms after the peer closed");
            }
            finally { pc1.Dispose(); pc2.Dispose(); }
        }

        /// <summary>The answerer closes its peer connection: the offerer's data channel closes within 5 s.</summary>
        [TestMethod(Timeout = 60_000)]
        public async Task RemoteClose_AnswererCloses_OffererChannelCloses()
        {
            var (pc1, pc2, dc1, _) = await ConnectForCloseTest();
            try
            {
                var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                dc1.OnClose += () => closed.TrySetResult();
                var sw = System.Diagnostics.Stopwatch.StartNew();
                pc2.Close();
                if (await Task.WhenAny(closed.Task, Task.Delay(5000)) != closed.Task)
                    throw new Exception($"the remote data channel was still '{dc1.ReadyState}' 5 s after the peer closed");
                Console.WriteLine($"remote channel closed {sw.ElapsedMilliseconds} ms after the peer closed");
            }
            finally { pc1.Dispose(); pc2.Dispose(); }
        }
    }
}
