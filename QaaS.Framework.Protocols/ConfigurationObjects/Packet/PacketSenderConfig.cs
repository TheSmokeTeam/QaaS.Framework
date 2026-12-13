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
}
