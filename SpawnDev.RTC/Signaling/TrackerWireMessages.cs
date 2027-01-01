using System.Text.Json.Serialization;

namespace SpawnDev.RTC.Signaling;

/// <summary>
/// Announce message sent to a WebTorrent-protocol tracker. Binary-string fields
/// (<c>info_hash</c>, <c>peer_id</c>, <c>offer_id</c>) use latin1 char-per-byte encoding -
/// see <see cref="BinaryJsonSerializer"/> for the escaping rules.
/// </summary>
internal sealed class TrackerAnnounceMessage
{
    [JsonPropertyName("action")] public string Action { get; set; } = "announce";
    [JsonPropertyName("info_hash")] public string InfoHash { get; set; } = "";
    [JsonPropertyName("peer_id")] public string PeerId { get; set; } = "";
    [JsonPropertyName("uploaded")] public long Uploaded { get; set; }
    [JsonPropertyName("downloaded")] public long Downloaded { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("left")] public long? Left { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("event")] public string? Event { get; set; }

    [JsonPropertyName("numwant")] public int NumWant { get; set; } = 10;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("offers")] public TrackerOffer[]? Offers { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("trackerid")] public string? TrackerId { get; set; }

    /// <summary>This client wants to hear when a peer's socket ends. Other trackers do not know the field.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("peer_gone")] public bool? PeerGone { get; set; }
}

/// <summary>One offer of an announce.</summary>
internal sealed class TrackerOffer
{
    [JsonPropertyName("offer")] public TrackerSdp? Offer { get; set; }
    [JsonPropertyName("offer_id")] public string OfferId { get; set; } = "";
}

/// <summary>A session description in a tracker message.</summary>
internal sealed class TrackerSdp
{
    [JsonPropertyName("type")] public string Type { get; set; } = "";
    [JsonPropertyName("sdp")] public string Sdp { get; set; } = "";
}

/// <summary>Asks the tracker for TURN credentials.</summary>
internal sealed class TurnCredentialsRequest
{
    [JsonPropertyName("action")] public string Action { get; set; } = "turn_credentials";
}

/// <summary>
/// The JSON code of every message this library sends, generated at compile time. 🔴 No reflection for these: in a published browser app the
/// trimmer removes properties that only reflection reads, and the tracker then gets empty messages. A new message type belongs in this list.
/// </summary>
[JsonSerializable(typeof(TrackerAnnounceMessage))]
[JsonSerializable(typeof(TrackerAnswerMessage))]
[JsonSerializable(typeof(TurnCredentialsRequest))]
internal sealed partial class TrackerJsonContext : JsonSerializerContext;

/// <summary>Answer message routed back to the peer that made the original offer.</summary>
internal sealed class TrackerAnswerMessage
{
    [JsonPropertyName("action")] public string Action { get; set; } = "announce";
    [JsonPropertyName("info_hash")] public string InfoHash { get; set; } = "";
    [JsonPropertyName("peer_id")] public string PeerId { get; set; } = "";
    [JsonPropertyName("to_peer_id")] public string ToPeerId { get; set; } = "";
    [JsonPropertyName("answer")] public TrackerSdp? Answer { get; set; }
    [JsonPropertyName("offer_id")] public string OfferId { get; set; } = "";

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("trackerid")] public string? TrackerId { get; set; }
}
