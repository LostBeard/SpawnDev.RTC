using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;
using SpawnDev.MultiMedia;

namespace SpawnDev.RTC.Desktop
{
    /// <summary>
    /// Desktop implementation of IRTCPeerConnection.
    /// Wraps SipSorcery's RTCPeerConnection.
    /// </summary>
    public class DesktopRTCPeerConnection : IRTCPeerConnection
    {
        private readonly List<MultiMediaAudioSource> _audioSources = new();
        private readonly List<MultiMediaVideoSource> _videoSources = new();

        /// <summary>
        /// MultiMedia audio sources attached to this peer connection via <see cref="AddTrack(IAudioTrack)"/>.
        /// Each one bridges a single <see cref="IAudioTrack"/> into SipSorcery's RTP audio encoder
        /// path. Exposed for diagnostics (encoded-frame counters) and for consumer code that needs
        /// to pause/resume an individual source without stopping the whole peer connection.
        /// </summary>
        public IReadOnlyList<MultiMediaAudioSource> AudioSources => _audioSources;

        /// <summary>
        /// MultiMedia video sources attached via <see cref="AddTrack(IVideoTrack)"/>. Each one
        /// bridges a single <see cref="IVideoTrack"/> into the Phase 4b H.264 encoder + RTP
        /// sender. Exposed for diagnostics (EncodedFrameCount / EncodedByteCount) and for
        /// bitrate overrides.
        /// </summary>
        public IReadOnlyList<MultiMediaVideoSource> VideoSources => _videoSources;


        /// <summary>
        /// Direct access to the underlying SipSorcery RTCPeerConnection.
        /// Use this for advanced SipSorcery features not exposed through the abstraction.
        /// </summary>
        public RTCPeerConnection NativeConnection { get; }

        private bool _disposed;

        public string ConnectionState => NativeConnection.connectionState.ToString();
        public string IceConnectionState => NativeConnection.iceConnectionState.ToString();
        public string IceGatheringState => NativeConnection.iceGatheringState.ToString();
        public string SignalingState => StandardSignalingState(NativeConnection);

        // SIPSorcery starts at "closed", keeps the last state when the connection is closed, and writes "have_local_offer".
        internal static string StandardSignalingState(RTCPeerConnection pc)
            => pc.IsClosed || pc.connectionState == RTCPeerConnectionState.closed ? "closed"
             : pc.signalingState == RTCSignalingState.closed ? "stable"
             : pc.signalingState.ToString().Replace('_', '-');

        public RTCSessionDescriptionInit? LocalDescription
        {
            get
            {
                var desc = NativeConnection.localDescription;
                if (desc == null) return null;
                return new RTCSessionDescriptionInit { Type = desc.type.ToString(), Sdp = WithGatheredCandidates(desc.sdp?.ToString() ?? "") };
            }
        }

        // Candidates this connection gathered (onicecandidate), so LocalDescription includes them as a browser's does.
        private readonly List<RTCIceCandidate> _gathered = new();

        /// <summary>
        /// SIPSorcery's local SDP is the one built at CreateOffer/CreateAnswer: candidates gathered afterwards (server-reflexive,
        /// TURN relay) only reach the app as onicecandidate events. A browser's localDescription includes every candidate
        /// gathered so far, and non-trickle signaling (a WebTorrent tracker, which carries one full SDP) depends on it: without
        /// this a desktop peer never advertised its TURN relay candidates through a tracker. Adds each gathered candidate not
        /// already present (same protocol, address, port and type) to its media section.
        /// </summary>
        private string WithGatheredCandidates(string sdp)
        {
            RTCIceCandidate[] gathered;
            lock (_gathered) gathered = _gathered.ToArray();
            if (gathered.Length == 0 || sdp.Length == 0) return sdp;
            static string Key(string protocol, string address, string port, string type) =>
                $"{protocol.ToLowerInvariant()}|{address.ToLowerInvariant()}|{port}|{type.ToLowerInvariant()}";
            var lines = sdp.Split(new[] { "\r\n" }, StringSplitOptions.None).ToList();
            var present = new HashSet<string>();
            foreach (var line in lines)
            {
                if (!line.StartsWith("a=candidate:", StringComparison.Ordinal)) continue;
                var t = line.Substring("a=candidate:".Length).Split(' ');
                if (t.Length >= 8) present.Add(Key(t[2], t[4], t[5], t[7]));
            }
            var mLines = lines.Select((l, i) => (l, i)).Where(x => x.l.StartsWith("m=", StringComparison.Ordinal)).Select(x => x.i).ToList();
            if (mLines.Count == 0) return sdp;
            var added = 0;
            foreach (var c in gathered)
            {
                var text = c.ToString();
                if (text.StartsWith("candidate:", StringComparison.Ordinal)) text = text.Substring("candidate:".Length);
                if (!present.Add(Key(c.protocol.ToString(), c.address ?? "", c.port.ToString(), c.type.ToString()))) continue;
                // The end of the candidate's media section (BUNDLE puts every candidate in the first one).
                var section = Math.Min(c.sdpMLineIndex, mLines.Count - 1);
                var end = section + 1 < mLines.Count ? mLines[section + 1] : lines.Count;
                while (end > mLines[section] + 1 && lines[end - 1].Length == 0) end--;
                lines.Insert(end, "a=candidate:" + text);
                for (int k = section + 1; k < mLines.Count; k++) mLines[k]++;
                added++;
            }
            return added == 0 ? sdp : string.Join("\r\n", lines);
        }

