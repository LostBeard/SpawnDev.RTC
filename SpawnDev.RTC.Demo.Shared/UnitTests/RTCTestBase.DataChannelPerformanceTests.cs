using SpawnDev.RTC;
using SpawnDev.UnitTesting;

namespace SpawnDev.RTC.Demo.Shared.UnitTests
{
    /// <summary>
    /// Data channel latency and throughput at DEFAULT settings (2026-11-30, from SpawnDev.Swarm's Bench_BulkThroughput). On desktop the
    /// fork's DtlsSrtpTransport.Receive slept 25 ms whenever its queue was empty, so a packet on an idle or drained connection waited up
    /// to ~30 ms before SCTP saw it, and the SCTP sender's congestion window never grew: default settings moved ~0.23 MB/s.
    /// </summary>
    public abstract partial class RTCTestBase
    {
        private static async Task<(IRTCPeerConnection A, IRTCPeerConnection B, IRTCDataChannel ChA, IRTCDataChannel ChB)> OpenPerfChannelAsync()
        {
            var a = RTCPeerConnectionFactory.Create(new RTCPeerConnectionConfig());
            var b = RTCPeerConnectionFactory.Create(new RTCPeerConnectionConfig());
            a.OnIceCandidate += c => { if (c != null) _ = b.AddIceCandidate(c); };
            b.OnIceCandidate += c => { if (c != null) _ = a.AddIceCandidate(c); };
            var bChannel = new TaskCompletionSource<IRTCDataChannel>(TaskCreationOptions.RunContinuationsAsynchronously);
            b.OnDataChannel += ch => { if (ch.ReadyState == "open") bChannel.TrySetResult(ch); else ch.OnOpen += () => bChannel.TrySetResult(ch); };
            var chA = a.CreateDataChannel("perf");
            var aOpen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            chA.OnOpen += () => aOpen.TrySetResult();
            var offer = await a.CreateOffer();
            await a.SetLocalDescription(offer);
            await b.SetRemoteDescription(offer);
            var answer = await b.CreateAnswer();
            await b.SetLocalDescription(answer);
            await a.SetRemoteDescription(answer);
            var both = Task.WhenAll(aOpen.Task, bChannel.Task);
            if (await Task.WhenAny(both, Task.Delay(20000)) != both) throw new Exception($"the data channel did not open within 20 s ({LinkDiagnostics(a, b)})");
            return (a, b, chA, await bChannel.Task);
        }

        /// <summary>
        /// Small messages on an idle connection come back fast: 40 sequential ping-pongs of 16 bytes, median round trip under 10 ms.
        /// Before the DtlsSrtpTransport fix, each side could sleep 25 ms before seeing the packet (~50 ms per round trip on desktop).
        /// </summary>
        [TestMethod(Timeout = 120_000)]
        public async Task DataChannel_IdleConnection_PingPongLatencyLow()
        {
            var (a, b, chA, chB) = await OpenPerfChannelAsync();
            try
            {
                chB.OnBinaryMessage += m => chB.Send(m); // echo
                var rtts = new List<double>();
                for (int i = 0; i < 40; i++)
                {
                    var back = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    void OnBack(byte[] m) => back.TrySetResult();
                    chA.OnBinaryMessage += OnBack;
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    chA.Send(new byte[16]);
                    if (await Task.WhenAny(back.Task, Task.Delay(5000)) != back.Task) throw new Exception($"ping {i} was not echoed within 5 s");
                    rtts.Add(sw.Elapsed.TotalMilliseconds);
                    chA.OnBinaryMessage -= OnBack;
                    await Task.Delay(30); // let the connection go idle between pings
                }
                rtts.Sort();
                var median = rtts[rtts.Count / 2];
                if (median >= 10) throw new Exception($"median idle ping-pong {median:F1} ms (p90 {rtts[(int)(rtts.Count * 0.9)]:F1} ms) is not under 10 ms");
            }
            finally
            {
                a.Close(); b.Close(); a.Dispose(); b.Dispose();
            }
        }

