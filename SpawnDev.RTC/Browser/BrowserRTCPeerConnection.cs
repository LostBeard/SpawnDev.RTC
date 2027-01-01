using SpawnDev.SpawnJS;
using SpawnDev.SpawnJS.JSObjects;

namespace SpawnDev.RTC.Browser
{
    /// <summary>
    /// Browser implementation of IRTCPeerConnection.
    /// Wraps the native browser RTCPeerConnection via SpawnDev.SpawnJS.
    /// Uses SpawnJSRuntime.Instance static accessor - no DI required.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("browser")]
    public class BrowserRTCPeerConnection : IRTCPeerConnection
    {
        /// <summary>
        /// Direct access to the underlying RTCPeerConnection JS object.
        /// Use this for advanced JS interop (media streams, tracks, stats, etc.)
        /// without going through the abstraction.
        /// </summary>
        public RTCPeerConnection NativeConnection { get; }

        private bool _disposed;

        public string ConnectionState => _leaving != null ? "closed" : NativeConnection.ConnectionState;
        public string IceConnectionState => _leaving != null ? "closed" : NativeConnection.IceConnectionState;
        public string IceGatheringState => NativeConnection.IceGatheringState;
        public string SignalingState => _leaving != null ? "closed" : NativeConnection.SignalingState;
        public bool? CanTrickleIceCandidates => NativeConnection.CanTrickleIceCandidates;

        public RTCSessionDescriptionInit? LocalDescription => MapDesc(NativeConnection.LocalDescription);
        public RTCSessionDescriptionInit? RemoteDescription => MapDesc(NativeConnection.RemoteDescription);
        public RTCSessionDescriptionInit? CurrentLocalDescription => MapDesc(NativeConnection.CurrentLocalDescription);
        public RTCSessionDescriptionInit? CurrentRemoteDescription => MapDesc(NativeConnection.CurrentRemoteDescription);
        public RTCSessionDescriptionInit? PendingLocalDescription => MapDesc(NativeConnection.PendingLocalDescription);
        public RTCSessionDescriptionInit? PendingRemoteDescription => MapDesc(NativeConnection.PendingRemoteDescription);

        private static RTCSessionDescriptionInit? MapDesc(RTCSessionDescription? desc)
            => desc == null ? null : new RTCSessionDescriptionInit { Type = desc.Type, Sdp = desc.Sdp };

        public event Action<RTCIceCandidateInit>? OnIceCandidate;
        public event Action<RTCIceCandidateError>? OnIceCandidateError;
        public event Action<IRTCDataChannel>? OnDataChannel;
        public event Action<RTCTrackEventInit>? OnTrack;
        public event Action<string>? OnConnectionStateChange;
        public event Action<string>? OnSignalingStateChange;
        public event Action<string>? OnIceConnectionStateChange;
        public event Action<string>? OnIceGatheringStateChange;
        public event Action? OnNegotiationNeeded;

