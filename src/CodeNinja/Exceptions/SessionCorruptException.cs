namespace CodeNinja.Exceptions;

/// <summary>
///     The session file cannot be loaded (an unparseable or inconsistent line before the tail).
/// </summary>
public sealed class SessionCorruptException(string path, int lineNumber, string reason)
    : Exception($"session file corrupt: {path}: line {lineNumber}: {reason}")
{
    public string FilePath { get; } = path;
    public int LineNumber { get; } = lineNumber;
}
