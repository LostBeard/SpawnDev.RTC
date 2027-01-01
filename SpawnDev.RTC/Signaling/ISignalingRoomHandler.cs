namespace SpawnDev.RTC.Signaling;

/// <summary>
/// Consumer-supplied hook set for one signaling room. An <see cref="ISignalingClient"/>
/// calls into this handler to generate offers, respond to remote offers, and route
/// answers back to the peers that produced the original offer. Implementations own
/// the actual <c>RTCPeerConnection</c> instances and the offer-id → peer mapping.
/// </summary>
public interface ISignalingRoomHandler
{
    /// <summary>
    /// Produce up to <paramref name="count"/> offers for the next announce. Return fewer
    /// if some fail; the client sends whatever is returned. Implementations must remember
    /// the offer-id they generate so they can correlate a later
    /// <see cref="HandleAnswerAsync"/> back to the originating peer connection.
    /// </summary>
    Task<IReadOnlyList<SignalingOffer>> CreateOffersAsync(int count, CancellationToken ct);

    /// <summary>
    /// A remote peer has sent us an offer. Return the SDP of the answer to send back,
    /// or <c>null</c> to drop the offer. The client forwards the answer to the tracker
    /// with the original <paramref name="offerId"/> so the remote peer can correlate.
    /// </summary>
    Task<string?> HandleOfferAsync(byte[] remotePeerId, byte[] offerId, string offerSdp, CancellationToken ct);

    /// <summary>
    /// A remote peer has answered one of our offers identified by <paramref name="offerId"/>.
    /// Implementations look up the pending peer connection, apply the answer, and wire up
    /// any data/media channels the caller expects.
    /// </summary>
    Task HandleAnswerAsync(byte[] remotePeerId, byte[] offerId, string answerSdp, CancellationToken ct);

    /// <summary>
    /// How many of the <paramref name="others"/> peers that the tracker counts in the room are still to be reached. While it is more than 0, the client asks the tracker
    /// again after about 8, 16 and 30 seconds, and not only with the next regular announce. 0, the default: no hurry.
    /// </summary>
    int Missing(int others) => 0;

    /// <summary>True: the tracker is asked to say when a peer's connection to it ends (<see cref="PeerGone"/>). Only SpawnDev.RTC.Server does.</summary>
    bool WantsPeerGone => false;

    /// <summary>
    /// The connection of this peer to the tracker has ended: its page was closed, most likely. Only a hint: a peer can lose the tracker and still be
    /// connected to this one, and a tracker can say anything. Ask the peer itself before you give it up.
    /// </summary>
    void PeerGone(byte[] remotePeerId) { }
}