        public BrowserRTCPeerConnection(RTCPeerConnectionConfig? config = null)
        {
            if (config != null)
            {
                var jsConfig = new RTCConfiguration
                {
                    IceServers = config.IceServers?.Select(s => new RTCIceServer
                    {
                        Urls = s.Urls.Length == 1 ? (SpawnDev.SpawnJS.Union<string, string[]>)s.Urls[0] : (SpawnDev.SpawnJS.Union<string, string[]>)s.Urls,
                        Username = s.Username,
                        Credential = s.Credential,
                    }).ToArray(),
                    BundlePolicy = config.BundlePolicy,
                    IceTransportPolicy = config.IceTransportPolicy,
                    IceCandidatePoolSize = config.IceCandidatePoolSize,
                    PeerIdentity = config.PeerIdentity,
                    RtcMuxPolicy = config.RtcpMuxPolicy,
                };
                NativeConnection = new RTCPeerConnection(jsConfig);
                _relayOnly = config.IceTransportPolicy == "relay";
            }
            else
            {
                NativeConnection = new RTCPeerConnection();
            }
            NativeConnection.OnIceCandidate += HandleIceCandidate;
            NativeConnection.OnIceCandidateError += HandleIceCandidateError;
            NativeConnection.OnDataChannel += HandleDataChannel;
            NativeConnection.OnTrack += HandleTrack;
            NativeConnection.OnConnectionStateChange += HandleConnectionStateChange;
            NativeConnection.OnSignalingStateChange += HandleSignalingStateChange;
            NativeConnection.OnIceConnectionStateChange += HandleIceConnectionStateChange;
            NativeConnection.OnIceGatheringStateChange += HandleIceGatheringStateChange;
            NativeConnection.OnNegotiationNeeded += HandleNegotiationNeeded;

            // Connection-state polling fallback (2026-04-29). Chromium under
            // Playwright can fail to emit `connectionstatechange` when the
            // remote tab closes via `page.close()` - the JS event simply
            // never fires on the surviving side, leaving `connectionState`
            // permanently "connected" from the consumer's perspective even
            // though the data channel and ICE both went down. Without this
            // fallback, P2P consumers (`SpawnDev.WebTorrent.RtcPeer`,
            // `SpawnDev.ILGPU.P2P.P2PWebRtcBridge`) never see `OnClose` and
            // peers stay registered indefinitely.
            //
            // Diagnosed 2026-04-29 against `P2PSwarm.TwoTab_PeerDiscovery`:
            // worker tab closed via Playwright, coord.peerCount stayed at 1
            // for the full 90s test budget; bridge `wire.OnClose` never
            // fired (verified via diagnostic Console.WriteLine).
            //
            // The poll runs every 500 ms, comparing the freshly-read
            // `connectionState` against the last value we observed firing.
            // When they differ - whether via natural JS event or our poll -
            // we synthesise a state-change call. Idempotent because the
            // event consumers (RtcPeer) only act on terminal transitions.
            StartConnectionStatePoller();
        }

        private System.Threading.CancellationTokenSource? _pollCts;
        private string? _lastObservedConnectionState;
        private string? _lastObservedIceConnectionState;
        private bool _synthesisedFailed;
        private DateTime? _disconnectedSinceUtc;
        private static int _diagIdCounter;

        /// <summary>
        /// When true, the connection-state poller publishes per-tick state to JS
        /// globals (`__brrtc_pc_{N}`, `__brrtc_last_tick`) and synthesis events to
        /// `__brrtc_synth_{N}`. Off by default - the per-tick writes add JS interop
        /// overhead on every poll. Set to true from test harnesses to trace why a
        /// peer's close path didn't fire.
        /// </summary>
        public static bool DiagnosticsEnabled { get; set; }

        /// <summary>
        /// Debounce duration for synthesising a "failed" `connectionState` when
        /// `iceConnectionState` reaches "disconnected" but never advances to
        /// "failed" / "closed" (Chromium-under-Playwright bug, see
        /// `StartConnectionStatePoller`). Set high enough that brief network
        /// blips self-recover (browsers typically recover ICE within a few
        /// seconds), low enough that genuine remote departures route close
        /// paths within a sane test budget. 15 s lands in the middle.
        /// </summary>
        public int IceDisconnectedTimeoutMs { get; set; } = 15_000;

