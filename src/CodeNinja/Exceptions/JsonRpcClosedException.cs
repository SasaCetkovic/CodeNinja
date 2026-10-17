namespace CodeNinja.Exceptions;

/// <summary>The connection closed (the peer exited or ended its stream) before an answer came.</summary>
public sealed class JsonRpcClosedException(string message) : IOException(message);
