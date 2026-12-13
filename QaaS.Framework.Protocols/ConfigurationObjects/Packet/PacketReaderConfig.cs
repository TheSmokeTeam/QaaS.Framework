using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using QaaS.Framework.Configurations.CustomValidationAttributes;

namespace QaaS.Framework.Protocols.ConfigurationObjects.Packet;

/// <summary>
/// Packet capture configuration for a remote bench.
/// </summary>
/// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
public record PacketReaderConfig : PacketBenchConfig, IReaderConfig
{
    /// <summary>Network interface on the remote bench used by dumpcap.</summary>
    [Required, Description("Network interface on the remote bench used by dumpcap")]
    public string CaptureInterface { get; init; } = string.Empty;

    /// <summary>BPF filter passed to dumpcap.</summary>
    [Description("BPF filter passed to dumpcap")]
    public string? BpfFilter { get; init; }

    /// <summary>Stops capture after this many packets.</summary>
    [RequiredIfAny(nameof(CaptureDurationSeconds), [null]),
     Range(1, int.MaxValue), Description("Stop after this many captured packets")]
    public int? CapturePacketCount { get; init; }

    /// <summary>Stops capture after this many seconds.</summary>
    [RequiredIfAny(nameof(CapturePacketCount), [null]),
     Range(1, int.MaxValue), Description("Stop after this many seconds")]
    public int? CaptureDurationSeconds { get; init; }
}
