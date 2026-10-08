using System.Collections.Concurrent;

namespace CodeNinja.CodeIntel;

/// <summary>A definition with binding-free name and declaration locations.</summary>
public sealed record SymbolDefinition(
    string FilePath,
    string Kind,
    string Name,
    SourceRange NameRange,
    SourceRange DeclarationRange)
{
    public int NameLine => NameRange.Start.Line + 1;
    public int StartLine => DeclarationRange.Start.Line + 1;

    public int EndLine => Math.Max(StartLine,
        DeclarationRange.End.Line + (DeclarationRange.End.Column == 0 ? 0 : 1));
}

/// <summary>
///     Extracts definitions from current supplied files; file discovery belongs to the caller.
///     Per-file definitions are cached by file stamp, and instances are safe for concurrent use.
/// </summary>
public sealed class SymbolIndex
{
    /// <summary>Last-write times this close to the stat time are not trusted for caching ("racy git").</summary>
    public static readonly TimeSpan RacyWindow = TimeSpan.FromSeconds(2);

    private readonly ConcurrentDictionary<string, CacheEntry> _cache = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private readonly CodeParser _parser;
    private readonly LanguageRegistry _registry;

    public SymbolIndex(LanguageRegistry? registry = null, CodeParser? parser = null)
    {
        _registry = registry ?? LanguageRegistry.Default;
        _parser = parser ?? new CodeParser();
    }

    public bool SupportsPath(string path)
    {
        return _registry.FindByPath(path) is not null;
    }

    public IReadOnlyList<SymbolDefinition> Extract(string filePath, string source)
    {
        var language = _registry.FindByPath(filePath);

        if (language is null) return [];

        return ProjectDefinitions(filePath, _parser.Parse(language, source).Captures);
    }

    /// <summary>
    ///     Projects one file's tag captures to definitions: one per (name, node range), preferring
    ///     <c>definition.method</c>, in source order. Shared with <see cref="RepoMapBuilder" />.
    /// </summary>
    public static IReadOnlyList<SymbolDefinition> ProjectDefinitions(string filePath, IEnumerable<TagCapture> captures)
    {
        ArgumentNullException.ThrowIfNull(captures);
        var fullPath = Path.GetFullPath(filePath);

        return Array.AsReadOnly(captures
            .Where(c => c.CaptureName.StartsWith("definition.", StringComparison.Ordinal))
            .GroupBy(c => (c.Name, c.NodeRange))
            .Select(group => group.OrderBy(c => c.CaptureName == "definition.method" ? 0 : 1)
                .ThenBy(c => c.CaptureName, StringComparer.Ordinal).First())
            .OrderBy(c => c.NodeRange.Start.Offset)
            .ThenBy(c => c.NameRange.Start.Offset)
            .ThenBy(c => c.NodeRange.End.Offset)
            .ThenBy(c => c.CaptureName, StringComparer.Ordinal)
            .Select(c => new SymbolDefinition(fullPath, c.CaptureName["definition.".Length..],
                c.Name, c.NameRange, c.NodeRange))
            .ToArray());
    }

    /// <summary>
    ///     Reads and extracts one file, serving cached definitions while the file's
    ///     <c>(LastWriteTimeUtc, Length)</c> stamp is unchanged. The stamp is taken before the read, so a
    ///     write racing the read can only cause an extra reparse. Entries whose last-write time is within
    ///     <see cref="RacyWindow" /> of the stat time are never stored (coarse timestamps), and any read or
    ///     parse failure evicts the file's entry.
    /// </summary>
    public async Task<IReadOnlyList<SymbolDefinition>> ReadFileAsync(string filePath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!SupportsPath(filePath)) return [];
        var key = Path.GetFullPath(filePath);
        try
        {
            var info = new FileInfo(key);
            var stamp = info.Exists ? new FileStamp(info.LastWriteTimeUtc, info.Length) : null;
            var statTime = DateTime.UtcNow;

            if (stamp is not null && _cache.TryGetValue(key, out var cached) && cached.Stamp == stamp)
                return cached.Definitions;

            var source = await File.ReadAllTextAsync(filePath, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var definitions = Extract(filePath, source);
            cancellationToken.ThrowIfCancellationRequested();
            if (stamp is not null && statTime - stamp.LastWriteTimeUtc > RacyWindow)
                _cache[key] = new CacheEntry(stamp, definitions);
            else
                _cache.TryRemove(key, out _);

            return definitions;
        }
        catch
        {
            _cache.TryRemove(key, out _);

            throw;
        }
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

    private sealed record FileStamp(DateTime LastWriteTimeUtc, long Length);

    private sealed record CacheEntry(FileStamp Stamp, IReadOnlyList<SymbolDefinition> Definitions);
}