        public RTCSessionDescriptionInit? RemoteDescription
        {
            get
            {
                var desc = NativeConnection.remoteDescription;
                if (desc == null) return null;
                return new RTCSessionDescriptionInit { Type = desc.type.ToString(), Sdp = desc.sdp?.ToString() ?? "" };
            }
        }

        public bool? CanTrickleIceCandidates => true;
        public RTCSessionDescriptionInit? CurrentLocalDescription => LocalDescription;
        public RTCSessionDescriptionInit? CurrentRemoteDescription => RemoteDescription;
        public RTCSessionDescriptionInit? PendingLocalDescription => null;
        public RTCSessionDescriptionInit? PendingRemoteDescription => null;

        public event Action<RTCIceCandidateInit>? OnIceCandidate;
        public event Action<RTCIceCandidateError>? OnIceCandidateError;
        public event Action<IRTCDataChannel>? OnDataChannel;
        public event Action<RTCTrackEventInit>? OnTrack;
        public event Action<string>? OnConnectionStateChange;
        public event Action<string>? OnSignalingStateChange;
        public event Action<string>? OnIceConnectionStateChange;
        public event Action<string>? OnIceGatheringStateChange;
        public event Action? OnNegotiationNeeded;

        public DesktopRTCPeerConnection(RTCPeerConnectionConfig? config = null)
        {
            var sipConfig = new RTCConfiguration();
            if (config != null)
            {
                if (config.IceServers != null)
                {
                    sipConfig.iceServers = new List<RTCIceServer>();
                    foreach (var server in config.IceServers)
                    {
                        // SipSorcery takes a single URL string per entry
                        // Expand multiple URLs into separate entries
                        foreach (var url in server.Urls)
                        {
                            sipConfig.iceServers.Add(new RTCIceServer
                            {
                                urls = url,
                                username = server.Username,
                                credential = server.Credential,
                            });
                        }
                    }
                }
                // Map additional config properties
                if (config.IceTransportPolicy == "relay")
                    sipConfig.iceTransportPolicy = RTCIceTransportPolicy.relay;
                if (config.BundlePolicy == "max-bundle")
                    sipConfig.bundlePolicy = RTCBundlePolicy.max_bundle;
                else if (config.BundlePolicy == "max-compat")
                    sipConfig.bundlePolicy = RTCBundlePolicy.max_compat;
                // RSA DTLS certificate (for RSA-server peers like the Reachy Mini's GStreamer webrtcsink).
                sipConfig.X_UseRsaForDtlsCertificate = config.X_UseRsaForDtlsCertificate;
                sipConfig.X_SctpMaxBurst = config.X_SctpMaxBurst;
                sipConfig.X_SctpBurstPeriodMilliseconds = config.X_SctpBurstPeriodMilliseconds;
            }
            NativeConnection = new RTCPeerConnection(sipConfig);
            NativeConnection.onicecandidate += HandleIceCandidate;
            NativeConnection.onicecandidateerror += HandleIceCandidateError;
            NativeConnection.ondatachannel += HandleDataChannel;
            NativeConnection.onconnectionstatechange += HandleConnectionStateChange;
            NativeConnection.onnegotiationneeded += HandleNegotiationNeeded;
            NativeConnection.onsignalingstatechange += HandleSignalingStateChange;
            NativeConnection.oniceconnectionstatechange += HandleIceConnectionStateChange;
            NativeConnection.onicegatheringstatechange += HandleIceGatheringStateChange;
            NativeConnection.OnRemoteDescriptionChanged += HandleRemoteDescriptionChanged;
        }