        /// <summary>
        /// Desktop: the SCTP sender's congestion window grows under load (RFC 4960 7.2.1 slow start). It used to test "fully utilized"
        /// after the SACK had removed what it acknowledged, so cwnd stayed at its initial 4380 bytes. After 8 MB of bulk at default settings
        /// cwnd must be at least 10x that.
        /// </summary>
        [TestMethod(Timeout = 180_000)]
        public async Task DataChannel_SctpCongestionWindow_GrowsUnderLoad()
        {
            if (OperatingSystem.IsBrowser()) return; // the browser's native SCTP stack manages its own window
            var (a, b, chA, chB) = await OpenPerfChannelAsync();
            try
            {
                const int total = 8_000_000, size = 64 * 1024;
                long received = 0;
                var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                chB.OnBinaryMessage += m => { if (Interlocked.Add(ref received, m.Length) >= total) done.TrySetResult(); };
                var payload = new byte[size];
                uint maxCwnd = 0;
                var assoc = ((SpawnDev.RTC.Desktop.DesktopRTCPeerConnection)a).NativeConnection.sctp.RTCSctpAssociation;
                // Private fields of a base class are not visible through the derived type: walk the hierarchy.
                static System.Reflection.FieldInfo Field(Type? t, string name)
                {
                    for (; t != null; t = t.BaseType)
                        if (t.GetField(name, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly) is { } f) return f;
                    throw new Exception($"field {name} not found");
                }
                var sender = Field(assoc.GetType(), "_dataSender").GetValue(assoc)!;
                var cwndField = Field(sender.GetType(), "_congestionWindow");
                for (int sent = 0; sent < total; sent += size)
                {
                    while (chA.BufferedAmount > 2 * 1024 * 1024) { maxCwnd = Math.Max(maxCwnd, (uint)cwndField.GetValue(sender)!); await Task.Delay(5); }
                    chA.Send(payload);
                }
                while (!done.Task.IsCompleted) { maxCwnd = Math.Max(maxCwnd, (uint)cwndField.GetValue(sender)!); if (await Task.WhenAny(done.Task, Task.Delay(10)) == done.Task) break; }
                if (maxCwnd < 10 * 4380) throw new Exception($"the SCTP congestion window peaked at {maxCwnd} bytes under 8 MB of load (initial 4380): slow start is not growing it");
            }
            finally
            {
                a.Close(); b.Close(); a.Dispose(); b.Dispose();
            }
        }

