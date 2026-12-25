namespace CodeNinja.Search;

// Grep locations use absolute paths and one-based line numbers.
public sealed record SearchHit(string FilePath, int LineNumber, string LineContent)
{
    public override string ToString()
    {
        return $"{FilePath}:{LineNumber}:{LineContent}";
    }
}
