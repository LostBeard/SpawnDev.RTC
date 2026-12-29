namespace SpawnDev.RTC
{
    /// <summary>For signaling that carries one complete description (no trickle ICE), as a tracker's does.</summary>
    public static class RTCGathering
    {
        // Further addresses (a second network, a second relay) come within this time after the last one.
        private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(500);

        /// <summary>
        /// Waits after <c>SetLocalDescription</c> until the local description has the ICE candidates it needs, and returns its SDP. That is when the
        /// gathering is complete, or when the kind of candidate that <paramref name="config"/> can give is there ("relay" with a TURN server, "srflx" with
        /// a STUN server) and no other came for half a second. The browser alone cannot be waited for: Safari on an iPhone had all candidates after 0.16 s
        /// and was still not "complete" after 40 s, because one of two TURN addresses did not answer (2026-12-29).
        /// </summary>
        /// <param name="pc">The connection.</param>
        /// <param name="config">The config the connection was made with.</param>
        /// <param name="limit">The longest wait. Default 5 s. Then the SDP is returned with what there is.</param>
        /// <param name="ct">Ends the wait with an <see cref="OperationCanceledException"/>.</param>
        public static async Task<string?> WaitForCandidatesAsync(this IRTCPeerConnection pc, RTCPeerConnectionConfig? config, TimeSpan? limit = null, CancellationToken ct = default)
        {
            var urls = config?.IceServers?.SelectMany(s => s.Urls).ToArray() ?? Array.Empty<string>();
            var needed = urls.Any(u => u.StartsWith("turn", StringComparison.OrdinalIgnoreCase)) ? " typ relay" : urls.Length > 0 ? " typ srflx" : null;
            var end = Environment.TickCount64 + (long)(limit ?? TimeSpan.FromSeconds(5)).TotalMilliseconds;
            var changed = new SemaphoreSlim(0);
            void OnState(string _) => changed.Release();
            void OnCandidate(RTCIceCandidateInit _) => changed.Release();
            pc.OnIceGatheringStateChange += OnState;
            pc.OnIceCandidate += OnCandidate;
            try
            {
                while (pc.IceGatheringState != "complete")
                {
                    var left = TimeSpan.FromMilliseconds(Math.Max(0, end - Environment.TickCount64));
                    var enough = needed != null && pc.LocalDescription?.Sdp?.Contains(needed, StringComparison.Ordinal) == true;
                    if (!await changed.WaitAsync(enough && Settle < left ? Settle : left, ct).ConfigureAwait(false)) break;
                }
            }
            finally
            {
                pc.OnIceGatheringStateChange -= OnState;
                pc.OnIceCandidate -= OnCandidate;
            }
            return pc.LocalDescription?.Sdp;
        }
    }
}
