namespace QaaS.Framework.SDK.Session.MetaDataObjects;

/// <summary>Identifies a standalone activity execution in its Temporal namespace.</summary>
public record Temporal(string ActivityId, string? RunId);