        /// <summary>
        /// Backpressure the way SpawnDev.WebTorrent applies it: a 64 KB threshold, and the sender waits ONLY on OnBufferedAmountLow (no
        /// polling fallback) before sending more. 16 MB must move at 8 MB/s or better, and BufferedAmount must read 0 once drained.
        /// On desktop the event used to be emulated by polling bufferedAmount every 20 ms, which held this pattern near 64 KB per poll
        /// (WebTorrent measured 1.4-2.8 MB/s desktop to Chrome); the fork now raises it natively from the SCTP send loop (2026-12-14).
        /// </summary>
        [TestMethod(Timeout = 180_000)]
        public async Task DataChannel_BufferedAmountLowBackpressure_64KB_KeepsThroughput()
        {
            // Measured 2027-01-01 with plain JavaScript in four sessions: 289 standstills of more than 3 s in 424 transfers in Safari 17.3, with the buffer
            // above the threshold; none in 869 in Safari 18.4. They end by themselves, mostly within seconds.
            if (BrowserIs("Version/16.") || BrowserIs("Version/17.")) throw new UnsupportedTestException("the data channel of Safari 16 and 17 itself stands still for seconds in a transfer like this");
            var (a, b, chA, chB) = await OpenPerfChannelAsync();
            try
            {
                const int total = 16 * 1024 * 1024, size = 16 * 1024, threshold = 64 * 1024;
                long received = 0;
                var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                chB.OnBinaryMessage += m => { if (Interlocked.Add(ref received, m.Length) >= total) done.TrySetResult(); };
                chA.BufferedAmountLowThreshold = threshold;
                var low = new SemaphoreSlim(0);
                chA.OnBufferedAmountLow += () => low.Release();
                var payload = new byte[size];
                var sw = System.Diagnostics.Stopwatch.StartNew();
                int eventWaitTimeouts = 0;
                for (int sent = 0; sent < total; sent += size)
                {
                    // Event only: a missed or late event shows up as time, which is what this measures.
                    while (chA.BufferedAmount > threshold)
                        if (!await low.WaitAsync(5000)) { eventWaitTimeouts++; break; }
                    chA.Send(payload);
                }
                if (await Task.WhenAny(done.Task, Task.Delay(120000)) != done.Task) throw new Exception($"only {received} of {total} bytes arrived in 120 s");
                var mbps = total / 1e6 / sw.Elapsed.TotalSeconds;
                var drainedUntil = DateTime.UtcNow.AddSeconds(5);
                while (chA.BufferedAmount != 0 && DateTime.UtcNow < drainedUntil) await Task.Delay(20);
                Console.WriteLine($"64 KB backpressure: {mbps:F1} MB/s, event-wait timeouts {eventWaitTimeouts}, BufferedAmount after drain {chA.BufferedAmount}");
                if (eventWaitTimeouts > 0) throw new Exception($"OnBufferedAmountLow did not fire {eventWaitTimeouts} time(s) while the buffer was above the threshold");
                if (chA.BufferedAmount != 0) throw new Exception($"BufferedAmount reads {chA.BufferedAmount} after everything was delivered");
                var least = AtHome ? 8.0 : 4.0;   // a shared Mac at BrowserStack moved 6.3
                if (mbps < least) throw new Exception($"64 KB event-driven backpressure moved {mbps:F2} MB/s, under {least} MB/s");
            }
            finally
            {
                a.Close(); b.Close(); a.Dispose(); b.Dispose();
            }
        }

        /// <summary>
        /// Bulk throughput at DEFAULT settings (no SCTP tuning): 8 MB in 64 KB messages, at least 2 MB/s. Before the DTLS and congestion
        /// window fixes the desktop sender moved ~0.23 MB/s.
        /// </summary>
        [TestMethod(Timeout = 180_000)]
        public async Task DataChannel_DefaultSettings_BulkThroughputAtLeast2MBps()
        {
            var (a, b, chA, chB) = await OpenPerfChannelAsync();
            try
            {
                const int total = 8_000_000, size = 64 * 1024;
                long received = 0;
                var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                chB.OnBinaryMessage += m => { if (Interlocked.Add(ref received, m.Length) >= total) done.TrySetResult(); };
                chA.BufferedAmountLowThreshold = 512 * 1024;
                var low = new SemaphoreSlim(0);
                chA.OnBufferedAmountLow += () => low.Release();
                var payload = new byte[size];
                var sw = System.Diagnostics.Stopwatch.StartNew();
                for (int sent = 0; sent < total; sent += size)
                {
                    while (chA.BufferedAmount > 2 * 1024 * 1024) await low.WaitAsync(50);
                    chA.Send(payload);
                }
                if (await Task.WhenAny(done.Task, Task.Delay(120000)) != done.Task) throw new Exception($"only {received} of {total} bytes arrived in 120 s");
                var mbps = total / 1e6 / sw.Elapsed.TotalSeconds;
                if (mbps < 2.0) throw new Exception($"default-settings bulk throughput {mbps:F2} MB/s is under 2 MB/s");
            }
            finally
            {
                a.Close(); b.Close(); a.Dispose(); b.Dispose();
            }
        }
    }
}
