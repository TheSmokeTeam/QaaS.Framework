using System.Text.Json.Serialization;

namespace QaaS.Framework.SDK.Session.MetaDataObjects;

/// <summary>
/// Describes the capture metadata associated with a raw network packet.
/// </summary>
/// <qaas-docs group="Framework APIs" subgroup="Packet metadata" />
public record Packet
{
    /// <summary>
    /// Zero-based packet position in the capture or replay stream.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? SequenceIndex { get; init; }

    /// <summary>
    /// Timestamp recorded by the capture source, in UTC.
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
    /// Optional protocol metadata supplied by the capture source.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IDictionary<string, string>? ProtocolMetadata { get; init; }
}
