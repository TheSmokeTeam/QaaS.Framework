namespace QaaS.Framework.Protocols.Utils.PacketUtils;

/// <summary>Duplex channel for a single tool. EOF on stdin instructs the remote shell to stop its own child.</summary>
internal interface IPacketCommand : IDisposable
{
    /// <summary>Receives tool settings, staged capture bytes and the replay instruction.</summary>
    Stream Input { get; }

    /// <summary>Provides the staging acknowledgement or the binary capture stream.</summary>
    Stream Output { get; }

    /// <summary>Indicates that the remote command has not reported an exit.</summary>
    bool Active { get; }

    /// <summary>Releases a pending capture read without disconnecting the SSH channel.</summary>
    void InterruptRead();

    /// <summary>Unblocks a pending transfer when its deadline expires or the action is cancelled.</summary>
    void Interrupt();

    /// <summary>Waits for exit and reads text counters only when the sender requests them.</summary>
    (string Output, string Error, int Status) Finish(
        TimeSpan timeout,
        CancellationToken token,
        bool readOutput = false
    );
}