        private void StartConnectionStatePoller()
        {
            _pollCts = new System.Threading.CancellationTokenSource();
            var ct = _pollCts.Token;
            _lastObservedConnectionState = NativeConnection.ConnectionState;
            _lastObservedIceConnectionState = NativeConnection.IceConnectionState;
            int diagTick = 0;
            var diagId = System.Threading.Interlocked.Increment(ref _diagIdCounter);
            if (DiagnosticsEnabled)
            {
                try { SpawnDev.SpawnJS.SpawnJSRuntime.Instance.Set("__brrtc_poller_started", true); } catch { }
                try { SpawnDev.SpawnJS.SpawnJSRuntime.Instance.Set("__brrtc_pc_count", diagId); } catch { }
            }
            _ = Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested && !_disposed)
                {
                    try
                    {
                        var current = NativeConnection.ConnectionState;
                        var iceCurrent = NativeConnection.IceConnectionState;
                        if (DiagnosticsEnabled && ++diagTick % 4 == 0)
                        {
                            try { SpawnDev.SpawnJS.SpawnJSRuntime.Instance.Set($"__brrtc_pc_{diagId}",
                                $"tick={diagTick} conn={current} ice={iceCurrent}"); } catch { }
                            try { SpawnDev.SpawnJS.SpawnJSRuntime.Instance.Set("__brrtc_last_tick",
                                $"id={diagId} tick={diagTick} conn={current} ice={iceCurrent}"); } catch { }
                        }

                        // Primary: connectionState transitions.
                        if (current != _lastObservedConnectionState)
                        {
                            _lastObservedConnectionState = current;
                            try { OnConnectionStateChange?.Invoke(current); }
                            catch { /* never let a consumer exception kill the poller */ }
                        }

                        // Secondary: iceConnectionState transitions. Notify our own
                        // event subscribers (RtcPeer logs these but acts only on
                        // connection state — see fallback below for the synthesis).
                        if (iceCurrent != _lastObservedIceConnectionState)
                        {
                            _lastObservedIceConnectionState = iceCurrent;
                            try { OnIceConnectionStateChange?.Invoke(iceCurrent); }
                            catch { }
                        }

                        // Fallback for the Chromium-under-Playwright bug where the
                        // remote tab closes and `iceConnectionState` transitions to
                        // "disconnected" but NEVER advances to "failed" or "closed",
                        // and `connectionState` similarly stays at "disconnected"
                        // (also never reaches "failed"). Diagnosed 2026-04-29 via
                        // per-peer state polling against P2PSwarm.TwoTab_PeerDiscovery:
                        // worker tab closed -> coord side observed conn=disconnected
                        // ice=disconnected within ~10s, then stayed that way for 90s+.
                        //
                        // Treat sustained "disconnected" (>= IceDisconnectedTimeoutMs)
                        // as a synthesised "failed" so consumers (RtcPeer ->
                        // SimplePeer.OnClose -> Wire.Destroy -> bridge) can route the
                        // close path. ICE "disconnected" can be transient (network
                        // reachability dip), but in practice browsers self-recover
                        // within a few seconds; longer than that means the remote
                        // is gone. One-shot guard: don't fire repeatedly even if
                        // the bug clears.
                        if (!_synthesisedFailed
                            && current != "failed" && current != "closed")
                        {
                            bool iceFailed = iceCurrent == "failed";
                            bool iceDisconnected = iceCurrent == "disconnected" || current == "disconnected";

                            if (iceFailed)
                            {
                                _synthesisedFailed = true;
                                _lastObservedConnectionState = "failed";
                                if (DiagnosticsEnabled)
                                {
                                    try { SpawnDev.SpawnJS.SpawnJSRuntime.Instance.Set($"__brrtc_synth_{diagId}",
                                        $"src=iceFailed tick={diagTick} subs={OnConnectionStateChange?.GetInvocationList().Length ?? 0}"); } catch { }
                                }
                                try { OnConnectionStateChange?.Invoke("failed"); }
                                catch { }
                            }
                            else if (iceDisconnected)
                            {
                                if (_disconnectedSinceUtc == null)
                                    _disconnectedSinceUtc = DateTime.UtcNow;
                                else if ((DateTime.UtcNow - _disconnectedSinceUtc.Value).TotalMilliseconds
                                          >= IceDisconnectedTimeoutMs)
                                {
                                    _synthesisedFailed = true;
                                    _lastObservedConnectionState = "failed";
                                    if (DiagnosticsEnabled)
                                    {
                                        try { SpawnDev.SpawnJS.SpawnJSRuntime.Instance.Set($"__brrtc_synth_{diagId}",
                                            $"src=debounce tick={diagTick} subs={OnConnectionStateChange?.GetInvocationList().Length ?? 0}"); } catch { }
                                    }
                                    try { OnConnectionStateChange?.Invoke("failed"); }
                                    catch { }
                                }
                            }
                            else
                            {
                                // Connection recovered (or never disconnected). Reset
                                // the debounce timer.
                                _disconnectedSinceUtc = null;
                            }
                        }

                        // Stop polling once we hit a terminal state - the connection
                        // is gone; no further transitions are possible.
                        if (current == "failed" || current == "closed" || _synthesisedFailed)
                            return;
                        await Task.Delay(500, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    catch
                    {
                        await Task.Delay(1000).ConfigureAwait(false);
                    }
                }
            }, ct);
        }

