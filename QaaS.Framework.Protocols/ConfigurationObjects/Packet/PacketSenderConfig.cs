using System.ComponentModel;
using System.ComponentModel.DataAnnotations;

namespace QaaS.Framework.Protocols.ConfigurationObjects.Packet;

/// <summary>
/// Packet replay configuration for a remote bench.
/// </summary>
/// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
public record PacketSenderConfig : PacketBenchConfig, ISenderConfig
{
    /// <summary>Network interface on the remote bench used by tcpreplay.</summary>
    [Required, Description("Network interface on the remote bench used by tcpreplay")]
    public string TransmitInterface { get; init; } = string.Empty;

    /// <summary>Requested replay rate in packets per second.</summary>
    [Range(1, int.MaxValue), Description("Requested replay rate in packets per second")]
    public int ReplayRatePacketsPerSecond { get; init; }

    /// <summary>Pause in milliseconds between packet replay bursts.</summary>
    [Range(0, int.MaxValue), DefaultValue(0), Description("Pause in milliseconds between packet replay bursts")]
    public int BurstPauseMs { get; init; }

    /// <summary>Optional total number of packets to replay in one connected publisher action.</summary>
    [Range(1, int.MaxValue), Description("Optional total number of packets to replay in one connected publisher action")]
    public int? PacketCount { get; init; }

    /// <summary>Optional maximum replay duration in seconds for one connected publisher action.</summary>
    [Range(1, int.MaxValue), Description("Optional maximum replay duration in seconds for one connected publisher action")]
    public int? DurationSeconds { get; init; }
}
