using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using QaaS.Framework.Configurations.CustomValidationAttributes;

namespace QaaS.Framework.Protocols.ConfigurationObjects.Packet;

/// <summary>Captures packets with dumpcap.</summary>
/// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
public record PacketReaderConfig : BasePacketConfig, IReaderConfig
{
    [Required, Description("Network interface to capture from")]
    public string CaptureInterface { get; set; } = string.Empty;

    [RequiredOrNullBasedOnOtherFieldsConfiguration([nameof(CaptureInterface)], true),
     Description("Path or command name of dumpcap on the bench"), DefaultValue("dumpcap")]
    public string DumpcapPath { get; set; } = "dumpcap";

    [Description("BPF filter applied during capture"), DefaultValue(null)]
    public string? BpfFilter { get; set; }

    [RequiredIfAny(nameof(CaptureDurationSeconds), [null]), Range(1, int.MaxValue), DefaultValue(null),
     Description("Stop after this many matching packets or when CaptureDurationSeconds expires, whichever comes first")]
    public int? CapturePacketCount { get; set; }

    [Range(1, int.MaxValue), Description("Maximum capture time in seconds"), DefaultValue(null)]
    public int? CaptureDurationSeconds { get; set; }
}