        public IRTCDataChannel CreateDataChannel(string label, RTCDataChannelConfig? options = null)
        {
            RTCDataChannelOptions? jsOptions = null;
            if (options != null)
            {
                jsOptions = new RTCDataChannelOptions
                {
                    Ordered = options.Ordered,
                    MaxPacketLifeTime = options.MaxPacketLifeTime,
                    MaxRetransmits = options.MaxRetransmits,
                    Protocol = options.Protocol,
                    Negotiated = options.Negotiated,
                    Id = options.Id,
                };
            }
            return Keep(new BrowserRTCDataChannel(NativeConnection.CreateDataChannel(label, jsOptions)));
        }

        public async Task<RTCSessionDescriptionInit> CreateOffer()
        {
            var desc = await NativeConnection.CreateOffer();
            return new RTCSessionDescriptionInit { Type = desc.Type, Sdp = desc.Sdp };
        }

        public async Task<RTCSessionDescriptionInit> CreateOffer(RTCOfferOptions options)
        {
            var jsOptions = new SpawnDev.SpawnJS.JSObjects.RTCOfferOptions { IceRestart = options.IceRestart };
            var desc = await NativeConnection.CreateOffer(jsOptions);
            return new RTCSessionDescriptionInit { Type = desc.Type, Sdp = desc.Sdp };
        }

        public async Task<RTCSessionDescriptionInit> CreateAnswer()
        {
            var desc = await NativeConnection.CreateAnswer();
            return new RTCSessionDescriptionInit { Type = desc.Type, Sdp = desc.Sdp };
        }

        public async Task<RTCSessionDescriptionInit> CreateAnswer(RTCAnswerOptions options)
        {
            var desc = await NativeConnection.CreateAnswer();
            return new RTCSessionDescriptionInit { Type = desc.Type, Sdp = desc.Sdp };
        }

        public async Task SetLocalDescription(RTCSessionDescriptionInit description)
        {
            var jsDesc = new RTCSessionDescription { Type = description.Type, Sdp = description.Sdp };
            await InTurnAsync(() => NativeConnection.SetLocalDescription(jsDesc));
        }

        // Safari loses connections that look for their addresses at the same moment as many others: no packet ever reaches them, in either direction, and after 15 s they
        // fail. Measured 2026-12-31 with plain JavaScript in Safari 17, 18, 27 and on an iPhone: 12 pairs at once, not one of them connected in three of the four; 30
        // offers with two at a time, every one could be used. How many are open does not matter, and letting the next one go before all addresses are there does not help.
        // A tracker client makes its offers at once, so they take turns here.
        private static readonly SemaphoreSlim _turns = new(2);
        private static readonly TimeSpan LongestTurn = TimeSpan.FromSeconds(1); // a STUN or TURN server that does not answer
        internal static bool TakesTurns = OperatingSystem.IsBrowser() && SpawnDev.SpawnJS.SpawnJSRuntime.Instance.Get<string?>("navigator.vendor") == "Apple Computer, Inc."; // every browser on an iPhone is Safari inside
        private bool _hasTurn;
        private int _turn; // 0 none yet, 1 waiting or having it, 2 over

        private async Task InTurnAsync(Func<Task> setLocalDescription)
        {
            if (!TakesTurns || IceGatheringState != "new" || Interlocked.CompareExchange(ref _turn, 1, 0) != 0) { await setLocalDescription(); return; }
            await _turns.WaitAsync();
            _hasTurn = true;
            try { await setLocalDescription(); }
            catch { EndTurn(); throw; }
            if (_disposed || IceGatheringState == "complete") EndTurn();
            else _ = Task.Delay(LongestTurn).ContinueWith(_ => EndTurn(), TaskScheduler.Current);
        }

        // Also called for connections that never took a turn, or still wait for one (closed meanwhile: setLocalDescription then fails, which ends the turn).
        private void EndTurn()
        {
            if (_hasTurn && Interlocked.Exchange(ref _turn, 2) == 1) _turns.Release();
        }

        public async Task SetRemoteDescription(RTCSessionDescriptionInit description)
        {
            var names = NamedAddresses(description.Sdp).ToList();
            var sdp = LosesNames ? string.Join("\n", description.Sdp.Split('\n').Where(l => !l.StartsWith("a=candidate:") || !IsName(l))) : description.Sdp;
            var jsDesc = new RTCSessionDescription { Type = description.Type, Sdp = sdp };
            await NativeConnection.SetRemoteDescription(jsDesc);
            foreach (var name in names) LookAgainLater(name);
        }

