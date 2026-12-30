using QaaS.Framework.Protocols.Utils.PacketUtils;

namespace QaaS.Framework.Protocols.Tests.ProtocolsTests;

/// <summary>A duplex command with independently controlled data, EOF and exit status.</summary>
internal sealed class PacketTestCommand(Stream output) : IPacketCommand
{
    public Stream Input { get; } = new MemoryStream();
    public Stream Output => output;
    public bool Active { get; set; } = true;
    internal TimeSpan FinishTimeout { get; private set; }
    internal bool Interrupted { get; private set; }
    internal bool Disposed { get; private set; }
    internal Action? OnInterrupt { get; init; }
    internal Func<(string Output, string Error, int Status)> Exit { get; init; } =
        () => ("", "", 0);

    public void InterruptRead() => Interrupt();

    public void Interrupt()
    {
        Interrupted = true;
        OnInterrupt?.Invoke();
    }

    public (string Output, string Error, int Status) Finish(
        TimeSpan timeout,
        CancellationToken token,
        bool readOutput = false
    )
    {
        token.ThrowIfCancellationRequested();
        FinishTimeout = timeout;
        return Exit();
    }

    public void Dispose()
    {
        Disposed = true;
        Input.Dispose();
        Output.Dispose();
    }
}
