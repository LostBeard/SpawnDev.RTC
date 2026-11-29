namespace SpawnDev.RTC
{
    /// <summary>
    /// A certificate fingerprint in canonical form: the hash algorithm name in lower case as SDP
    /// names it (for example "sha-256") and the digest in lower-case hex with no colons.
    /// </summary>
    public sealed record RTCCertificateFingerprint(string Algorithm, string Hex)
    {
        /// <summary>
        /// Builds the canonical form from an SDP-style fingerprint ("sha-256", "AB:CD:...").
        /// </summary>
        public static RTCCertificateFingerprint FromSdpForm(string algorithm, string value)
        {
            if (string.IsNullOrWhiteSpace(algorithm)) throw new ArgumentException("Fingerprint algorithm is empty.", nameof(algorithm));
            if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException("Fingerprint value is empty.", nameof(value));
            var hex = value.Trim().Replace(":", "").ToLowerInvariant();
            foreach (var c in hex)
            {
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))
                    throw new FormatException($"Fingerprint value '{value}' is not hex.");
            }
            if (hex.Length == 0 || hex.Length % 2 != 0) throw new FormatException($"Fingerprint value '{value}' has an odd or empty digest.");
            return new RTCCertificateFingerprint(algorithm.Trim().ToLowerInvariant(), hex);
        }

        /// <inheritdoc/>
        public override string ToString() => $"{Algorithm} {Hex}";
    }

    /// <summary>
    /// The DTLS certificate fingerprints of one peer connection, as the DTLS layer verified them.
    /// <see cref="Local"/> is this side's certificate and <see cref="Remote"/> is the certificate the
    /// remote peer actually presented in the handshake. Both are fixed for the life of the connection:
    /// a later renegotiation does not change them. This is what application-level authentication
    /// binds to (SpawnDev.Swarm's handshake signs both), because a man in the middle terminates DTLS
    /// separately on each side and so the two sides see different values.
    /// </summary>
    public sealed record RTCDtlsFingerprints(RTCCertificateFingerprint Local, RTCCertificateFingerprint Remote);
}