        public async Task AddIceCandidate(RTCIceCandidateInit candidate)
        {
            if (string.IsNullOrEmpty(candidate.Candidate)) return;   // "there will be no more" (Firefox sends it, Safari throws on it)
            var named = IsName(candidate.Candidate);
            if (!named || !LosesNames) await AddNativeCandidate(candidate);
            if (named) LookAgainLater(candidate);
        }

        // A page's own addresses are hidden behind names (<guid>.local) that the other page's browser looks up on the local network. Chrome asks once, with a time
        // limit, and drops the address when the question or the answer is lost: the connection then stays "new" for good (2026-12-29: four at once, two minutes after
        // the name had been announced, which is how long Chrome remembers it). An address that is given again is looked up again.
        // Chrome's limit is 3 s, and a question asked before that joins the one that is about to fail.
        // With a TURN server the pair connects all the same, but through the relay, although both are in one network: it moves to the direct way once the address is known.
        private static readonly int[] LookAgainAfterMs = { 3200, 4000, 6000 };
        private readonly List<RTCIceCandidateInit> _names = new();
        private bool _looksAgain;
        private readonly bool _relayOnly;
        internal static int NamesLookedUpAgain;
        internal static bool LosesNames; // tests: as if every first lookup had failed
        internal static Func<string, bool> IsName = DefaultIsName;
        internal static bool DefaultIsName(string candidate) => candidate.Contains(".local ", StringComparison.OrdinalIgnoreCase);

        internal static IEnumerable<RTCIceCandidateInit> NamedAddresses(string? sdp)
        {
            if (sdp == null) yield break;
            string? mid = null, user = null, sessionUser = null;
            var section = -1;
            var found = new List<string>();
            foreach (var line in sdp.Split('\n').Select(l => l.TrimEnd('\r')).Append("m="))
            {
                if (line.StartsWith("m="))
                {
                    foreach (var c in found) yield return new RTCIceCandidateInit { Candidate = c, SdpMid = mid, SdpMLineIndex = section, UsernameFragment = user ?? sessionUser };
                    found.Clear();
                    (mid, user) = (null, null);
                    section++;
                }
                else if (line.StartsWith("a=mid:")) mid = line[6..];
                else if (line.StartsWith("a=ice-ufrag:")) { if (section < 0) sessionUser = line[12..]; else user = line[12..]; }
                else if (section >= 0 && line.StartsWith("a=candidate:") && IsName(line)) found.Add(line[2..]);
            }
        }

        private void LookAgainLater(RTCIceCandidateInit name)
        {
            if (_disposed || _relayOnly) return;
            _names.Add(name);
            if (_looksAgain) return;
            _looksAgain = true;
            _ = LookAgainAsync();
        }

        private async Task LookAgainAsync()
        {
            try
            {
                foreach (var wait in LookAgainAfterMs)
                {
                    await Task.Delay(wait);
                    if (_disposed) return;
                    if (IceConnectionState is "connected" or "completed" && await GetSelectedRouteAsync() is not { IsRelayed: true }) return;
                    foreach (var name in _names.ToArray())
                    {
                        if (_disposed || IceConnectionState is not ("new" or "checking" or "connected" or "completed")) return;
                        NamesLookedUpAgain++;
                        try { await AddNativeCandidate(name); }
                        catch when (!_disposed) { } // from before a new description, for example
                    }
                }
            }
            catch { } // closed meanwhile
            finally { _names.Clear(); _looksAgain = false; }
        }

        private async Task AddNativeCandidate(RTCIceCandidateInit candidate)
        {
            var jsCandidate = new RTCIceCandidate(new RTCIceCandidateInfo
            {
                Candidate = candidate.Candidate,
                SdpMid = candidate.SdpMid,
                SdpMLineIndex = candidate.SdpMLineIndex,
                UsernameFragment = candidate.UsernameFragment,
            });
            await NativeConnection.AddIceCandidate(jsCandidate);
            jsCandidate.Dispose();
        }

        public async Task SetLocalDescription()
        {
            await InTurnAsync(() => NativeConnection.SetLocalDescription());
        }

        public void RestartIce() => NativeConnection.RestartIce();

        public IRTCRtpTransceiver[] GetTransceivers()
        {
            return NativeConnection.GetTransceivers().Select(t => (IRTCRtpTransceiver)new BrowserRTCRtpTransceiver(t)).ToArray();
        }

