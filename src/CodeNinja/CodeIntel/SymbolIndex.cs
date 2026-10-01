namespace CodeNinja.CodeIntel;

/// <summary>A definition with binding-free name and declaration locations.</summary>
public sealed record SymbolDefinition(
    string FilePath, string Kind, string Name, SourceRange NameRange, SourceRange DeclarationRange)
{
    public int NameLine => NameRange.Start.Line + 1;
    public int StartLine => DeclarationRange.Start.Line + 1;
    public int EndLine => Math.Max(StartLine,
        DeclarationRange.End.Line + (DeclarationRange.End.Column == 0 ? 0 : 1));
}

/// <summary>Extracts definitions from current supplied files; file discovery belongs to the caller.</summary>
public sealed class SymbolIndex
{
    private readonly LanguageRegistry _registry;
    private readonly CodeParser _parser;

    public SymbolIndex(LanguageRegistry? registry = null, CodeParser? parser = null)
    {
        _registry = registry ?? LanguageRegistry.Default;
        _parser = parser ?? new CodeParser();
    }

    public bool SupportsPath(string path) => _registry.FindByPath(path) is not null;

    public IReadOnlyList<SymbolDefinition> Extract(string filePath, string source)
    {
        var language = _registry.FindByPath(filePath);
        if (language is null) return [];

        return _parser.Parse(language, source).Captures
            .Where(c => c.CaptureName.StartsWith("definition.", StringComparison.Ordinal))
            .GroupBy(c => (c.Name, c.NodeRange))
            .Select(group => group.OrderBy(c => c.CaptureName == "definition.method" ? 0 : 1)
                .ThenBy(c => c.CaptureName, StringComparer.Ordinal).First())
            .OrderBy(c => c.NodeRange.Start.Offset)
            .ThenBy(c => c.NameRange.Start.Offset)
            .ThenBy(c => c.NodeRange.End.Offset)
            .ThenBy(c => c.CaptureName, StringComparer.Ordinal)
            .Select(c => new SymbolDefinition(Path.GetFullPath(filePath), c.CaptureName["definition.".Length..],
                c.Name, c.NameRange, c.NodeRange))
            .ToArray();
    }

    public async Task<IReadOnlyList<SymbolDefinition>> ReadFileAsync(string filePath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!SupportsPath(filePath)) return [];
        var source = await File.ReadAllTextAsync(filePath, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var definitions = Extract(filePath, source);
        cancellationToken.ThrowIfCancellationRequested();
        return definitions;
    }

    /// <summary>Extracts definitions from every supplied file, skipping files that cannot be read.</summary>
    public async Task<IReadOnlyList<SymbolDefinition>> BuildAsync(IEnumerable<string> files, CancellationToken cancellationToken)
    {
        var definitions = new List<SymbolDefinition>();
        foreach (var path in files.Select(Path.GetFullPath).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                definitions.AddRange(await ReadFileAsync(path, cancellationToken).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A disappearing or unreadable file must not discard healthy definitions; parser faults still throw.
            }
        }
        return definitions;
    }
}
