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
    [Required, Range(1, int.MaxValue), Description("Requested replay rate in packets per second")]
    public int ReplayRatePacketsPerSecond { get; init; }

    /// <summary>Minimum pause between consecutive packet bursts in milliseconds.</summary>
    [Range(0, int.MaxValue), DefaultValue(0), Description("Minimum milliseconds between bursts. Zero streams without an extra pause.")]
    public int BurstPauseMs { get; init; }

    /// <summary>Maximum number of frames to replay across all source passes.</summary>
    [Range(1, int.MaxValue), Description("Stop replay after this many frames, across all iterations")]
    public int? ReplayPacketCount { get; init; }

    /// <summary>Replay deadline from the first dispatch including subsequent burst pauses.</summary>
    [Range(1, int.MaxValue), Description("Stop replay after this many seconds or at ReplayPacketCount, whichever comes first")]
    public int? ReplayDurationSeconds { get; init; }

    /// <summary>Returns the maximum frames allowed by both the requested rate and the replay limits.</summary>
    /// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
    public long? GetReplayLimit()
    {
        if (ReplayDurationSeconds is not { } seconds) return ReplayPacketCount;
        var timed = (long)seconds * ReplayRatePacketsPerSecond;
        return ReplayPacketCount is { } count ? Math.Min(count, timed) : timed;
    }
}