        public IRTCDataChannel CreateDataChannel(string label, RTCDataChannelConfig? options = null)
        {
            SIPSorcery.Net.RTCDataChannelInit? sipInit = null;
            if (options != null)
            {
                sipInit = new SIPSorcery.Net.RTCDataChannelInit
                {
                    ordered = options.Ordered,
                    maxPacketLifeTime = options.MaxPacketLifeTime,
                    maxRetransmits = options.MaxRetransmits,
                    protocol = options.Protocol,
                    negotiated = options.Negotiated,
                    id = options.Id,
                };
            }
            // createDataChannel is async in SipSorcery but we need sync creation
            // for the interface. The channel is returned immediately in pending state
            // when the connection isn't established yet.
            var task = NativeConnection.createDataChannel(label, sipInit);
            // If the connection is not yet established, the task completes synchronously
            // with a pending channel. If connected, it waits for DCEP ACK.
            var channel = task.GetAwaiter().GetResult();
            return new DesktopRTCDataChannel(channel);
        }

        public Task<RTCSessionDescriptionInit> CreateOffer()
        {
            return CreateOffer(new RTCOfferOptions());
        }

        public Task<RTCSessionDescriptionInit> CreateAnswer()
        {
            return CreateAnswer(new RTCAnswerOptions());
        }

        public async Task SetLocalDescription(RTCSessionDescriptionInit description)
        {
            var sdpType = Enum.Parse<RTCSdpType>(description.Type, true);
            var init = new SIPSorcery.Net.RTCSessionDescriptionInit { type = sdpType, sdp = description.Sdp };
            await NativeConnection.setLocalDescription(init);
        }

        public Task SetRemoteDescription(RTCSessionDescriptionInit description)
        {
            var sdpType = Enum.Parse<RTCSdpType>(description.Type, true);
            var init = new SIPSorcery.Net.RTCSessionDescriptionInit { type = sdpType, sdp = description.Sdp };
            var result = NativeConnection.setRemoteDescription(init);
            if (result != SetDescriptionResultEnum.OK)
            {
                throw new InvalidOperationException($"setRemoteDescription failed: {result}");
            }
            return Task.CompletedTask;
        }

        public Task AddIceCandidate(RTCIceCandidateInit candidate)
        {
            if (string.IsNullOrEmpty(candidate.Candidate)) return Task.CompletedTask;   // "there will be no more" (Firefox sends it)
            var sipCandidate = new SIPSorcery.Net.RTCIceCandidateInit
            {
                candidate = candidate.Candidate,
                sdpMid = candidate.SdpMid,
                sdpMLineIndex = (ushort)(candidate.SdpMLineIndex ?? 0),
                usernameFragment = candidate.UsernameFragment,
            };
            NativeConnection.addIceCandidate(sipCandidate);
            return Task.CompletedTask;
        }

        // createOffer and createAnswer block until the local addresses are known. Several connections made at once would each hold a pool thread meanwhile.
        private async Task AddressesAsync()
        {
            try { await NativeConnection.IceGatheringStarted.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false); }
            catch { } // createOffer and createAnswer report it as they always did
        }

        public async Task<RTCSessionDescriptionInit> CreateOffer(RTCOfferOptions options)
        {
            await AddressesAsync().ConfigureAwait(false);
            var sipOptions = new SIPSorcery.Net.RTCOfferOptions
            {
                X_WaitForIceGatheringToComplete = options.WaitForIceGatheringToComplete,
            };
            // SipSorcery createOffer is synchronous. When X_WaitForIceGatheringToComplete is set,
            // it blocks internally until _iceCompletedGatheringTask fires (STUN binding done),
            // then embeds all gathered candidates (host + srflx) into the returned SDP.
            var offer = NativeConnection.createOffer(sipOptions);
            return new RTCSessionDescriptionInit
            {
                Type = offer.type.ToString(),
                Sdp = offer.sdp,
            };
        }

