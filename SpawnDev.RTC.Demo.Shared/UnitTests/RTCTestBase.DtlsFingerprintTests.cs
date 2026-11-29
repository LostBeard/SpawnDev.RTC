using System.Text.RegularExpressions;
using SpawnDev.RTC;
using SpawnDev.UnitTesting;

namespace SpawnDev.RTC.Demo.Shared.UnitTests
{
    /// <summary>
    /// IRTCPeerConnection.GetDtlsFingerprintsAsync: the DTLS fingerprints the DTLS layer verified.
    /// SpawnDev.Swarm binds its handshake to these values, so these tests prove three things on each
    /// platform: the values are the real ones (crossed between the two peers, and equal to what each
    /// side put in its SDP), a tampered SDP fingerprint makes the connection fail, and a renegotiation
    /// carrying a different fingerprint does not change what is reported.
    /// </summary>
    public abstract partial class RTCTestBase
    {
        private static readonly Regex SdpFingerprintLine = new(@"a=fingerprint:(\S+) ([0-9A-Fa-f:]+)", RegexOptions.Compiled);

        private static RTCPeerConnectionConfig FingerprintTestConfig() => new()
        {
            IceServers = new[] { new RTCIceServerConfig { Urls = new[] { "stun:stun.l.google.com:19302" } } }
        };

        /// <summary>Flips the first hex digit of every a=fingerprint value, keeping the SDP valid.</summary>
        private static string TamperSdpFingerprint(string sdp)
        {
            var tampered = SdpFingerprintLine.Replace(sdp, m =>
            {
                var value = m.Groups[2].Value;
                var first = value[0];
                var flipped = first == '0' ? '1' : '0';
                return $"a=fingerprint:{m.Groups[1].Value} {flipped}{value[1..]}";
            });
            if (tampered == sdp) throw new Exception("SDP has no a=fingerprint line to tamper with");
            return tampered;
        }

        private static RTCCertificateFingerprint SdpFingerprint(string sdp)
        {
            var m = SdpFingerprintLine.Match(sdp);
            if (!m.Success) throw new Exception("SDP has no a=fingerprint line");
            return RTCCertificateFingerprint.FromSdpForm(m.Groups[1].Value, m.Groups[2].Value);
        }

        /// <summary>
        /// Connects pc1 (offerer) to pc2 and waits for both data channels to open, or for the timeout.
        /// <paramref name="mutateAnswer"/> rewrites pc2's answer before pc1 applies it.
        /// Returns pc1's channel, or null when the channels did not open in time.
        /// </summary>
        private static async Task<(IRTCDataChannel dc1, string offerSdp, string answerSdp, bool opened)> ConnectForFingerprintTest(
            IRTCPeerConnection pc1, IRTCPeerConnection pc2, Func<string, string>? mutateAnswer, int timeoutMs)
        {
            pc1.OnIceCandidate += c => _ = pc2.AddIceCandidate(c);
            pc2.OnIceCandidate += c => _ = pc1.AddIceCandidate(c);
            var dc2Open = new TaskCompletionSource<bool>();
            pc2.OnDataChannel += ch =>
            {
                if (ch.ReadyState == "open") dc2Open.TrySetResult(true);
                else ch.OnOpen += () => dc2Open.TrySetResult(true);
            };
            var dc1 = pc1.CreateDataChannel("fp");
            var dc1Open = new TaskCompletionSource<bool>();
            dc1.OnOpen += () => dc1Open.TrySetResult(true);

            var offer = await pc1.CreateOffer();
            await pc1.SetLocalDescription(offer);
            await pc2.SetRemoteDescription(offer);
            var answer = await pc2.CreateAnswer();
            await pc2.SetLocalDescription(answer);
            var applied = mutateAnswer == null ? answer : new RTCSessionDescriptionInit { Type = answer.Type, Sdp = mutateAnswer(answer.Sdp!) };
            await pc1.SetRemoteDescription(applied);

            if (dc1.ReadyState == "open") dc1Open.TrySetResult(true);
            var both = Task.WhenAll(dc1Open.Task, dc2Open.Task);
            var opened = await Task.WhenAny(both, Task.Delay(timeoutMs)) == both;
            return (dc1, offer.Sdp!, answer.Sdp!, opened);
        }

        /// <summary>Before any connection there is nothing verified, so the API returns null.</summary>
        [TestMethod]
        public async Task DtlsFingerprints_NullBeforeHandshake()
        {
            using var pc = RTCPeerConnectionFactory.Create(FingerprintTestConfig());
            using var dc = pc.CreateDataChannel("fp");
            var offer = await pc.CreateOffer();
            await pc.SetLocalDescription(offer);
            var fps = await pc.GetDtlsFingerprintsAsync();
            if (fps != null) throw new Exception($"Expected null before the DTLS handshake, got {fps}");
        }

