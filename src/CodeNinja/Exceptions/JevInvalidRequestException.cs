namespace CodeNinja.Exceptions;

/// <summary>
///     A request that breaks Jev's limits and cannot be repaired by truncation.
/// </summary>
public sealed class JevInvalidRequestException : Exception
{
    public JevInvalidRequestException(string message) : base(message)
    {
    }
}
