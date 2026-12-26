namespace QaaS.Framework.Protocols.Protocols.Packet;

/// <summary>Duplex channel for a single tool. EOF on stdin instructs the remote shell to stop its own child.</summary>
internal interface IPacketCommand : IDisposable
{
    Stream Input { get; }
    Stream Output { get; }
    bool Active { get; }
    void Interrupt();
    (string Output, string Error, int Status) Finish(
        TimeSpan timeout,
        CancellationToken token,
        bool readOutput = false
    );
}
