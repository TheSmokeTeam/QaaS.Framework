using QaaS.Framework.SDK.Session.DataObjects;

namespace QaaS.Framework.Protocols.Protocols;

/// <summary>Optional chunk-sender capability for transports with an intentional bounded stop.</summary>
public interface IControlledChunkSender : IChunkSender
{
    /// <summary>Sends a chunk and reports the data actually accepted before a transport limit stopped it.</summary>
    ControlledChunkSendResult SendChunkWithControl(IEnumerable<Data<object>> chunkDataToSend);
}

/// <summary>Result of a controlled chunk send.</summary>
public sealed record ControlledChunkSendResult(
    IReadOnlyList<DetailedData<object>> SentData,
    bool ShouldStop);
