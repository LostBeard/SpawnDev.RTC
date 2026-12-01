using System.Net;
using System.Net.Sockets;
using System.Text;
using SIPSorcery.Net;
using SIPSorcery.Sys;
using SpawnDev.UnitTesting;

namespace SpawnDev.RTC.DemoConsole.UnitTests
{
    /// <summary>Desktop-only tests of the SipSorcery fork's ICE agent, driven directly over UDP.</summary>
    public class DesktopIceTests
    {
        /// <summary>
        /// A binding request from a remote candidate the agent already knows, but whose checklist entry is not made yet, gets a
        /// SUCCESS response (RFC 8445 7.3). Before, it got a binding error: UpdateChecklist sets the candidate's end point and only
        /// then adds the entry, and a check landing in between was refused. The requester treats an error as fatal for the pair, so
        /// with a single host pair its ICE failed and its check timer stopped (SpawnDev.Swarm PLAN 2a, captured 2026-12-01: the
        /// controlling side "timer ticks 5", one check, never a success; the other side's check succeeded).
        /// Here the agent is started without gathering, so its check timer never builds the entry: the window stays open.
        /// </summary>
        [TestMethod(Timeout = 20000)]
        public async Task IceResponder_RequestFromKnownCandidateBeforeItsEntry_GetsSuccess()
        {
            var agent = new RtpIceChannel(IPAddress.Loopback, RTCIceComponent.rtp, null);
            agent.Start();
            using var peer = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            try
            {
                var peerEp = (IPEndPoint)peer.Client.LocalEndPoint!;
                var candidate = new SIPSorcery.Net.RTCIceCandidate(new SIPSorcery.Net.RTCIceCandidateInit
                {
                    candidate = $"candidate:1 1 udp 2130706431 127.0.0.1 {peerEp.Port} typ host",
                    sdpMid = "0",
                    sdpMLineIndex = 0,
                });
                candidate.SetDestinationEndPoint(peerEp);   // as UpdateChecklist does, just before it takes the checklist lock
                agent.AddRemoteCandidate(candidate);

                var request = new STUNMessage(STUNMessageTypesEnum.BindingRequest);
                request.Header.TransactionId = Encoding.ASCII.GetBytes(Crypto.GetRandomString(STUNHeader.TRANSACTION_ID_LENGTH));
                request.AddUsernameAttribute(agent.LocalIceUser + ":peer");
                request.Attributes.Add(new STUNAttribute(STUNAttributeTypesEnum.Priority, BitConverter.GetBytes(2130706431u)));
                request.Attributes.Add(new STUNAttribute(STUNAttributeTypesEnum.IceControlling, NetConvert.GetBytes(1UL)));
                var bytes = request.ToByteBufferStringKey(agent.LocalIcePassword, true);
                await peer.SendAsync(bytes, bytes.Length, new IPEndPoint(IPAddress.Loopback, agent.RTPLocalEndPoint.Port));

                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var reply = await peer.ReceiveAsync(cts.Token);
                var response = STUNMessage.ParseSTUNMessage(reply.Buffer, reply.Buffer.Length);
                Expect(response.Header.MessageType == STUNMessageTypesEnum.BindingSuccessResponse,
                    $"a check from a known candidate before its checklist entry got {response.Header.MessageType}, expected BindingSuccessResponse");
            }
            finally
            {
                agent.Close();
            }
        }

        private static void Expect(bool condition, string message) { if (!condition) throw new Exception(message); }
    }
}
