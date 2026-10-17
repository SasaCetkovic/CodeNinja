namespace CodeNinja.Exceptions;

/// <summary>A JSON-RPC error the peer answered one of our requests with.</summary>
public sealed class JsonRpcException(int code, string message) : Exception(message)
{
    public const int MethodNotFound = -32601;
    public const int InternalError = -32603;
    public const int ContentModified = -32801;
    public const int ServerCancelled = -32802;

    public int Code { get; } = code;
}