        public IRTCRtpTransceiver AddTransceiver(string kind)
        {
            return new BrowserRTCRtpTransceiver(NativeConnection.AddTransceiver(kind));
        }

        public IRTCRtpTransceiver AddTransceiver(IRTCMediaStreamTrack track)
        {
            if (track is BrowserRTCMediaStreamTrack browserTrack)
                return new BrowserRTCRtpTransceiver(NativeConnection.AddTransceiver(browserTrack.NativeTrack));
            throw new ArgumentException("Track must be a BrowserRTCMediaStreamTrack in WASM.");
        }

        public IRTCRtpTransceiver AddTransceiver(string kind, RTCRtpTransceiverInit init)
        {
            var opts = ToNativeOptions(init);
            return new BrowserRTCRtpTransceiver(NativeConnection.AddTransceiver(kind, opts));
        }

        public IRTCRtpTransceiver AddTransceiver(IRTCMediaStreamTrack track, RTCRtpTransceiverInit init)
        {
            if (track is not BrowserRTCMediaStreamTrack browserTrack)
                throw new ArgumentException("Track must be a BrowserRTCMediaStreamTrack in WASM.");
            var opts = ToNativeOptions(init);
            return new BrowserRTCRtpTransceiver(NativeConnection.AddTransceiver(browserTrack.NativeTrack, opts));
        }

        private static SpawnDev.SpawnJS.JSObjects.RTCRtpTransceiverOptions ToNativeOptions(RTCRtpTransceiverInit init)
        {
            return new SpawnDev.SpawnJS.JSObjects.RTCRtpTransceiverOptions
            {
                Direction = init.Direction,
                SendEncodings = init.SendEncodings?.Select(e => new SpawnDev.SpawnJS.JSObjects.RTCMediaEncoding
                {
                    Rid = e.Rid,
                    Active = e.Active,
                    MaxBitrate = e.MaxBitrate is uint m ? (int?)m : null,
                    MaxFramerate = e.MaxFramerate is double f ? (int?)f : null,
                    ScaleResolutionDownBy = e.ScaleResolutionDownBy is double d ? (float?)d : null,
                    Priority = e.Priority,
                }).ToArray(),
            };
        }

        public IRTCRtpSender AddTrack(IRTCMediaStreamTrack track, params IRTCMediaStream[] streams)
        {
            var browserTrack = track as BrowserRTCMediaStreamTrack
                ?? throw new ArgumentException("Track must be a BrowserRTCMediaStreamTrack in WASM.");
            var jsStreams = streams
                .Cast<BrowserRTCMediaStream>()
                .Select(s => s.NativeStream)
                .ToArray();
            var sender = jsStreams.Length > 0
                ? NativeConnection.AddTrack(browserTrack.NativeTrack, jsStreams)
                : NativeConnection.AddTrack(browserTrack.NativeTrack);
            return new BrowserRtpSender(sender);
        }

        public void RemoveTrack(IRTCRtpSender sender)
        {
            if (sender is BrowserRtpSender browserSender)
            {
                NativeConnection.RemoveTrack(browserSender.NativeSender);
            }
        }

        public IRTCRtpSender[] GetSenders()
        {
            return NativeConnection.GetSenders().Select(s => (IRTCRtpSender)new BrowserRtpSender(s)).ToArray();
        }

        public IRTCRtpReceiver[] GetReceivers()
        {
            return NativeConnection.GetReceivers().Select(r => (IRTCRtpReceiver)new BrowserRtpReceiver(r)).ToArray();
        }

        public async Task<IRTCStatsReport> GetStats()
        {
            var report = await NativeConnection.GetStats();
            return new BrowserRTCStatsReport(report);
        }

        private RTCDtlsFingerprints? _dtlsFingerprints;

