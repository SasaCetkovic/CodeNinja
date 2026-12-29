using System.Collections.Concurrent;

namespace CodeNinja.CodeIntel;

public sealed record SymbolDefinition(
    string FilePath,
    string Kind,
    string Name,
    SourceRange NameRange,
    SourceRange DeclarationRange)
{
    public int NameLine => NameRange.Start.Line + 1;
    public int StartLine => DeclarationRange.Start.Line + 1;

    public int EndLine => Math.Max(StartLine, DeclarationRange.End.Line + (DeclarationRange.End.Column == 0 ? 0 : 1));
}

public sealed class SymbolIndex
{
    // Coarse timestamps can hide a second write of the same length ("racy git").
    private static readonly TimeSpan _racyWindow = TimeSpan.FromSeconds(2);

    private readonly ConcurrentDictionary<string, CacheEntry> _cache = new(ProjectPaths.Comparer);

    private readonly CodeParser _parser = new();
    private readonly LanguageRegistry _registry = LanguageRegistry.Default;

    public bool SupportsPath(string path)
    {
        return _registry.FindByPath(path) is not null;
    }

    private IReadOnlyList<SymbolDefinition> Extract(string filePath, string source)
    {
        var language = _registry.FindByPath(filePath);

        if (language is null)
        {
            return [];
        }

        return ProjectDefinitions(filePath, _parser.Parse(language, source).Captures);
    }

    public static IReadOnlyList<SymbolDefinition> ProjectDefinitions(string filePath, IEnumerable<TagCapture> captures)
    {
        ArgumentNullException.ThrowIfNull(captures);
        var fullPath = Path.GetFullPath(filePath);

        return Array.AsReadOnly(captures
            .Where(c => c.CaptureName.StartsWith("definition.", StringComparison.Ordinal))
            // Outlines and Search's ripgrep input require one nonempty text line per symbol.
            .Where(c => !string.IsNullOrWhiteSpace(c.Name) && !c.Name.AsSpan().ContainsAny('\r', '\n', '\0'))
            .GroupBy(c => (c.Name, c.NodeRange))
            .Select(group => group.OrderBy(c => c.CaptureName == "definition.method" ? 0 : 1)
                .ThenBy(c => c.CaptureName, StringComparer.Ordinal).First())
            .OrderBy(c => c.NodeRange.Start.Offset)
            .ThenBy(c => c.NameRange.Start.Offset)
            .ThenBy(c => c.NodeRange.End.Offset)
            .ThenBy(c => c.CaptureName, StringComparer.Ordinal)
            .Select(c => new SymbolDefinition(fullPath, c.CaptureName["definition.".Length..], c.Name, c.NameRange, c.NodeRange))
            .ToArray());
    }

    public async Task<IReadOnlyList<SymbolDefinition>> ReadFileAsync(string filePath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!SupportsPath(filePath))
        {
            return [];
        }

        var key = Path.GetFullPath(filePath);
        try
        {
            // Stamp before reading so a concurrent write can't put stale definitions under the new stamp.
            var info = new FileInfo(key);
            var stamp = info.Exists ? new FileStamp(info.LastWriteTimeUtc, info.Length) : null;
            var statTime = DateTime.UtcNow;

            if (stamp is not null && _cache.TryGetValue(key, out var cached) && cached.Stamp == stamp)
            {
                return cached.Definitions;
            }

            var source = await File.ReadAllTextAsync(filePath, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var definitions = Extract(filePath, source);
            cancellationToken.ThrowIfCancellationRequested();
            if (stamp is not null && statTime - stamp.LastWriteTimeUtc > _racyWindow)
            {
                _cache[key] = new CacheEntry(stamp, definitions);
            }
            else
            {
                _cache.TryRemove(key, out _);
            }

            return definitions;
        }
        catch
        {
            _cache.TryRemove(key, out _);

            throw;
        }
    }

    public async Task<IReadOnlyList<SymbolDefinition>> BuildAsync(IEnumerable<string> files, CancellationToken cancellationToken)
    {
        var paths = files.Select(Path.GetFullPath).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

        if (paths.Length == 0)
        {
            return new List<SymbolDefinition>();
        }

        var perFile = new IReadOnlyList<SymbolDefinition>?[paths.Length];
        await Parallel.ForEachAsync(Enumerable.Range(0, paths.Length), cancellationToken, async (index, token) =>
        {
            try
            {
                perFile[index] = await ReadFileAsync(paths[index], token);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A disappearing or unreadable file must not discard healthy definitions; parser faults still throw.
            }
        });

        var definitions = new List<SymbolDefinition>();
        foreach (var fileDefinitions in perFile)
        {
            if (fileDefinitions is not null)
            {
                definitions.AddRange(fileDefinitions);
            }
        }

        return definitions;
    }

    private sealed record FileStamp(DateTime LastWriteTimeUtc, long Length);

    private sealed record CacheEntry(FileStamp Stamp, IReadOnlyList<SymbolDefinition> Definitions);
}
