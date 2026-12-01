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
        /// 30 connect / close cycles do not leave UDP endpoints behind: the machine's UDP listener count afterwards is within a small
        /// margin of before (other processes may open a few), not up by two or more per connection.
        /// </summary>
        [TestMethod(Timeout = 300_000)]
        public async Task PeerConnection_ManyCycles_NoUdpEndpointsLeftBehind()
        {
            if (OperatingSystem.IsBrowser()) return;
            static int Udp() => System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveUdpListeners().Length;
            const int cycles = 30;
            var before = Udp();
            for (int i = 0; i < cycles; i++)
            {
                var (a, b, _, _) = await OpenPerfChannelAsync();
                a.Close(); b.Close(); a.Dispose(); b.Dispose();
            }
            await Task.Delay(1000);
            var after = Udp();
            Must(after - before < cycles, $"{after - before} more UDP endpoints after {cycles} connect/close cycles (before {before}, after {after}): closed connections keep their sockets");
        }
    }
}
