using SpawnDev.RTC;
using SpawnDev.UnitTesting;

namespace SpawnDev.RTC.Demo.Shared.UnitTests
{
    /// <summary>
    /// Desktop: closing a peer connection releases its UDP sockets at once, not when the GC finalizes them (2026-12-01, from Data's
    /// SpawnDev.AI hive gates: an unhandled SocketException 10055 WSAENOBUFS from Socket.Bind after a long series of connections).
    /// </summary>
    public abstract partial class RTCTestBase
    {
        private static void Must(bool condition, string message) { if (!condition) throw new Exception(message); }

        /// <summary>
        /// For a link that did not open: both connections' states and, on desktop, their ICE candidates and candidate-pair states
        /// (SpawnDev.Swarm PLAN item 2a: in-process links failing ICE on both sides, only while the browser lane runs).
        /// </summary>
        internal static string LinkDiagnostics(IRTCPeerConnection a, IRTCPeerConnection b)
        {
            static string D(string n, IRTCPeerConnection pc) => $"{n}: connection {pc.ConnectionState}, ice {pc.IceConnectionState}" +
                (pc is SpawnDev.RTC.Desktop.DesktopRTCPeerConnection d ? $" [{d.GetIceDiagnostics()}]" : "");
            return $"{D("A", a)}; {D("B", b)}";
        }

        private static System.Net.Sockets.Socket RtpSocketOf(IRTCPeerConnection pc) =>
            ((SpawnDev.RTC.Desktop.DesktopRTCPeerConnection)pc).NativeConnection.GetRtpChannel().RtpSocket;

        /// <summary>A connected pair, closed and disposed: each side's RTP/ICE socket is closed immediately.</summary>
        [TestMethod(Timeout = 120_000)]
        public async Task PeerConnection_Close_ReleasesUdpSocketsAtOnce()
        {
            if (OperatingSystem.IsBrowser()) return; // the browser owns its sockets
            var (a, b, chA, chB) = await OpenPerfChannelAsync();
            var sa = RtpSocketOf(a);
            var sb = RtpSocketOf(b);
            Must(!sa.SafeHandle.IsClosed && !sb.SafeHandle.IsClosed, "the sockets were closed before the connections were");
            a.Close(); b.Close(); a.Dispose(); b.Dispose();
            var by = DateTime.UtcNow.AddSeconds(2);
            while ((!sa.SafeHandle.IsClosed || !sb.SafeHandle.IsClosed) && DateTime.UtcNow < by) await Task.Delay(50);
            Must(sa.SafeHandle.IsClosed && sb.SafeHandle.IsClosed,
                $"after Close + Dispose the RTP/ICE sockets are still open (a: {(sa.SafeHandle.IsClosed ? "closed" : "OPEN")}, b: {(sb.SafeHandle.IsClosed ? "closed" : "OPEN")}): they wait for the GC");
        }

        /// <summary>
        /// The published browser app is trimmed. This library's own classes must stay whole: an app may turn them into JSON, which reads their
        /// properties by reflection, and the trimmer does not see that (the tracker messages went out empty that way, 2026-12-24). Looked up by
        /// name, because the trimmer keeps what a typeof() names.
        /// </summary>
        [TestMethod]
        public Task PublishedApp_KeepsTheLibrarysClassesWhole()
        {
            var types = typeof(RTCPeerConnectionFactory).Assembly.GetTypes().Where(t => !t.IsNested && (t.Namespace is "SpawnDev.RTC" or "SpawnDev.RTC.Signaling")).ToDictionary(t => t.Name);
            var wrong = new List<string>();
            foreach (var (name, properties) in new[] { ("TrackerAnnounceMessage", 10), ("TrackerAnswerMessage", 7), ("RTCIceCandidateInit", 4), ("RTCSessionDescriptionInit", 2), ("RTCIceServerConfig", 3),
                ("RTCPeerConnectionConfig", 9), ("RTCMediaTrackSettings", 11) })   // these two lose properties in this app without SpawnDev.RTC.Keep.xml
            {
                int found = types.TryGetValue(name, out var t) ? t.GetProperties().Count(p => p.GetMethod != null && p.SetMethod != null) : -1;
                if (found != properties) wrong.Add($"{name}: {found} of {properties} properties");
            }
            Must(wrong.Count == 0, $"missing in this build: {string.Join("; ", wrong)}");
            return Task.CompletedTask;
        }

        /// <summary>
        /// Browser: closed and disposed connections leave nothing behind in the page. Their events used to stay in SpawnJS's object table until
        /// .NET's garbage collector ran, and an event keeps its connection: Chrome counts a closed connection until it is freed, so a page
        /// that had made 500 of them could not connect any more (2026-12-24, SpawnDev.WebTorrent's full test run).
        /// </summary>
        [TestMethod(Timeout = 60_000)]
        public async Task PeerConnection_Dispose_LeavesNothingHeldInThePage()
        {
            if (!OperatingSystem.IsBrowser()) return;
            async Task OnePair()
            {
                var (a, b, chA, chB) = await OpenPerfChannelAsync();
                var got = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                chB.OnBinaryMessage += _ => got.TrySetResult();
                chA.Send(new byte[16]);
                await got.Task.WaitAsync(TimeSpan.FromSeconds(10));
                chA.Dispose(); chB.Dispose(); a.Dispose(); b.Dispose();
            }
            using var table = SpawnDev.SpawnJS.SpawnJSRuntime.Instance.Get<SpawnDev.SpawnJS.SpawnJSObjectReference>("SpawnJSInterop.spawnJSObjects");
            await OnePair();   // anything made once per page is there before the count
            await Task.Delay(300);
            var before = table.Keys().ToHashSet();
            const int pairs = 10;
            for (int i = 0; i < pairs; i++) await OnePair();
            await Task.Delay(300);
            var names = table.Keys().Where(k => !before.Contains(k))
                .Select(k => { try { return table.Get<string?>($"{k}.constructor.name") ?? "?"; } catch { return "?"; } }).ToList();
            var held = string.Join(", ", names.GroupBy(n => n).OrderByDescending(g => g.Count()).Select(g => $"{g.Count()} {g.Key}"));
            Console.WriteLine($"held after {pairs} pairs: {names.Count} ({held})");
            Must(!names.Any(n => n.Contains("Event") || n.StartsWith("RTC")), $"after {pairs} pairs of connections were disposed the page still holds {names.Count} objects: {held}");
        }