        public async Task<RTCDtlsFingerprints?> GetDtlsFingerprintsAsync()
        {
            if (_dtlsFingerprints != null) return _dtlsFingerprints;
            // The browser verified the presented certificate against the SDP fingerprint during the
            // DTLS handshake. The transport's certificate stats describe the certificates that
            // handshake actually used, so they are read here rather than parsed out of the SDP.
            using var report = await GetStats();
            var entries = report.Entries();
            RTCStatsEntry? transport = null;
            foreach (var e in entries)
            {
                if (e.Type == "transport" && e.Values.TryGetValue("dtlsState", out var s) && s as string == "connected")
                {
                    transport = e;
                    break;
                }
            }
            if (transport == null) return null;
            var localId = transport.Values.TryGetValue("localCertificateId", out var l) ? l as string : null;
            var remoteId = transport.Values.TryGetValue("remoteCertificateId", out var r) ? r as string : null;
            if (string.IsNullOrEmpty(localId) || string.IsNullOrEmpty(remoteId))
                throw new NotSupportedException("This browser's DTLS transport stats do not name its certificates (localCertificateId / remoteCertificateId), so the verified DTLS fingerprints cannot be read.");
            var local = FindCertificate(entries, localId) ?? throw new NotSupportedException($"Certificate stats '{localId}' are missing from this browser's stats report.");
            var remote = FindCertificate(entries, remoteId) ?? throw new NotSupportedException($"Certificate stats '{remoteId}' are missing from this browser's stats report.");
            _dtlsFingerprints = new RTCDtlsFingerprints(local, remote);
            return _dtlsFingerprints;
        }

        public async Task<RTCSelectedRoute?> GetSelectedRouteAsync()
        {
            using var report = await GetStats();
            var entries = report.Entries();
            static string? Str(RTCStatsEntry e, string key) => e.Values.TryGetValue(key, out var v) ? v as string : null;
            static bool Flag(RTCStatsEntry e, string key) => e.Values.TryGetValue(key, out var v) && v is true;
            // Chrome and Safari name the pair on the transport. Firefox has no selectedCandidatePairId and flags the
            // pair itself ("selected"); a succeeded nominated pair is the last resort for anything else.
            var pairId = entries.Where(e => e.Type == "transport").Select(e => Str(e, "selectedCandidatePairId")).FirstOrDefault(id => !string.IsNullOrEmpty(id));
            var pair = (pairId != null ? entries.FirstOrDefault(e => e.Id == pairId) : null)
                ?? entries.FirstOrDefault(e => e.Type == "candidate-pair" && Flag(e, "selected"))
                ?? entries.FirstOrDefault(e => e.Type == "candidate-pair" && Flag(e, "nominated") && Str(e, "state") == "succeeded");
            if (pair == null) return null;
            var local = entries.FirstOrDefault(e => e.Id == Str(pair, "localCandidateId"));
            var remote = entries.FirstOrDefault(e => e.Id == Str(pair, "remoteCandidateId"));
            if (local == null || remote == null) return null;
            return new RTCSelectedRoute(Str(local, "candidateType") ?? "unknown", Str(remote, "candidateType") ?? "unknown",
                Str(local, "protocol"), Str(local, "address") ?? Str(local, "ip"), Str(remote, "address") ?? Str(remote, "ip"));
        }

        private static RTCCertificateFingerprint? FindCertificate(RTCStatsEntry[] entries, string id)
        {
            foreach (var e in entries)
            {
                if (e.Id != id || e.Type != "certificate") continue;
                var alg = e.Values.TryGetValue("fingerprintAlgorithm", out var a) ? a as string : null;
                var fp = e.Values.TryGetValue("fingerprint", out var f) ? f as string : null;
                if (string.IsNullOrEmpty(alg) || string.IsNullOrEmpty(fp)) return null;
                return RTCCertificateFingerprint.FromSdpForm(alg, fp);
            }
            return null;
        }

        // Safari loses the goodbye of a connection that is closed in the same moment as another one: the other side then believes for 6 s and more that we are still there.
        // Measured 2026-12-31 with plain JavaScript: of two closed at once, on an iPhone exactly one was heard in every one of 36 rounds, in Safari 18 three of five. With the
        // channels closed first and the connection 100 ms later, all 120. For our own side the connection is closed at once.
        private static readonly TimeSpan Goodbye = TimeSpan.FromMilliseconds(100);
        private readonly List<BrowserRTCDataChannel> _channels = new();
        private Task? _leaving;

        private BrowserRTCDataChannel Keep(BrowserRTCDataChannel channel)
        {
            if (TakesTurns)
            {
                channel.KeepForConnection();
                _channels.Add(channel);
            }
            return channel;
        }

