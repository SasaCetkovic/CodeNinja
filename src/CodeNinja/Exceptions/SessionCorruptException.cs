namespace CodeNinja.Exceptions;

public sealed class SessionCorruptException(string path, int lineNumber, string reason)
    : Exception($"session file corrupt: {path}: line {lineNumber}: {reason}")
{
    public string FilePath { get; } = path;
    public int LineNumber { get; } = lineNumber;
}
