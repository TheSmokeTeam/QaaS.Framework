using System.ComponentModel;
using System.ComponentModel.DataAnnotations;

namespace QaaS.Framework.Policies.ConfigurationObjects;

public record LoadBalancePolicyConfig : IPolicyConfig
{
    [Required, Range(1, double.MaxValue),
     Description($"The amount of actions to perform every `{nameof(TimeIntervalMs)}` milliseconds")]
    public double? Rate { get; set; }
    
    [Range(1, ulong.MaxValue), Description($"The time in milliseconds to perform `{nameof(Rate)}` actions in"),
     DefaultValue(1000)]
    public ulong TimeIntervalMs { get; set; } = 1000;

    [Range(1, int.MaxValue)]
    [Description(
        "Opt into fixed pacing with a bounded burst. This is the maximum number of overdue policy calls, including the current call, that may proceed together. Omit to keep the existing per-call delay."
    )]
    public int? MaxBurstSize { get; set; }
}