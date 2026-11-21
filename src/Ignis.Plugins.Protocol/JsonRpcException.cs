namespace Ignis.Plugins.Protocol;

/// <summary>
/// A JSON-RPC error response, on either side: thrown by <see cref="JsonRpcConnection.RequestAsync{TParams, TResult}"/>
/// when the other end answered with an error, and recognised in a request handler to answer with that code.
/// </summary>
public sealed class JsonRpcException(int code, string message) : Exception(message)
{
    /// <summary>The JSON-RPC error code (see <see cref="ProtocolInfo"/>).</summary>
    public int Code { get; } = code;
}
