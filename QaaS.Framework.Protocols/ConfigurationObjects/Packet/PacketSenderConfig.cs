using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using QaaS.Framework.Configurations.CustomValidationAttributes;

namespace QaaS.Framework.Protocols.ConfigurationObjects.Packet;

/// <summary>Replays packets with tcpreplay.</summary>
/// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
public record PacketSenderConfig : BasePacketConfig, ISenderConfig
{
    /// <summary>Bench Ethernet interface used for replay.</summary>
    [Required, Description("Network interface to transmit through")]
    public string TransmitInterface { get; set; } = string.Empty;

    /// <summary>Executable path or name resolved by the bench account. Defaults to tcpreplay.</summary>
    [
        RequiredOrNullBasedOnOtherFieldsConfiguration([nameof(TransmitInterface)], true),
        Description("Path or command name of tcpreplay on the bench"),
        DefaultValue("tcpreplay")
    ]
    public string TcpreplayPath { get; set; } = "tcpreplay";

    /// <summary>Private staging location on the bench. Defaults to /tmp/qaas on Linux or the account’s temporary directory on Windows.</summary>
    [
        MinLength(1),
        RegularExpression(@"^\s*\S[\s\S]*$"),
        DefaultValue(null),
        Description(
            "Directory for temporary replay files. Defaults to /tmp/qaas on Linux and the SSH account's temporary directory on Windows"
        )
    ]
    public string? RemoteTempDirectory { get; set; }

    /// <summary>Paces individual frames across chunks. When omitted, tcpreplay uses recorded timing within each burst.</summary>
    [
        Range(1, int.MaxValue),
        DefaultValue(null),
        Description(
            "Replay rate in packets per second across chunks. When omitted, tcpreplay uses recorded timing within each burst"
        )
    ]
    public int? ReplayRatePacketsPerSecond { get; set; }

    /// <summary>Minimum milliseconds from confirmation to the next dispatch. Overlaps the packet interval.</summary>
    [
        Range(0, int.MaxValue),
        Description("Minimum pause in milliseconds between bursts"),
        DefaultValue(0)
    ]
    public int BurstPauseMs { get; set; } = 0;

    /// <summary>Maximum confirmed frames across all iterations. Does not create additional iterations.</summary>
    [
        Range(1, int.MaxValue),
        Description("Maximum packets to replay across all iterations"),
        DefaultValue(null)
    ]
    public int? ReplayPacketCount { get; set; }

    /// <summary>Maximum seconds from the first dispatch, including pauses and subsequent staging. The earlier stop condition wins.</summary>
    [
        Range(1, int.MaxValue),
        DefaultValue(null),
        Description(
            "Maximum replay time in seconds from the first dispatch, including pauses between bursts"
        )
    ]
    public int? ReplayDurationSeconds { get; set; }
}
