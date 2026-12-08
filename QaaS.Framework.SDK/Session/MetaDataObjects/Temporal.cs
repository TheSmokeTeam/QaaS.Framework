namespace QaaS.Framework.SDK.Session.MetaDataObjects;

public record Temporal
{
    public string ActivityId { get; init; } = string.Empty;

    public string? RunId { get; init; }
}
