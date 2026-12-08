using QaaS.Framework.SDK.Session.DataObjects;
using QaaS.Framework.Serialization;

namespace QaaS.Framework.Protocols.Protocols;

public interface IAsyncTransactor
{
    SerializationType? GetInputCommunicationSerializationType();

    SerializationType? GetOutputCommunicationSerializationType();

    Task<Tuple<DetailedData<object>, DetailedData<object>?>> TransactAsync(
        Data<object> dataToSend,
        CancellationToken cancellationToken = default
    );
}