        public void Close()
        {
            if (_leaving != null) return;
            if (TakesTurns && _channels.Count > 0 && NativeConnection.ConnectionState == "connected")
                _leaving = LeaveAsync();
            else NativeConnection.Close();
            foreach (var channel in _channels) channel.CloseForConnection();
            _channels.Clear();
            EndTurn();
        }

        private async Task LeaveAsync()
        {
            await Task.Delay(Goodbye);
            NativeConnection.Close();
            if (_disposed) NativeConnection.Dispose();
        }

        // 🔴 Every handler disposes its event. An event keeps its target, this connection, and an undisposed one is held until .NET's garbage
        // collector runs: a page that made 500 connections could not make another, although all of them were closed (Chrome's limit counts a
        // closed connection until it is freed).
        private void HandleIceCandidate(RTCPeerConnectionEvent e)
        {
            using var _ = e;
            using var jsCandidate = e.Candidate;
            if (jsCandidate == null) return;
            var candidate = jsCandidate.Candidate;
            if (string.IsNullOrEmpty(candidate)) return;   // Firefox: "there will be no more", which is no candidate
            OnIceCandidate?.Invoke(new RTCIceCandidateInit
            {
                Candidate = candidate,
                SdpMid = jsCandidate.SdpMid,
                SdpMLineIndex = jsCandidate.SdpMLineIndex,
                UsernameFragment = jsCandidate.UsernameFragment,
            });
        }

        private void HandleDataChannel(RTCDataChannelEvent e)
        {
            using var _ = e;
            var channel = e.Channel;
            OnDataChannel?.Invoke(Keep(new BrowserRTCDataChannel(channel)));
        }

        private void HandleConnectionStateChange(Event e)
        {
            using var _ = e;
            // Update poller's last-observed value so it doesn't double-fire.
            // Single-threaded Blazor WASM means this assignment is atomic
            // relative to the poller's read.
            _lastObservedConnectionState = ConnectionState;
            OnConnectionStateChange?.Invoke(ConnectionState);
        }

        private void HandleIceConnectionStateChange(Event e)
        {
            using var _ = e;
            OnIceConnectionStateChange?.Invoke(IceConnectionState);
        }

        private void HandleIceGatheringStateChange(Event e)
        {
            using var _ = e;
            if (IceGatheringState == "complete") EndTurn();
            OnIceGatheringStateChange?.Invoke(IceGatheringState);
        }

        private void HandleTrack(RTCTrackEvent e)
        {
            using var _ = e;
            OnTrack?.Invoke(new RTCTrackEventInit
            {
                Track = new BrowserRTCMediaStreamTrack(e.Track),
                Receiver = new BrowserRtpReceiver(e.Receiver),
                Streams = e.Streams.Select(s => (IRTCMediaStream)new BrowserRTCMediaStream(s)).ToArray(),
            });
        }

        private void HandleSignalingStateChange(Event e)
        {
            using var _ = e;
            OnSignalingStateChange?.Invoke(SignalingState);
        }

        private void HandleIceCandidateError(RTCPeerConnectionIceErrorEvent e)
        {
            using var _ = e;
            OnIceCandidateError?.Invoke(new RTCIceCandidateError
            {
                Address = e.Address,
                Port = e.Port,
                ErrorCode = e.ErrorCode,
                ErrorText = e.ErrorText,
                Url = e.Url,
            });
        }

        private void HandleNegotiationNeeded(Event e)
        {
            using var _ = e;
            OnNegotiationNeeded?.Invoke();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _pollCts?.Cancel(); } catch { }
            try { _pollCts?.Dispose(); } catch { }
            NativeConnection.OnIceCandidate -= HandleIceCandidate;
            NativeConnection.OnIceCandidateError -= HandleIceCandidateError;
            NativeConnection.OnDataChannel -= HandleDataChannel;
            NativeConnection.OnTrack -= HandleTrack;
            NativeConnection.OnConnectionStateChange -= HandleConnectionStateChange;
            NativeConnection.OnSignalingStateChange -= HandleSignalingStateChange;
            NativeConnection.OnIceConnectionStateChange -= HandleIceConnectionStateChange;
            NativeConnection.OnIceGatheringStateChange -= HandleIceGatheringStateChange;
            NativeConnection.OnNegotiationNeeded -= HandleNegotiationNeeded;
            Close();
            if (_leaving is not { IsCompleted: false }) NativeConnection.Dispose(); // else LeaveAsync does it
        }
    }
}
