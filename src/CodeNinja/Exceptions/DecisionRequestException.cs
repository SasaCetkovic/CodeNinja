namespace CodeNinja.Exceptions;

/// <summary>
///     A decision request that breaks the request limits and cannot be repaired by truncation.
/// </summary>
public sealed class DecisionRequestException : Exception
{
    public DecisionRequestException(string message) : base(message)
    {
    }
}
