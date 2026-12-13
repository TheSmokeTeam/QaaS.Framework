using System.ComponentModel;
using System.ComponentModel.DataAnnotations;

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
    [Range(1, int.MaxValue), Description("Stop after this many captured packets")]
    public int? CapturePacketCount { get; init; }

    /// <summary>Stops capture after this many seconds.</summary>
    [Range(1, int.MaxValue), Description("Stop after this many seconds")]
    public int? CaptureDurationSeconds { get; init; }

    /// <summary>Validates the capture interface and stop condition.</summary>
    /// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
    public override IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        foreach (var result in base.Validate(validationContext))
            yield return result;

        if (CapturePacketCount is null && CaptureDurationSeconds is null)
            yield return new ValidationResult(
                "Configure CapturePacketCount or CaptureDurationSeconds for the remote capture.",
                [nameof(CapturePacketCount), nameof(CaptureDurationSeconds)]);
    }
}