        public async Task<RTCSessionDescriptionInit> CreateAnswer(RTCAnswerOptions options)
        {
            await AddressesAsync().ConfigureAwait(false);
            var sipOptions = new SIPSorcery.Net.RTCAnswerOptions
            {
                X_WaitForIceGatheringToComplete = options.WaitForIceGatheringToComplete,
            };
            var answer = NativeConnection.createAnswer(sipOptions);
            return new RTCSessionDescriptionInit
            {
                Type = answer.type.ToString(),
                Sdp = answer.sdp,
            };
        }

        public async Task SetLocalDescription()
        {
            // Implicit: create offer or answer based on signaling state
            var state = SignalingState;
            if (state == "stable" || state == "have-local-offer")
            {
                var offer = await CreateOffer();
                await SetLocalDescription(offer);
            }
            else if (state == "have-remote-offer")
            {
                var answer = await CreateAnswer();
                await SetLocalDescription(answer);
            }
        }

        public IRTCRtpTransceiver[] GetTransceivers()
        {
            return _transceivers.ToArray();
        }

        public IRTCRtpTransceiver AddTransceiver(string kind)
            => AddTransceiver(kind, MediaStreamStatusEnum.SendRecv);

        private IRTCRtpTransceiver AddTransceiver(string kind, MediaStreamStatusEnum direction)
        {
            // Create a SipSorcery track for the specified media kind
            var mediaType = kind == "audio" ? SDPMediaTypesEnum.audio : SDPMediaTypesEnum.video;
            List<SDPAudioVideoMediaFormat> formats;
            if (mediaType == SDPMediaTypesEnum.audio)
            {
                // Opus first (browser-WebRTC default, e.g. the Reachy Mini's webrtcsink), then narrowband
                // fallbacks for legacy SIP endpoints.
                formats = new List<SDPAudioVideoMediaFormat>
                {
                    new SDPAudioVideoMediaFormat(SIPSorceryMedia.Abstractions.AudioCommonlyUsedFormats.OpusWebRTC),
                    new SDPAudioVideoMediaFormat(SDPWellKnownMediaFormatsEnum.PCMU),
                    new SDPAudioVideoMediaFormat(SDPWellKnownMediaFormatsEnum.PCMA),
                };
            }
            else
            {
                formats = new List<SDPAudioVideoMediaFormat>
                {
                    new SDPAudioVideoMediaFormat(new VideoFormat(VideoCodecsEnum.VP8, 96)),
                    new SDPAudioVideoMediaFormat(new VideoFormat(VideoCodecsEnum.H264, 100)),
                };
            }
            var track = new MediaStreamTrack(mediaType, false, formats, direction);
            NativeConnection.addTrack(track);
            var transceiver = new DesktopRTCRtpTransceiver(NativeConnection, track);
            _transceivers.Add(transceiver);
            return transceiver;
        }

        private static MediaStreamStatusEnum DirectionFromString(string? direction) => direction switch
        {
            "sendonly" => MediaStreamStatusEnum.SendOnly,
            "recvonly" => MediaStreamStatusEnum.RecvOnly,
            "inactive" => MediaStreamStatusEnum.Inactive,
            _ => MediaStreamStatusEnum.SendRecv,
        };

        public IRTCRtpTransceiver AddTransceiver(IRTCMediaStreamTrack track)
        {
            if (track is DesktopRTCMediaStreamTrack desktopTrack)
            {
                NativeConnection.addTrack(desktopTrack.NativeTrack);
                var transceiver = new DesktopRTCRtpTransceiver(NativeConnection, desktopTrack.NativeTrack);
                _transceivers.Add(transceiver);
                return transceiver;
            }
            throw new ArgumentException("Track must be a DesktopRTCMediaStreamTrack on desktop.");
        }

        /// <summary>
        /// SipSorcery doesn't implement real simulcast (no sendEncodings / RID /
        /// per-layer bitrate), so <see cref="RTCRtpTransceiverInit.SendEncodings"/>
        /// is accepted but ignored here. Direction is applied via the created
        /// transceiver's NativeTrack.StreamStatus if set to a recognised value.
        /// Consumers using simulcast targeting browser peers should still call
        /// this overload so their code is platform-agnostic - it just falls back
        /// to single-encoding on the desktop side.
        /// </summary>
        public IRTCRtpTransceiver AddTransceiver(string kind, RTCRtpTransceiverInit init)
        {
            // init.Direction IS applied (via the created track's StreamStatus, set at construction).
            // init.SendEncodings (simulcast) is accepted but ignored - SipSorcery has no simulcast path.
            return AddTransceiver(kind, DirectionFromString(init?.Direction));
        }

