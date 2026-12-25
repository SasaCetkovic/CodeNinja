namespace CodeNinja.Exceptions;

public sealed class JsonRpcClosedException(string message) : IOException(message);
