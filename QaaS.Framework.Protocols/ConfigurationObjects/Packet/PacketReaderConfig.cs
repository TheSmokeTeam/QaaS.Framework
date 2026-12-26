using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using QaaS.Framework.Configurations.CustomValidationAttributes;

namespace QaaS.Framework.Protocols.ConfigurationObjects.Packet;

/// <summary>Captures packets with dumpcap.</summary>
/// <remarks>Set TimeoutMs on the consumer longer than the capture duration to allow a normal zero-match result.</remarks>
/// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
public record PacketReaderConfig : BasePacketConfig, IReaderConfig
{
    /// <summary>Bench network interface passed to dumpcap.</summary>
    [Required, Description("Network interface to capture from")]
    public string CaptureInterface { get; set; } = string.Empty;

    /// <summary>Executable path or name resolved by the bench account. Defaults to dumpcap.</summary>
    [
        RequiredOrNullBasedOnOtherFieldsConfiguration([nameof(CaptureInterface)], true),
        Description("Path or command name of dumpcap on the bench"),
        DefaultValue("dumpcap")
    ]
    public string DumpcapPath { get; set; } = "dumpcap";

    /// <summary>Optional capture filter. Only matching frames count toward the capture limit.</summary>
    [Description("BPF filter applied during capture"), DefaultValue(null)]
    public string? BpfFilter { get; set; }

    /// <summary>Stops after this many matching frames. Required unless a duration is supplied.</summary>
    [
        RequiredIfAny(nameof(CaptureDurationSeconds), [null]),
        Range(1, int.MaxValue),
        DefaultValue(null),
        Description(
            "Stop after this many matching packets or when CaptureDurationSeconds expires, whichever comes first"
        )
    ]
    public int? CapturePacketCount { get; set; }

    /// <summary>Stops capture after this many seconds, even with no matches. The first configured stop condition wins.</summary>
    [Range(1, int.MaxValue), Description("Maximum capture time in seconds"), DefaultValue(null)]
    public int? CaptureDurationSeconds { get; set; }
}
