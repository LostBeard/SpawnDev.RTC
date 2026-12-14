using System.Text.Json.Serialization;

namespace SpawnDev.RTC
{
    /// <summary>
    /// Configuration for creating an RTCPeerConnection.
    /// </summary>
    public class RTCPeerConnectionConfig
    {
        /// <summary>
        /// A shallow copy: every setting, with the same ICE server entries (replace <see cref="IceServers"/> on the copy to change
        /// them). For a per-connection variant of an app's config, e.g. with short-lived TURN credentials added, without touching the
        /// app's object. No reflection, so it works in trimmed browser builds.
        /// </summary>
        public RTCPeerConnectionConfig Clone() => (RTCPeerConnectionConfig)MemberwiseClone();

        /// <summary>
        /// A copy of this config with a TURN server added for the given tracker-issued credentials
        /// (<see cref="Signaling.TrackerSignalingClient.TurnCredentials"/>), or this config itself when there are none.
        /// The original is never changed, so one base config can serve every connection while the credentials refresh.
        /// </summary>
        public RTCPeerConnectionConfig WithTurn(Signaling.TrackerTurnCredentials? credentials)
        {
            if (credentials is not { Urls.Count: > 0 }) return this;
            var config = Clone();
            var turn = new RTCIceServerConfig { Urls = credentials.Urls.ToArray(), Username = credentials.Username, Credential = credentials.Credential };
            config.IceServers = (IceServers ?? Array.Empty<RTCIceServerConfig>()).Append(turn).ToArray();
            return config;
        }

        [JsonPropertyName("iceServers")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public RTCIceServerConfig[]? IceServers { get; set; }

        /// <summary>
        /// "balanced", "max-compat", or "max-bundle".
        /// </summary>
        [JsonPropertyName("bundlePolicy")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? BundlePolicy { get; set; }

        /// <summary>
        /// "all" or "relay". When "relay", only TURN candidates are used.
        /// </summary>
        [JsonPropertyName("iceTransportPolicy")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? IceTransportPolicy { get; set; }

        /// <summary>
        /// Number of ICE candidates to pre-gather.
        /// </summary>
        [JsonPropertyName("iceCandidatePoolSize")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public ushort? IceCandidatePoolSize { get; set; }

        /// <summary>
        /// Target peer identity for authentication.
        /// </summary>
        [JsonPropertyName("peerIdentity")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? PeerIdentity { get; set; }

        /// <summary>
        /// "negotiate" or "require".
        /// </summary>
        [JsonPropertyName("rtcpMuxPolicy")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? RtcpMuxPolicy { get; set; }

        /// <summary>
        /// Desktop (SipSorcery) only: present an RSA-2048 DTLS certificate instead of the default ECDSA,
        /// which switches the offered cipher suites to <c>TLS_ECDHE_RSA_*</c>. Required to complete the
        /// DTLS handshake with a peer whose DTLS stack is an RSA server (e.g. the Reachy Mini's GStreamer
        /// webrtcsink, which answers <c>handshake_failure(40)</c> to an ECDSA-only offer). The browser
        /// ignores this - the native WebRTC stack negotiates RSA suites without help. Not serialized
        /// (never crosses to JS).
        /// </summary>
        [JsonIgnore]
        public bool X_UseRsaForDtlsCertificate { get; set; }

        /// <summary>
        /// Desktop only: chunks the SCTP sender may send per burst (0 = the RFC default, 4). Data channel throughput is capped at about <c>MaxBurst * 1300 B / RTT</c>, so the default moves
        /// only ~170 KB/s on a LAN with a 30 ms round trip (measured uploading audio to a Reachy Mini). 32 to 64 suits a peer on the same LAN; leave it for the public internet.
        /// The browser ignores it (its native stack tunes itself). Not serialized.
        /// </summary>
        [JsonIgnore]
        public int X_SctpMaxBurst { get; set; }

        /// <summary>Desktop only: milliseconds the SCTP sender waits between bursts when no acknowledgement wakes it (0 = the default, 50). See <see cref="X_SctpMaxBurst"/>.</summary>
        [JsonIgnore]
        public int X_SctpBurstPeriodMilliseconds { get; set; }
    }

    /// <summary>
    /// ICE server configuration (STUN/TURN).
    /// </summary>
    public class RTCIceServerConfig
    {
        /// <summary>
        /// URLs for this ICE server. Supports single or multiple URLs.
        /// </summary>
        [JsonPropertyName("urls")]
        public string[] Urls { get; set; } = System.Array.Empty<string>();

        [JsonPropertyName("username")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Username { get; set; }

        [JsonPropertyName("credential")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Credential { get; set; }

        /// <summary>
        /// Convenience constructor for a single URL.
        /// </summary>
        public RTCIceServerConfig() { }

        /// <summary>
        /// Convenience: create from a single URL string.
        /// </summary>
        public RTCIceServerConfig(string url) { Urls = new[] { url }; }

        /// <summary>
        /// Convenience: create from multiple URLs.
        /// </summary>
        public RTCIceServerConfig(string[] urls) { Urls = urls; }
    }

    /// <summary>
    /// SDP session description (offer/answer).
    /// </summary>
    public class RTCSessionDescriptionInit
    {
        [JsonPropertyName("type")]
        public string Type { get; set; } = "";

        [JsonPropertyName("sdp")]
        public string Sdp { get; set; } = "";
    }

    /// <summary>
    /// ICE candidate information for signaling exchange.
    /// </summary>
    public class RTCIceCandidateInit
    {
        [JsonPropertyName("candidate")]
        public string Candidate { get; set; } = "";

        [JsonPropertyName("sdpMid")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? SdpMid { get; set; }

        [JsonPropertyName("sdpMLineIndex")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? SdpMLineIndex { get; set; }

        [JsonPropertyName("usernameFragment")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? UsernameFragment { get; set; }
    }

    /// <summary>
    /// Options for creating a data channel.
    /// </summary>
    public class RTCDataChannelConfig
    {
        [JsonPropertyName("ordered")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? Ordered { get; set; }

        [JsonPropertyName("maxPacketLifeTime")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public ushort? MaxPacketLifeTime { get; set; }

        [JsonPropertyName("maxRetransmits")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public ushort? MaxRetransmits { get; set; }

        [JsonPropertyName("protocol")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Protocol { get; set; }

        [JsonPropertyName("negotiated")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? Negotiated { get; set; }

        [JsonPropertyName("id")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public ushort? Id { get; set; }
    }
}
