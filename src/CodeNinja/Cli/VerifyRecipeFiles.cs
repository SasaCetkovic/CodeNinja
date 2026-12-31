using System.IO.Enumeration;

namespace CodeNinja.Cli;

// A root-relative glob consumes one path segment at a time. Keep only the reachable
// positions, so repeated ** cannot produce exponential backtracking. An empty frontier
// also tells discovery not to inspect unrelated trees (including live output links).
internal sealed class VerifyRecipeFiles
{
    private sealed class Pattern(string path)
    {
        internal string Path { get; } = path;
        internal string[] Parts { get; } = path.Split('/');
        internal bool Literal { get; } = !VerifyRecipeSettings.IsPattern(path);
    }

    private static readonly VerifyRecipeFiles _empty = new();
    private readonly HashSet<(Pattern Pattern, int Index)> _next = [];
    private readonly List<Pattern> _hits = [];
    internal bool Matched => _hits.Count != 0;
    internal bool Literal => _hits.Any(p => p.Literal);
    internal bool Named { get; private set; }
    internal bool CanDescend => _next.Count != 0;

    private VerifyRecipeFiles() { }

    internal VerifyRecipeFiles(IReadOnlyList<string> patterns)
    {
        if (patterns.Count > 64) throw new IOException("Too many Verify recipe paths.");
        foreach (var path in patterns)
        {
            if (!VerifyRecipeSettings.IsPortablePattern(path)) throw new IOException("Unsafe Verify recipe path.");
            Add(new Pattern(path), 0);
        }
    }

    private void Add(Pattern pattern, int index)
    {
        while (index < pattern.Parts.Length)
        {
            if (!_next.Add((pattern, index)) || pattern.Parts[index] != "**") return;
            index++; // **/ may consume zero directories.
        }
        _hits.Add(pattern);
    }

    internal VerifyRecipeFiles Child(string name, bool checkAliases = true)
    {
        if (_next.Count == 0) return _empty;
        var child = new VerifyRecipeFiles();
        foreach (var (pattern, index) in _next)
        {
            var part = pattern.Parts[index];
            if (part == "**") child.Add(pattern, index);
            else if (FileSystemName.MatchesSimpleExpression(part, name, ignoreCase: false))
            {
                child.Named |= part == name;
                child.Add(pattern, index + 1);
            }
            else if (checkAliases && pattern.Literal && CheckpointNames.Alias(part).Equals(CheckpointNames.Alias(name), StringComparison.OrdinalIgnoreCase))
                throw new IOException("Verify encountered an alias of a declared path.");
        }
        return child;
    }

    internal void NoteMatches(HashSet<string> required)
    {
        foreach (var pattern in _hits) required.Remove(pattern.Path);
    }
}
