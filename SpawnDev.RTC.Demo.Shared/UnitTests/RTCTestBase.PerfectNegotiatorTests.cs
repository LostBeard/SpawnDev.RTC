using SpawnDev.RTC;
using SpawnDev.UnitTesting;

namespace SpawnDev.RTC.Demo.Shared.UnitTests
{
    /// <summary>
    /// Tests for <see cref="SpawnDev.RTC.PerfectNegotiator"/> - the W3C glare-free
    /// renegotiation helper. Covers construction + disposal + offer collision
    /// resolution. Full end-to-end renegotiation-on-live-connection is covered by
    /// the existing dedicated <c>Renegotiation_*</c> tests; these tests focus on the
    /// helper's state-machine contract in isolation.
    /// </summary>
    public abstract partial class RTCTestBase
    {
        [TestMethod]
        public async Task PerfectNegotiator_CanConstruct_Polite()
        {
            using var pc = RTCPeerConnectionFactory.Create();
            using var neg = new PerfectNegotiator(
                pc,
                polite: true,
                sendDescription: _ => Task.CompletedTask,
                sendCandidate: _ => Task.CompletedTask);

            if (!neg.Polite) throw new Exception("Polite flag should be true");
            if (neg.HasNegotiated) throw new Exception("HasNegotiated should start false");
            await Task.CompletedTask;
        }

        [TestMethod]
        public async Task PerfectNegotiator_CanConstruct_Impolite()
        {
            using var pc = RTCPeerConnectionFactory.Create();
            using var neg = new PerfectNegotiator(
                pc,
                polite: false,
                sendDescription: _ => Task.CompletedTask,
                sendCandidate: _ => Task.CompletedTask);

            if (neg.Polite) throw new Exception("Polite flag should be false");
            await Task.CompletedTask;
        }

        [TestMethod]
        public async Task PerfectNegotiator_Ctor_NullPc_Throws()
        {
            try
            {
                using var neg = new PerfectNegotiator(
                    null!, polite: true,
                    _ => Task.CompletedTask, _ => Task.CompletedTask);
                throw new Exception("Expected ArgumentNullException for null pc");
            }
            catch (ArgumentNullException) { /* expected */ }
            await Task.CompletedTask;
        }

        [TestMethod]
        public async Task PerfectNegotiator_Ctor_NullSendDescription_Throws()
        {
            using var pc = RTCPeerConnectionFactory.Create();
            try
            {
                using var neg = new PerfectNegotiator(
                    pc, polite: true,
                    sendDescription: null!,
                    sendCandidate: _ => Task.CompletedTask);
                throw new Exception("Expected ArgumentNullException for null sendDescription");
            }
            catch (ArgumentNullException) { /* expected */ }
            await Task.CompletedTask;
        }

        [TestMethod]
        public async Task PerfectNegotiator_Ctor_NullSendCandidate_Throws()
        {
            using var pc = RTCPeerConnectionFactory.Create();
            try
            {
                using var neg = new PerfectNegotiator(
                    pc, polite: true,
                    sendDescription: _ => Task.CompletedTask,
                    sendCandidate: null!);
                throw new Exception("Expected ArgumentNullException for null sendCandidate");
            }
            catch (ArgumentNullException) { /* expected */ }
            await Task.CompletedTask;
        }

        [TestMethod]
        public async Task PerfectNegotiator_DisposeIsIdempotent()
        {
            using var pc = RTCPeerConnectionFactory.Create();
            var neg = new PerfectNegotiator(
                pc, polite: true,
                _ => Task.CompletedTask, _ => Task.CompletedTask);
            neg.Dispose();
            neg.Dispose(); // must not throw
            await Task.CompletedTask;
        }

        [TestMethod]
        public async Task PerfectNegotiator_HandleRemoteDescription_Null_Throws()
        {
            using var pc = RTCPeerConnectionFactory.Create();
            using var neg = new PerfectNegotiator(
                pc, polite: true,
                _ => Task.CompletedTask, _ => Task.CompletedTask);

            try
            {
                await neg.HandleRemoteDescriptionAsync(null!);
                throw new Exception("Expected ArgumentNullException for null description");
            }
            catch (ArgumentNullException) { /* expected */ }
        }

