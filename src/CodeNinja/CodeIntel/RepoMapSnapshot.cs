namespace CodeNinja.CodeIntel;

/// <summary>A rendered definition and its graph rank. Locations use SymbolDefinition's UTF-16 ranges.</summary>
public sealed record RepoMapEntry(SymbolDefinition Definition, string RelativePath, double Rank);

/// <summary>
/// Immutable, shareable session map. Text includes all map formatting; its conservative token bound is
/// its UTF-8 byte count plus the two-byte blank-line separator used when appending it to a prefix.
/// This is a reproducible model-independent bound, not exact provider tokenization.
/// </summary>
public sealed class RepoMapSnapshot
{
    public static RepoMapSnapshot Empty { get; } = new(string.Empty, []);

    internal RepoMapSnapshot(string text, IEnumerable<RepoMapEntry> entries)
    {
        Text = text;
        Entries = Array.AsReadOnly(entries.ToArray());
    }

    public string Text { get; }
    public IReadOnlyList<RepoMapEntry> Entries { get; }
    public int TokenUpperBound => Text.Length == 0 ? 0 : System.Text.Encoding.UTF8.GetByteCount(Text) + 2;
}
