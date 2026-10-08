using CodeNinja.Config;

namespace CodeNinja.CodeIntel;

/// <summary>A rendered definition and its graph rank. Locations use SymbolDefinition's UTF-16 ranges.</summary>
public sealed record RepoMapEntry(SymbolDefinition Definition, string RelativePath, double Rank);

/// <summary>
///     Immutable, shareable session map. Text includes all map formatting, heading included. Its size is
///     <see cref="EstimatedTokens" />, CodeNinja's model-independent estimate of the text alone (<see cref="TokenEstimator" />),
///     not exact provider tokenization; the blank-line separator that joins it to the system message is not counted.
/// </summary>
public sealed class RepoMapSnapshot
{
    internal RepoMapSnapshot(string text, IEnumerable<RepoMapEntry> entries)
    {
        Text = text;
        Entries = Array.AsReadOnly(entries.ToArray());
    }

    public static RepoMapSnapshot Empty { get; } = new(string.Empty, []);

    public string Text { get; }
    public IReadOnlyList<RepoMapEntry> Entries { get; }

    /// <summary>The estimated tokens of <see cref="Text" />; 0 for <see cref="Empty" />.</summary>
    public int EstimatedTokens => TokenEstimator.Estimate(Text);
}