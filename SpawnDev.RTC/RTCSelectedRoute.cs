namespace SpawnDev.RTC
{
    /// <summary>
    /// The ICE candidate pair a connection is using: how its data actually travels. See
    /// <see cref="IRTCPeerConnection.GetSelectedRouteAsync"/>.
    /// </summary>
    /// <param name="LocalType">This side's candidate type: "host", "srflx" (address seen by a STUN server), "prflx" (learned from a check) or "relay" (a TURN allocation).</param>
    /// <param name="RemoteType">The remote side's candidate type, same values.</param>
    /// <param name="Protocol">"udp" or "tcp", when known.</param>
    /// <param name="LocalAddress">This side's candidate address, when known.</param>
    /// <param name="RemoteAddress">The remote candidate's address, when known.</param>
    public sealed record RTCSelectedRoute(string LocalType, string RemoteType, string? Protocol, string? LocalAddress, string? RemoteAddress)
    {
        /// <summary>
        /// True when either end of the pair is known to be a TURN relay: the data goes through a TURN server. False is THIS SIDE'S
        /// VIEW only: a remote that sends through its relay can appear here as a plain "prflx" candidate, so compare both ends
        /// before calling a connection direct. A "srflx" <see cref="LocalType"/> on both ends is direct.
        /// </summary>
        public bool IsRelayed => LocalType == "relay" || RemoteType == "relay";

        /// <summary>"direct" or "relayed", with the pair, e.g. "direct (srflx - host, udp)".</summary>
        public override string ToString() => $"{(IsRelayed ? "relayed" : "direct")} ({LocalType} - {RemoteType}{(Protocol != null ? ", " + Protocol : "")})";
    }
}
