namespace CodeNinja.Exceptions;

// Omit the "error:" prefix because LspManager adds it.
public sealed class LspException(string message) : Exception(message);
