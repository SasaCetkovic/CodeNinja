namespace CodeNinja.Exceptions;

/// <summary>A failure the <c>LSP</c> tool reports as one <c>error:</c> line; the message is that line without the prefix.</summary>
public sealed class LspException(string message) : Exception(message);
