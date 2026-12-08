namespace QaaS.Framework.Protocols.Protocols;

public interface IAsyncConnectable
{
    Task ConnectAsync(CancellationToken cancellationToken = default);

    Task DisconnectAsync(CancellationToken cancellationToken = default);
}