        /// <summary>See <see cref="AddTransceiver(string, RTCRtpTransceiverInit)"/>.</summary>
        public IRTCRtpTransceiver AddTransceiver(IRTCMediaStreamTrack track, RTCRtpTransceiverInit init)
        {
            return AddTransceiver(track);
        }

        private readonly List<IRTCRtpTransceiver> _transceivers = new();

        public void RestartIce()
        {
            NativeConnection.restartIce();
        }

        public IRTCRtpSender AddTrack(IRTCMediaStreamTrack track, params IRTCMediaStream[] streams)
        {
            if (track is DesktopRTCMediaStreamTrack desktopTrack)
            {
                NativeConnection.addTrack(desktopTrack.NativeTrack);
                return new DesktopRtpSender(track, NativeConnection);
            }
            throw new ArgumentException("Track must be a DesktopRTCMediaStreamTrack on desktop.");
        }

        /// <summary>
        /// Attaches a SpawnDev.MultiMedia <see cref="IAudioTrack"/> (real microphone capture)
        /// to this peer connection. Raw PCM frames from the track are routed through a
        /// <see cref="MultiMediaAudioSource"/> bridge that encodes them (Opus by default for
        /// browser WebRTC interop) and feeds the encoded packets into SipSorcery's RTP sender.
        /// </summary>
        public IRTCRtpSender AddTrack(IAudioTrack audioTrack)
        {
            return AddTrack(new MultiMediaAudioSource(audioTrack));
        }

