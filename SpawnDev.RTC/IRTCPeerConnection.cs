namespace SpawnDev.RTC
{
    /// <summary>
    /// Cross-platform peer connection interface.
    /// Mirrors the W3C RTCPeerConnection specification.
    /// Browser: wraps native RTCPeerConnection via SpawnDev.SpawnJS.
    /// Desktop: wraps SipSorcery RTCPeerConnection.
    /// </summary>
    public interface IRTCPeerConnection : IDisposable
    {
        // --- Connection state ---
        string ConnectionState { get; }
        string IceConnectionState { get; }
        string IceGatheringState { get; }
        string SignalingState { get; }
        bool? CanTrickleIceCandidates { get; }

        // --- SDP descriptions ---
        RTCSessionDescriptionInit? LocalDescription { get; }
        RTCSessionDescriptionInit? RemoteDescription { get; }
        RTCSessionDescriptionInit? CurrentLocalDescription { get; }
        RTCSessionDescriptionInit? CurrentRemoteDescription { get; }
        RTCSessionDescriptionInit? PendingLocalDescription { get; }
        RTCSessionDescriptionInit? PendingRemoteDescription { get; }

        // --- Data channels ---
        IRTCDataChannel CreateDataChannel(string label, RTCDataChannelConfig? options = null);

        // --- SDP negotiation ---
        Task<RTCSessionDescriptionInit> CreateOffer();
        Task<RTCSessionDescriptionInit> CreateOffer(RTCOfferOptions options);
        Task<RTCSessionDescriptionInit> CreateAnswer();
        Task<RTCSessionDescriptionInit> CreateAnswer(RTCAnswerOptions options);
        Task SetLocalDescription(RTCSessionDescriptionInit description);
        Task SetLocalDescription();
        Task SetRemoteDescription(RTCSessionDescriptionInit description);

        // --- ICE ---
        Task AddIceCandidate(RTCIceCandidateInit candidate);
        void RestartIce();

        // --- Media tracks ---
        IRTCRtpSender AddTrack(IRTCMediaStreamTrack track, params IRTCMediaStream[] streams);
        void RemoveTrack(IRTCRtpSender sender);
        IRTCRtpSender[] GetSenders();
        IRTCRtpReceiver[] GetReceivers();

        // --- Transceivers ---
        IRTCRtpTransceiver[] GetTransceivers();
        IRTCRtpTransceiver AddTransceiver(string kind);
        IRTCRtpTransceiver AddTransceiver(IRTCMediaStreamTrack track);

        /// <summary>
        /// Create a transceiver with initial direction + simulcast encodings.
        /// Per W3C WebRTC / RFC 8853, simulcast RIDs must be set at transceiver
        /// creation - they cannot be changed later via
        /// <see cref="IRTCRtpSender.SetParameters(RTCRtpSendParameters)"/>.
        /// <para>
        /// Desktop note: SipSorcery has no real simulcast support, so
        /// <see cref="RTCRtpTransceiverInit.SendEncodings"/> is accepted but ignored
        /// on the desktop path (single-encoding behavior). The browser implements
        /// real simulcast and the SDP offer reflects the configured layers.
        /// </para>
        /// </summary>
        IRTCRtpTransceiver AddTransceiver(string kind, RTCRtpTransceiverInit init);

        /// <summary>
        /// Create a transceiver bound to an existing track with initial direction +
        /// simulcast encodings. See <see cref="AddTransceiver(string, RTCRtpTransceiverInit)"/>
        /// for semantics.
        /// </summary>
        IRTCRtpTransceiver AddTransceiver(IRTCMediaStreamTrack track, RTCRtpTransceiverInit init);

        // --- Statistics ---
        Task<IRTCStatsReport> GetStats();

        // --- Security ---
        /// <summary>
        /// The local and remote DTLS certificate fingerprints that the DTLS layer verified for this
        /// connection, or null while the DTLS handshake has not completed. The remote value comes from
        /// the certificate the peer actually presented, never from the SDP, and neither value changes
        /// for the life of the connection (renegotiation does not touch them).
        /// Desktop: captured by the SipSorcery fork when its handshake check passes. Browser: read from
        /// the DTLS transport's certificate stats, then kept.
        /// </summary>
        Task<RTCDtlsFingerprints?> GetDtlsFingerprintsAsync();

        /// <summary>
        /// The route the connection's data actually takes: the ICE candidate pair in use, or null while none is selected
        /// (still connecting, or failed). <see cref="RTCSelectedRoute.IsRelayed"/> says whether it goes through a TURN
        /// server. Desktop: the SipSorcery fork's nominated pair. Browser: the transport's selected candidate pair stats.
        /// </summary>
        Task<RTCSelectedRoute?> GetSelectedRouteAsync();

        // --- Lifecycle ---
        void Close();

        // --- Events ---

        /// <summary>
        /// Fired when a new ICE candidate is available for signaling.
        /// </summary>
        event Action<RTCIceCandidateInit>? OnIceCandidate;

        /// <summary>
        /// Fired when an ICE candidate error occurs.
        /// </summary>
        event Action<RTCIceCandidateError>? OnIceCandidateError;

        /// <summary>
        /// Fired when a remote peer creates a data channel.
        /// </summary>
        event Action<IRTCDataChannel>? OnDataChannel;

        /// <summary>
        /// Fired when the remote peer adds a media track.
        /// </summary>
        event Action<RTCTrackEventInit>? OnTrack;

        /// <summary>
        /// Fired when the connection state changes.
        /// </summary>
        event Action<string>? OnConnectionStateChange;

        /// <summary>
        /// Fired when the signaling state changes.
        /// </summary>
        event Action<string>? OnSignalingStateChange;

        /// <summary>
        /// Fired when the ICE connection state changes.
        /// </summary>
        event Action<string>? OnIceConnectionStateChange;

        /// <summary>
        /// Fired when the ICE gathering state changes.
        /// </summary>
        event Action<string>? OnIceGatheringStateChange;

        /// <summary>
        /// Fired when renegotiation is needed.
        /// </summary>
        event Action? OnNegotiationNeeded;
    }

    /// <summary>
    /// Event data for the OnTrack event.
    /// </summary>
    public class RTCTrackEventInit
    {
        public IRTCRtpReceiver Receiver { get; set; } = default!;
        public IRTCMediaStreamTrack Track { get; set; } = default!;
        public IRTCMediaStream[] Streams { get; set; } = System.Array.Empty<IRTCMediaStream>();
        public IRTCRtpTransceiver? Transceiver { get; set; }
    }

    /// <summary>
    /// ICE candidate error information.
    /// </summary>
    public class RTCIceCandidateError
    {
        public string? Address { get; set; }
        public uint? Port { get; set; }
        public uint ErrorCode { get; set; }
        public string ErrorText { get; set; } = "";
        public string Url { get; set; } = "";
    }

    /// <summary>
    /// Options for CreateOffer.
    /// </summary>
    public class RTCOfferOptions
    {
        public bool? IceRestart { get; set; }

        /// <summary>
        /// Desktop (SipSorcery) only: wait for ICE gathering to complete before returning,
        /// embedding all gathered candidates (host + srflx from STUN) into the offer SDP.
        /// Required for non-trickle signaling (tracker relays one offer, one answer).
        /// Browser ignores this — the native stack already handles non-trickle via the
        /// <c>icecandidate</c> event with a null candidate.
        /// </summary>
        public bool WaitForIceGatheringToComplete { get; set; }
    }

    /// <summary>
    /// Options for CreateAnswer.
    /// </summary>
    public class RTCAnswerOptions
    {
        /// <summary>
        /// Desktop (SipSorcery) only: wait for ICE gathering to complete before returning,
        /// embedding all gathered candidates into the answer SDP. Required for non-trickle
        /// signaling. SipSorcery's native createAnswer lacks this flag; SpawnDev.RTC
        /// implements the wait externally before reading the SDP.
        /// </summary>
        public bool WaitForIceGatheringToComplete { get; set; }
    }

    /// <summary>
    /// Cross-platform RTP sender - controls sending a media track.
    /// </summary>
    public interface IRTCRtpSender
    {
        IRTCMediaStreamTrack? Track { get; }
        IRTCDTMFSender? DTMF { get; }
        Task ReplaceTrack(IRTCMediaStreamTrack? track);
        void SetStreams(params IRTCMediaStream[] streams);
        Task<IRTCStatsReport> GetStats();

        /// <summary>
        /// Returns the current send parameters: per-encoding simulcast layers,
        /// negotiated codec info, and the transactionId that must be round-tripped
        /// on subsequent <see cref="SetParameters"/> calls.
        /// </summary>
        RTCRtpSendParameters GetParameters();

        /// <summary>
        /// Apply changes to the sender parameters (most commonly the encodings
        /// array for simulcast layer control). Call <see cref="GetParameters"/>
        /// first, modify what you want, pass the whole object back — untouched
        /// fields must round-trip verbatim. The <see cref="RTCRtpSendParameters.TransactionId"/>
        /// prevents concurrent get/set races; the platform rejects the call if
        /// it doesn't match the most recent getParameters result.
        /// </summary>
        Task SetParameters(RTCRtpSendParameters parameters);
    }

    /// <summary>
    /// Cross-platform RTP receiver - receives a media track from the remote peer.
    /// </summary>
    public interface IRTCRtpReceiver
    {
        IRTCMediaStreamTrack Track { get; }
    }
}