        /// <summary>
        /// A real connection: each side's Local equals the other side's Remote, each value matches the
        /// fingerprint that side announced in its SDP, and the form is canonical (lower-case algorithm,
        /// lower-case hex, no colons).
        /// </summary>
        [TestMethod]
        public async Task DtlsFingerprints_CrossedAndMatchSdp()
        {
            using var pc1 = RTCPeerConnectionFactory.Create(FingerprintTestConfig());
            using var pc2 = RTCPeerConnectionFactory.Create(FingerprintTestConfig());
            var (dc1, offerSdp, answerSdp, opened) = await ConnectForFingerprintTest(pc1, pc2, null, 15000);
            using var _dc1 = dc1;
            if (!opened) throw new Exception("Data channels did not open");

            var f1 = await pc1.GetDtlsFingerprintsAsync() ?? throw new Exception("pc1 reported no fingerprints after connecting");
            var f2 = await pc2.GetDtlsFingerprintsAsync() ?? throw new Exception("pc2 reported no fingerprints after connecting");

            if (f1.Local != f2.Remote) throw new Exception($"pc1.Local {f1.Local} != pc2.Remote {f2.Remote}");
            if (f1.Remote != f2.Local) throw new Exception($"pc1.Remote {f1.Remote} != pc2.Local {f2.Local}");
            if (f1.Local == f1.Remote) throw new Exception("Local and remote fingerprints are identical; the two peers should hold different certificates");

            var offerFp = SdpFingerprint(offerSdp);
            var answerFp = SdpFingerprint(answerSdp);
            if (f1.Local != offerFp) throw new Exception($"pc1.Local {f1.Local} != pc1's SDP fingerprint {offerFp}");
            if (f1.Remote != answerFp) throw new Exception($"pc1.Remote {f1.Remote} != pc2's SDP fingerprint {answerFp}");

            foreach (var fp in new[] { f1.Local, f1.Remote })
            {
                if (fp.Algorithm != fp.Algorithm.ToLowerInvariant()) throw new Exception($"Algorithm not lower case: {fp.Algorithm}");
                if (fp.Hex.Contains(':') || fp.Hex != fp.Hex.ToLowerInvariant()) throw new Exception($"Hex not canonical: {fp.Hex}");
                if (fp.Algorithm == "sha-256" && fp.Hex.Length != 64) throw new Exception($"sha-256 digest should be 64 hex chars, got {fp.Hex.Length}");
            }
        }

        /// <summary>
        /// The offerer applies an answer whose a=fingerprint was altered. The DTLS layer must reject the
        /// certificate the answerer really presents, so the channel never opens and the offerer never
        /// reports verified fingerprints.
        /// </summary>
        [TestMethod]
        public async Task DtlsFingerprints_TamperedSdpFingerprint_ConnectionFails()
        {
            using var pc1 = RTCPeerConnectionFactory.Create(FingerprintTestConfig());
            using var pc2 = RTCPeerConnectionFactory.Create(FingerprintTestConfig());
            var (dc1, _, _, opened) = await ConnectForFingerprintTest(pc1, pc2, TamperSdpFingerprint, 15000);
            using var _dc1 = dc1;
            if (opened) throw new Exception("Data channels opened despite a tampered DTLS fingerprint");
            var f1 = await pc1.GetDtlsFingerprintsAsync();
            if (f1 != null) throw new Exception($"pc1 reported verified fingerprints {f1} although the presented certificate did not match");
            var state = pc1.ConnectionState.ToLowerInvariant();
            if (state == "connected") throw new Exception("pc1 reports 'connected' despite a tampered DTLS fingerprint");
        }

        /// <summary>
        /// After connecting, a renegotiation applies an answer carrying a different fingerprint. The
        /// reported fingerprints must not change. On desktop this also proves the fork's live
        /// RemotePeerDtlsFingerprint really was overwritten, so the API is not passing by accident.
        /// A browser may refuse the renegotiation outright; then nothing changed either.
        /// </summary>
        [TestMethod]
        public async Task DtlsFingerprints_RenegotiationDoesNotChangeReported()
        {
            using var pc1 = RTCPeerConnectionFactory.Create(FingerprintTestConfig());
            using var pc2 = RTCPeerConnectionFactory.Create(FingerprintTestConfig());
            var (dc1, _, _, opened) = await ConnectForFingerprintTest(pc1, pc2, null, 15000);
            using var _dc1 = dc1;
            if (!opened) throw new Exception("Data channels did not open");
            var before = await pc1.GetDtlsFingerprintsAsync() ?? throw new Exception("No fingerprints after connecting");

            var offer2 = await pc1.CreateOffer();
            await pc1.SetLocalDescription(offer2);
            await pc2.SetRemoteDescription(offer2);
            var answer2 = await pc2.CreateAnswer();
            await pc2.SetLocalDescription(answer2);
            var tampered = new RTCSessionDescriptionInit { Type = answer2.Type, Sdp = TamperSdpFingerprint(answer2.Sdp!) };
            var applied = true;
            try { await pc1.SetRemoteDescription(tampered); }
            catch { applied = false; }

            if (applied && pc1 is SpawnDev.RTC.Desktop.DesktopRTCPeerConnection desktop)
            {
                var live = desktop.NativeConnection.RemotePeerDtlsFingerprint;
                var liveFp = RTCCertificateFingerprint.FromSdpForm(live.algorithm, live.value);
                if (liveFp == before.Remote)
                    throw new Exception("The renegotiation did not overwrite the fork's RemotePeerDtlsFingerprint, so this test proves nothing");
            }

            var after = await pc1.GetDtlsFingerprintsAsync() ?? throw new Exception("Fingerprints disappeared after renegotiation");
            if (after != before) throw new Exception($"Reported fingerprints changed on renegotiation: before {before}, after {after}");
        }
    }
}
