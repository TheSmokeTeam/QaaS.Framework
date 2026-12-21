using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using QaaS.Framework.Configurations.CustomValidationAttributes;

namespace QaaS.Framework.Protocols.ConfigurationObjects.Packet;

/// <summary>Replays packets with tcpreplay.</summary>
/// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
public record PacketSenderConfig : BasePacketConfig, ISenderConfig
{
    [Required, Description("Network interface to transmit through")]
    public string TransmitInterface { get; set; } = string.Empty;

    [RequiredOrNullBasedOnOtherFieldsConfiguration([nameof(TransmitInterface)], true),
     Description("Path or command name of tcpreplay on the bench"), DefaultValue("tcpreplay")]
    public string TcpreplayPath { get; set; } = "tcpreplay";

    [RequiredOrNullBasedOnOtherFieldsConfiguration([nameof(TransmitInterface)], true), DefaultValue("/tmp/qaas"),
     Description("Directory for temporary replay files on the bench. Use an absolute Windows path on Windows")]
    public string RemoteTempDirectory { get; set; } = "/tmp/qaas";

    [Required, Range(1, int.MaxValue), Description("Replay rate in packets per second")]
    public int ReplayRatePacketsPerSecond { get; set; }

    [Range(0, int.MaxValue), Description("Minimum pause in milliseconds between bursts"), DefaultValue(0)]
    public int BurstPauseMs { get; set; } = 0;

    [Range(1, int.MaxValue), Description("Maximum packets to replay across all iterations"), DefaultValue(null)]
    public int? ReplayPacketCount { get; set; }

    [Range(1, int.MaxValue), DefaultValue(null),
     Description("Maximum replay time in seconds from the first transmission, including pauses between bursts")]
    public int? ReplayDurationSeconds { get; set; }
}
