using QaaS.Framework.SDK.Extensions;
using QaaS.Framework.SDK.Session.DataObjects;

namespace QaaS.Framework.Protocols.Protocols;

internal static class BinaryPayloadExtensions
{
    // Avoid a temporary Data<byte[]> wrapper on the hot path. Delegate other values
    // to the SDK to retain its null handling and invalid-cast diagnostics.
    internal static byte[]? GetByteBody(this Data<object> data) =>
        data.Body as byte[] ?? data.CastObjectData<byte[]>().Body;
}