        /// <summary>
        /// Desktop: a connected pair's ICE diagnostics (for explaining a failed connection, SpawnDev.Swarm PLAN item 2a) name the
        /// connection's state, its host candidates, and at least one candidate pair that succeeded. (Whether the remote has sent its own
        /// check on that pair is reported but not required: the controlling side can succeed from its check's response first.)
        /// </summary>
        [TestMethod(Timeout = 60_000)]
        public async Task PeerConnection_IceDiagnostics_DescribeCandidatesAndPairs()
        {
            if (OperatingSystem.IsBrowser()) return;
            var (a, b, _, _) = await OpenPerfChannelAsync();
            try
            {
                var d = ((SpawnDev.RTC.Desktop.DesktopRTCPeerConnection)a).GetIceDiagnostics();
                Must(d.Contains("ice connected") && d.Contains("local [host/") && d.Contains("remote [") && d.Contains("Succeeded") && d.Contains("sent ")
                    && System.Text.RegularExpressions.Regex.IsMatch(d, @"timer ticks [1-9]") && System.Text.RegularExpressions.Regex.IsMatch(d, @"\(total [1-9]") && d.Contains("success ") && (d.Contains("controlling") || d.Contains("controlled")),
                    $"the ICE diagnostics of a connected pair do not describe it: {d}");
            }
            finally
            {
                a.Close(); b.Close(); a.Dispose(); b.Dispose();
            }
        }

        /// <summary>
        /// Both platforms: sending on a data channel that is not open yet throws (the browser's InvalidStateError) instead of losing the
        /// message. Desktop used to log a warning and drop it.
        /// </summary>
        [TestMethod(Timeout = 30_000)]
        public async Task DataChannel_SendBeforeOpen_Throws()
        {
            var pc = RTCPeerConnectionFactory.Create(new RTCPeerConnectionConfig());
            try
            {
                var ch = pc.CreateDataChannel("early");
                Must(ch.ReadyState == "connecting", $"a new channel on an unconnected peer connection is {ch.ReadyState}, expected connecting");
                Exception? thrown = null;
                try { ch.Send("lost?"); } catch (Exception ex) { thrown = ex; }
                Must(thrown != null, "Send on a connecting data channel did not throw: the message would be lost silently");
                await Task.CompletedTask;
            }
            finally { pc.Close(); pc.Dispose(); }
        }

        /// <summary>
        /// 30 connect / close cycles do not leave UDP endpoints behind. On Windows only this process's are counted: the count of the whole
        /// machine rose by 38 in a run beside the browser half of the tests, without a leak. Elsewhere it is the machine's count, with room
        /// for what other processes open.
        /// </summary>
        [TestMethod(Timeout = 300_000)]
        public async Task PeerConnection_ManyCycles_NoUdpEndpointsLeftBehind()
        {
            if (OperatingSystem.IsBrowser()) return;
            var own = OperatingSystem.IsWindows();
            int Udp() => own ? OwnUdpEndpoints() : System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveUdpListeners().Length;
            const int cycles = 30;
            var margin = own ? 4 : cycles - 1;
            var before = Udp();
            for (int i = 0; i < cycles; i++)
            {
                var (a, b, _, _) = await OpenPerfChannelAsync();
                if (own && i == 0) Must(Udp() >= 2, "two open connections show fewer than two UDP endpoints: the count does not work");
                a.Close(); b.Close(); a.Dispose(); b.Dispose();
            }
            await Task.Delay(1000);
            var after = Udp();
            Must(after - before <= margin, $"{after - before} more UDP endpoints after {cycles} connect/close cycles (before {before}, after {after}): closed connections keep their sockets");
        }

        [System.Runtime.InteropServices.DllImport("iphlpapi.dll")]
        private static extern int GetExtendedUdpTable(byte[]? table, ref int size, int order, int family, int tableClass, int reserved);

        /// <summary>The UDP endpoints of this process, IPv4 and IPv6 (Windows).</summary>
        private static int OwnUdpEndpoints()
        {
            int count = 0;
            foreach (var (family, rowSize, pidAt) in new[] { (2, 12, 8), (23, 28, 24) })
            {
                int size = 0, error;
                byte[]? table = null;
                // 122: the table grew since its size was asked for.
                while ((error = GetExtendedUdpTable(table, ref size, 0, family, 1, 0)) == 122) table = new byte[size += 1024];
                if (error != 0 || table == null) throw new Exception($"GetExtendedUdpTable failed with error {error}");
                int rows = BitConverter.ToInt32(table, 0);
                for (int i = 0; i < rows; i++)
                    if (BitConverter.ToInt32(table, 4 + i * rowSize + pidAt) == Environment.ProcessId) count++;
            }
            return count;
        }
    }
}