        /// <summary>
        /// Overload that accepts a preconstructed <see cref="MultiMediaAudioSource"/>, giving the
        /// caller explicit control over the set of advertised codecs (via the SipSorcery
        /// <see cref="SIPSorcery.Media.AudioEncoder"/> passed into the source ctor). Use this when a specific
        /// codec restriction is required - for example in tests that want to lock negotiation
        /// onto Opus so peer-side codec preference quirks cannot pick a different format.
        /// </summary>
        public IRTCRtpSender AddTrack(MultiMediaAudioSource source)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));

            _audioSources.Add(source);

            var sipsorceryTrack = new MediaStreamTrack(source.GetAudioSourceFormats());
            NativeConnection.addTrack(sipsorceryTrack);

            source.OnAudioSourceEncodedSample += NativeConnection.SendAudio;
            NativeConnection.OnAudioFormatsNegotiated += negotiated =>
            {
                if (negotiated != null && negotiated.Count > 0)
                {
                    source.SetAudioSourceFormat(negotiated[0]);
                }
            };

            _ = source.StartAudio();

            var wrappedTrack = new DesktopRTCMediaStreamTrack(sipsorceryTrack);
            return new DesktopRtpSender(wrappedTrack, NativeConnection);
        }

        /// <summary>
        /// Attaches a SpawnDev.MultiMedia <see cref="IVideoTrack"/> (real webcam capture) to
        /// this peer connection. Raw video frames from the track are routed through a
        /// <see cref="MultiMediaVideoSource"/> bridge that encodes them to H.264 (baseline
        /// profile, low-latency, CBR at <see cref="MultiMediaVideoSource.BitrateBps"/>) via
        /// the Windows MediaFoundation H.264 MFT and feeds the encoded NAL units into
        /// SipSorcery's RTP video sender for RFC 6184 packetization.
        ///
        /// Windows-only in Phase 4b. Linux VAAPI + macOS VideoToolbox land as Phase 5 behind
        /// the same <see cref="VideoEncoderFactory"/> dispatch.
        /// </summary>
        [System.Runtime.Versioning.SupportedOSPlatform("windows")]
        public IRTCRtpSender AddTrack(SpawnDev.MultiMedia.IVideoTrack videoTrack)
        {
            return AddTrack(new MultiMediaVideoSource(videoTrack));
        }

        /// <summary>
        /// Overload that accepts a preconstructed <see cref="MultiMediaVideoSource"/>, giving
        /// the caller explicit control over the source's bitrate / codec format list. Use
        /// this when a specific bitrate is required or when tests need to pre-subscribe to
        /// the source's diagnostic counters before frames start flowing.
        /// </summary>
        [System.Runtime.Versioning.SupportedOSPlatform("windows")]
        public IRTCRtpSender AddTrack(MultiMediaVideoSource source)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));

            _videoSources.Add(source);

            var sipsorceryTrack = new MediaStreamTrack(source.GetVideoSourceFormats());
            NativeConnection.addTrack(sipsorceryTrack);

            source.OnVideoSourceEncodedSample += NativeConnection.SendVideo;
            NativeConnection.OnVideoFormatsNegotiated += negotiated =>
            {
                if (negotiated != null && negotiated.Count > 0)
                {
                    source.SetVideoSourceFormat(negotiated[0]);
                }
            };

            _ = source.StartVideo();

            var wrappedTrack = new DesktopRTCMediaStreamTrack(sipsorceryTrack);
            return new DesktopRtpSender(wrappedTrack, NativeConnection);
        }

        public void RemoveTrack(IRTCRtpSender sender)
        {
            if (sender is DesktopRtpSender desktopSender && desktopSender.Track is DesktopRTCMediaStreamTrack desktopTrack)
            {
                NativeConnection.removeTrack(desktopTrack.NativeTrack);
            }
        }

        public IRTCRtpSender[] GetSenders()
        {
            var senders = new List<IRTCRtpSender>();
            if (NativeConnection.AudioLocalTrack != null)
                senders.Add(new DesktopRtpSender(new DesktopRTCMediaStreamTrack(NativeConnection.AudioLocalTrack), NativeConnection));
            if (NativeConnection.VideoLocalTrack != null)
                senders.Add(new DesktopRtpSender(new DesktopRTCMediaStreamTrack(NativeConnection.VideoLocalTrack), NativeConnection));
            return senders.ToArray();
        }

        public IRTCRtpReceiver[] GetReceivers()
        {
            var receivers = new List<IRTCRtpReceiver>();
            if (NativeConnection.AudioRemoteTrack != null)
                receivers.Add(new DesktopRtpReceiver(new DesktopRTCMediaStreamTrack(NativeConnection.AudioRemoteTrack)));
            if (NativeConnection.VideoRemoteTrack != null)
                receivers.Add(new DesktopRtpReceiver(new DesktopRTCMediaStreamTrack(NativeConnection.VideoRemoteTrack)));
            return receivers.ToArray();
        }

        public Task<IRTCStatsReport> GetStats()
        {
            // SipSorcery doesn't expose browser-style per-codec / per-candidate-pair
            // counters, but we can surface connection-level + transport-level state
            // as `peer-connection` and `transport` entries. Richer than empty.
            return Task.FromResult<IRTCStatsReport>(new DesktopRTCStatsReport(NativeConnection));
        }

        public Task<RTCDtlsFingerprints?> GetDtlsFingerprintsAsync()
        {
            // VerifiedRemoteDtlsFingerprint is set by the fork only after the presented certificate
            // matched the SDP fingerprint, and never changes afterwards. Do NOT use
            // RemotePeerDtlsFingerprint here: setRemoteDescription overwrites it on renegotiation.
            var remote = NativeConnection.VerifiedRemoteDtlsFingerprint;
            var local = NativeConnection.DtlsCertificateFingerprint;
            if (remote == null || local == null) return Task.FromResult<RTCDtlsFingerprints?>(null);
            return Task.FromResult<RTCDtlsFingerprints?>(new RTCDtlsFingerprints(
                RTCCertificateFingerprint.FromSdpForm(local.algorithm, local.value),
                RTCCertificateFingerprint.FromSdpForm(remote.algorithm, remote.value)));
        }

        public Task<RTCSelectedRoute?> GetSelectedRouteAsync()
        {
            // The fork's ICE channel knows the pair it nominated; SipSorcery's stats have no candidate pairs.
            var pair = NativeConnection.GetRtpChannel()?.NominatedEntry;
            if (pair?.LocalCandidate is not { } local || pair.RemoteCandidate is not { } remote) return Task.FromResult<RTCSelectedRoute?>(null);
            return Task.FromResult<RTCSelectedRoute?>(new RTCSelectedRoute(
                local.type.ToString(), remote.type.ToString(), local.protocol.ToString(), local.address, remote.address));
        }

        public void Close() => NativeConnection.close();

        /// <summary>
        /// Diagnostics for a connection whose ICE failed: the ICE state, local and remote candidates, and every candidate pair with its
        /// state, checks this side sent and whether the remote has sent a check on it (SpawnDev.SIPSorcery's RtpIceChannel.GetDiagnostics).
        /// </summary>
        public string GetIceDiagnostics()
        {
            try { return NativeConnection.GetRtpChannel()?.GetDiagnostics() ?? "no ICE channel"; }
            catch (Exception ex) { return "ICE diagnostics unavailable: " + ex.Message; }
        }

        private void HandleIceCandidate(RTCIceCandidate candidate)
        {
            if (candidate != null) lock (_gathered) _gathered.Add(candidate);
            OnIceCandidate?.Invoke(new RTCIceCandidateInit
            {
                Candidate = candidate.ToString(),
                SdpMid = candidate.sdpMid,
                SdpMLineIndex = candidate.sdpMLineIndex,
                UsernameFragment = candidate.usernameFragment,
            });
        }

        // SipSorcery reports a remote candidate it rejected (empty, wildcard address, bad port, unsupported
        // protocol or component, unresolvable mDNS name). It has no STUN error code, so ErrorCode is 0.
        private void HandleIceCandidateError(RTCIceCandidate candidate, string error)
        {
            OnIceCandidateError?.Invoke(new RTCIceCandidateError
            {
                Address = candidate?.address,
                Port = candidate?.port,
                ErrorCode = 0,
                ErrorText = error,
            });
        }

        private void HandleDataChannel(RTCDataChannel channel)
        {
            OnDataChannel?.Invoke(new DesktopRTCDataChannel(channel));
        }

        private void HandleConnectionStateChange(RTCPeerConnectionState state)
        {
            OnConnectionStateChange?.Invoke(state.ToString());
        }

        private void HandleIceConnectionStateChange(RTCIceConnectionState state)
        {
            OnIceConnectionStateChange?.Invoke(state.ToString());
        }

        private void HandleIceGatheringStateChange(RTCIceGatheringState state)
        {
            OnIceGatheringStateChange?.Invoke(state.ToString());
        }

        private void HandleSignalingStateChange()
        {
            OnSignalingStateChange?.Invoke(SignalingState);
        }

        private void HandleNegotiationNeeded()
        {
            OnNegotiationNeeded?.Invoke();
        }

        private void HandleRemoteDescriptionChanged(SIPSorcery.Net.SDP sdp)
        {
            // Fire OnTrack for any remote tracks that have been set
            if (NativeConnection.AudioRemoteTrack != null && !_notifiedRemoteTracks.Contains("audio"))
            {
                _notifiedRemoteTracks.Add("audio");
                var track = new DesktopRTCMediaStreamTrack(NativeConnection.AudioRemoteTrack);
                OnTrack?.Invoke(new RTCTrackEventInit
                {
                    Track = track,
                    Receiver = new DesktopRtpReceiver(track),
                    Streams = System.Array.Empty<IRTCMediaStream>(),
                });
            }
            if (NativeConnection.VideoRemoteTrack != null && !_notifiedRemoteTracks.Contains("video"))
            {
                _notifiedRemoteTracks.Add("video");
                var track = new DesktopRTCMediaStreamTrack(NativeConnection.VideoRemoteTrack);
                OnTrack?.Invoke(new RTCTrackEventInit
                {
                    Track = track,
                    Receiver = new DesktopRtpReceiver(track),
                    Streams = System.Array.Empty<IRTCMediaStream>(),
                });
            }
        }
        private readonly HashSet<string> _notifiedRemoteTracks = new();

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var src in _audioSources)
            {
                try { src.Dispose(); } catch { }
            }
            _audioSources.Clear();
            foreach (var vs in _videoSources)
            {
                try { vs.Dispose(); } catch { }
            }
            _videoSources.Clear();
            NativeConnection.onicecandidate -= HandleIceCandidate;
            NativeConnection.onicecandidateerror -= HandleIceCandidateError;
            NativeConnection.ondatachannel -= HandleDataChannel;
            NativeConnection.onconnectionstatechange -= HandleConnectionStateChange;
            NativeConnection.onsignalingstatechange -= HandleSignalingStateChange;
            NativeConnection.onnegotiationneeded -= HandleNegotiationNeeded;
            NativeConnection.OnRemoteDescriptionChanged -= HandleRemoteDescriptionChanged;
            NativeConnection.oniceconnectionstatechange -= HandleIceConnectionStateChange;
            NativeConnection.onicegatheringstatechange -= HandleIceGatheringStateChange;
            NativeConnection.close();
            NativeConnection.Dispose();
        }
    }
}
