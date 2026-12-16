namespace QaaS.Framework.Protocols.Protocols;

/// <summary>Supplies two positional arguments to a Temporal activity without unpacking ordinary array bodies.</summary>
/// <param name="Input">The primary body recorded in session evidence.</param>
/// <param name="Configuration">The second argument shared across the action's inputs.</param>
public sealed record TemporalActivityArguments(object? Input, object? Configuration);