        [TestMethod]
        public async Task PerfectNegotiator_HandleRemoteCandidate_Null_Throws()
        {
            using var pc = RTCPeerConnectionFactory.Create();
            using var neg = new PerfectNegotiator(
                pc, polite: true,
                _ => Task.CompletedTask, _ => Task.CompletedTask);

            try
            {
                await neg.HandleRemoteCandidateAsync(null!);
                throw new Exception("Expected ArgumentNullException for null candidate");
            }
            catch (ArgumentNullException) { /* expected */ }
        }

        /// <summary>
        /// A new connection that has sent nothing is in no collision: the impolite side takes the first offer too. On the desktop it ignored it up to 2.5.22,
        /// because a new connection said "closed" there and not "stable".
        /// </summary>
        [TestMethod]
        public async Task PerfectNegotiator_ImpoliteSide_AnswersTheFirstOffer()
        {
            using var caller = RTCPeerConnectionFactory.Create();
            using var callee = RTCPeerConnectionFactory.Create();
            RTCSessionDescriptionInit? sent = null;
            using var neg = new PerfectNegotiator(callee, polite: false, desc => { sent = desc; return Task.CompletedTask; }, _ => Task.CompletedTask);
            using var dc = caller.CreateDataChannel("first");
            var offer = await caller.CreateOffer();
            await caller.SetLocalDescription(offer);
            await neg.HandleRemoteDescriptionAsync(offer);
            if (sent?.Type != "answer") throw new Exception($"the first offer got {sent?.Type ?? "nothing"} back, state {callee.SignalingState}");
            await caller.SetRemoteDescription(sent);
            if (caller.SignalingState != "stable" || callee.SignalingState != "stable") throw new Exception($"after the answer: {caller.SignalingState} / {callee.SignalingState}");
        }

        /// <summary>The signaling state from the first to the last moment, and the short form of SetLocalDescription on a new connection (the desktop did nothing).</summary>
        [TestMethod]
        public async Task SignalingState_FromNewToClosed()
        {
            using var pc = RTCPeerConnectionFactory.Create();
            if (pc.SignalingState != "stable") throw new Exception($"new: {pc.SignalingState}");
            using var dc = pc.CreateDataChannel("state");
            await pc.SetLocalDescription();
            if (pc.SignalingState != "have-local-offer" || pc.LocalDescription?.Type != "offer") throw new Exception($"after SetLocalDescription(): {pc.SignalingState}, {pc.LocalDescription?.Type ?? "no description"}");
            pc.Close();
            if (pc.SignalingState != "closed") throw new Exception($"closed: {pc.SignalingState}");
        }

        [TestMethod]
        public async Task PerfectNegotiator_AutoSendsOfferOnNegotiationNeeded()
        {
            // Browser fires `onnegotiationneeded` reliably on `CreateDataChannel`; SipSorcery
            // does not (same reason `Event_NegotiationNeeded_FiresOnAddTrack` skips the
            // desktop branch in `FullCoverageTests.cs`). For desktop, use the existing
            // dedicated `Renegotiation_AddTrackAfterConnect_Desktop` test which exercises
            // the full offer/answer round-trip without depending on the auto-fire event.
            if (!OperatingSystem.IsBrowser()) return;

            // Creating a data channel on a fresh PC fires needsNegotiation, which the
            // helper should catch + call SetLocalDescription + ship the description via
            // the provided callback. We capture it in a TaskCompletionSource.
            using var pc = RTCPeerConnectionFactory.Create();
            var descReceived = new TaskCompletionSource<RTCSessionDescriptionInit>();

            using var neg = new PerfectNegotiator(
                pc, polite: true,
                sendDescription: desc => { descReceived.TrySetResult(desc); return Task.CompletedTask; },
                sendCandidate: _ => Task.CompletedTask);

            // Trigger negotiation by adding a data channel (both Browser and Desktop
            // fire needsNegotiation for this).
            using var dc = pc.CreateDataChannel("auto-neg-test");

            var done = await Task.WhenAny(descReceived.Task, Task.Delay(5000));
            if (done != descReceived.Task)
                throw new Exception("sendDescription never called within 5s of CreateDataChannel");

            var desc = await descReceived.Task;
            if (desc.Type != "offer")
                throw new Exception($"Expected offer type, got {desc.Type}");
            if (string.IsNullOrEmpty(desc.Sdp))
                throw new Exception("Offer SDP is empty");
            if (!neg.HasNegotiated)
                throw new Exception("HasNegotiated should be true after successful offer");
        }
    }
}
