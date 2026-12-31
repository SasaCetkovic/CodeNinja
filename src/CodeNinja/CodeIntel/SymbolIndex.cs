using System.Buffers;
using System.Collections.Concurrent;
using System.Text;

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

    private async Task<IReadOnlyList<TagCapture>> ReadDefinitionsAsync(string path, LanguageDefinition language, long length, CancellationToken cancellationToken)
    {
        // Length is a sizing hint, not a limit. Keep the usual BOM detection and UTF-8 fallback.
        const int maxPooledChars = 128 * 1024;
        var buffer = length is >= 0 and < maxPooledChars ? ArrayPool<char>.Shared.Rent((int)length + 1) : null;
        try
        {
            var source = buffer is null
                ? (await File.ReadAllTextAsync(path, cancellationToken)).AsMemory()
                : await ReadSourceAsync(path, buffer, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            return _parser.ParseDefinitions(language, source);
        }
        finally
        {
            if (buffer is not null)
            {
                ArrayPool<char>.Shared.Return(buffer, clearArray: true);
            }
        }
    }

    private static async Task<ReadOnlyMemory<char>> ReadSourceAsync(string path, char[] buffer, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(path, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
            BufferSize = 1 // StreamReader already buffers the bytes.
        });
        var count = await reader.ReadBlockAsync(buffer.AsMemory(), cancellationToken);
        if (count < buffer.Length)
        {
            return buffer.AsMemory(0, count);
        }

        // The file grew after the stat. Continue from the same reader without dropping any text.
        var rest = await reader.ReadToEndAsync(cancellationToken);

        return string.Concat(buffer.AsSpan(), rest).AsMemory();
    }

    public static IReadOnlyList<SymbolDefinition> ProjectDefinitions(string filePath, IEnumerable<TagCapture> captures)
    {
        ArgumentNullException.ThrowIfNull(captures);
        var fullPath = Path.GetFullPath(filePath);

        // Resolve overlapping captures in one pass instead of allocating and sorting a group for each symbol.
        var selected = new Dictionary<(string Name, SourceRange Range), TagCapture>();
        foreach (var capture in captures)
        {
            // Outlines and Search's ripgrep input require one nonempty text line per symbol.
            if (!capture.CaptureName.StartsWith("definition.", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(capture.Name) || capture.Name.AsSpan().ContainsAny('\r', '\n', '\0'))
            {
                continue;
            }

            var key = (capture.Name, capture.NodeRange);
            if (!selected.TryGetValue(key, out var current) || Prefer(capture.CaptureName, current.CaptureName))
            {
                selected[key] = capture;
            }
        }

        if (selected.Count == 0)
        {
            return [];
        }

        return Array.AsReadOnly(selected.Values
            .OrderBy(c => c.NodeRange.Start.Offset)
            .ThenBy(c => c.NameRange.Start.Offset)
            .ThenBy(c => c.NodeRange.End.Offset)
            .ThenBy(c => c.CaptureName, StringComparer.Ordinal)
            .Select(c => new SymbolDefinition(fullPath, c.CaptureName["definition.".Length..], c.Name, c.NameRange, c.NodeRange))
            .ToArray());
    }

    private static bool Prefer(string candidate, string current) =>
        current != "definition.method" && (candidate == "definition.method" || string.CompareOrdinal(candidate, current) < 0);

    public async Task<IReadOnlyList<SymbolDefinition>> ReadFileAsync(string filePath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var language = _registry.FindByPath(filePath);
        if (language is null)
        {
            return [];
        }

        var key = Path.GetFullPath(filePath);
        try
        {
            // Stamp before reading so a concurrent write can't put stale definitions under the new stamp.
            var info = new FileInfo(key);
            // FileInfo can describe the link itself, whose stamp stays unchanged when the target changes or disappears.
            FileStamp? stamp = info.Exists && (info.Attributes & FileAttributes.ReparsePoint) == 0
                ? new FileStamp(info.LastWriteTimeUtc, info.Length)
                : null;
            var statTime = DateTime.UtcNow;

            if (stamp is not null && _cache.TryGetValue(key, out var cached) && cached.Stamp == stamp)
            {
                return cached.Definitions;
            }

            var captures = await ReadDefinitionsAsync(filePath, language, stamp?.Length ?? -1, cancellationToken);
            var definitions = ProjectDefinitions(filePath, captures);
            cancellationToken.ThrowIfCancellationRequested();
            if (stamp is { } current && statTime - current.LastWriteTimeUtc > _racyWindow)
            {
                _cache[key] = new CacheEntry(current, definitions);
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

    public Task<IReadOnlyList<SymbolDefinition>> BuildAsync(IEnumerable<string> files, CancellationToken cancellationToken)
    {
        var paths = files.Select(Path.GetFullPath).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);

        return ReadFilesAsync(paths, cancellationToken, skipParserFailures: false);
    }

    internal async Task<IReadOnlyList<SymbolDefinition>> ReadFilesAsync(IEnumerable<string> files, CancellationToken cancellationToken, bool skipParserFailures)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var paths = files.Where(SupportsPath).ToArray();
        if (paths.Length == 0)
        {
            return [];
        }

        // Keep discovery order, not completion order: Search maps ripgrep line numbers back to this list.
        var perFile = new IReadOnlyList<SymbolDefinition>?[paths.Length];
        var options = new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = CodeParser.MaxParallelism };
        await Parallel.ForAsync(0, paths.Length, options, async (index, token) =>
        {
            try
            {
                perFile[index] = await ReadFileAsync(paths[index], token);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException || (skipParserFailures && ex is CodeParserException))
            {
                // Both tools tolerate disappearing files. Only Search keeps text hits after a parser fault.
            }
        });

        var definitions = new List<SymbolDefinition>(perFile.Sum(file => file?.Count ?? 0));
        foreach (var fileDefinitions in perFile)
        {
            if (fileDefinitions is not null)
            {
                definitions.AddRange(fileDefinitions);
            }
        }

        return definitions;
    }

    private readonly record struct FileStamp(DateTime LastWriteTimeUtc, long Length);

    private sealed record CacheEntry(FileStamp Stamp, IReadOnlyList<SymbolDefinition> Definitions);
}
