using System.Text.Json.Serialization;

namespace QaaS.Framework.SDK.Session.MetaDataObjects;

/// <summary>
/// Describes the capture metadata associated with a raw network packet.
/// </summary>
/// <qaas-docs group="Framework APIs" subgroup="Packet metadata" />
public record Packet
{
    /// <summary>
    /// Zero-based position in the capture, or in the selected generator output across files after filtering and skipping.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? SequenceIndex { get; init; }

    /// <summary>
    /// UTC capture time. Replay confirmation is stored separately on the session item.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? TimestampUtc { get; init; }

    /// <summary>
    /// Number of bytes captured for this packet.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? CapturedLength { get; init; }

    /// <summary>
    /// Original packet length before capture truncation.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? OriginalLength { get; init; }

    /// <summary>
    /// Capture link-layer type, when the source exposes it.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LinkType { get; init; }

    /// <summary>
    /// Decoded header fields and capture precision. The timestamp_nanoseconds field preserves the exact fractional second.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IDictionary<string, string>? ProtocolMetadata { get; init; }
}
