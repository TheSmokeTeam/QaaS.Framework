namespace QaaS.Framework.SDK.Session.MetaDataObjects;

/// <summary>Identifies a standalone activity execution in the transaction's configured namespace.</summary>
/// <param name="ActivityId">The client-generated activity ID assigned to this input invocation.</param>
/// <param name="RunId">The execution run ID returned by Temporal when available.</param>
public record Temporal(string ActivityId, string? RunId);
