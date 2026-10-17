namespace CodeNinja.Exceptions;

/// <summary>
///     Exception thrown when search backend operations fail.
/// </summary>
public sealed class SearchException(string message) : Exception(message);
