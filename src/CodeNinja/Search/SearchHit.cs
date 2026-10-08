namespace CodeNinja.Search;

/// <summary>
///     A single search result entry with normalized absolute path, 1-based line number, and line content.
/// </summary>
public sealed record SearchHit(
    string FilePath,
    int LineNumber,
    string LineContent)
{
    /// <summary>
    ///     Formats the hit in standard Grep style: <c>{FilePath}:{LineNumber}:{LineContent}</c>.
    /// </summary>
    public override string ToString()
    {
        return $"{FilePath}:{LineNumber}:{LineContent}";
    }
}

/// <summary>
///     Exception thrown when search backend operations fail.
/// </summary>
public sealed class SearchException(string message) : Exception(message);