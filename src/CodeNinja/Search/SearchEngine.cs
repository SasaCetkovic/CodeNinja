using System.Text;
using System.Text.Json;
using CodeNinja.CodeIntel;

namespace CodeNinja.Search;

public sealed class SearchEngine
{
    private const int _MaxShortlistEntries = 255;
    private const int _FilesPerBatch = 256;
    private const int _UnixCharacterLimit = 30_000;

    private readonly string _projectRoot;
    private readonly ISearchRanker _ranker;
    private readonly bool _respectIgnoreDefault;
    private readonly SensitiveFiles _sensitiveFiles;
    private readonly SymbolIndex _symbolIndex;

    public SearchEngine(
        string projectRoot,
        ISearchRanker? ranker = null,
        SymbolIndex? symbolIndex = null,
        bool respectIgnoreDefault = false,
        SensitiveFiles? sensitiveFiles = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        _projectRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectRoot));
        _ranker = ranker ?? FallbackSearchRanker.Instance;
        _symbolIndex = symbolIndex ?? new SymbolIndex();
        _respectIgnoreDefault = respectIgnoreDefault;
        _sensitiveFiles = sensitiveFiles ?? new SensitiveFiles(_projectRoot);
    }

    public async Task<SearchRankingResult> SearchAsync(string query, string? path = null, bool? respectIgnore = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        var searchPath = ResolvePath(path);
        try
        {
            _ = File.GetAttributes(searchPath);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new SearchException($"path does not exist: {searchPath}");
        }
        catch (UnauthorizedAccessException)
        {
            throw new SearchException($"cannot access path: {searchPath}");
        }

        var effectiveRespectIgnore = respectIgnore ?? _respectIgnoreDefault;
        var eligibleFiles = await RepositoryFiles.DiscoverAsync(_projectRoot, searchPath, cancellationToken);
        var textHits = effectiveRespectIgnore
            ? await SearchListedFilesAsync(query, eligibleFiles, cancellationToken)
            : await SearchScopeAsync(query, searchPath, cancellationToken);

        var symbolHits = await SearchSymbolsAsync(query, eligibleFiles, cancellationToken);

        // Prefer the full source line to a symbol's kind and name.
        var byFile = new Dictionary<string, Dictionary<int, SearchHit>>(ProjectPaths.Comparer);
        foreach (var hit in textHits.Concat(symbolHits))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!byFile.TryGetValue(hit.FilePath, out var byLine))
            {
                byFile[hit.FilePath] = byLine = new Dictionary<int, SearchHit>();
            }

            byLine.TryAdd(hit.LineNumber, hit);
        }

        // Sensitive hits must neither reach the ranker nor take up shortlist slots.
        var withheld = 0;
        var kept = new List<SearchHit>();
        foreach (var (filePath, byLine) in byFile)
        {
            if (_sensitiveFiles.IsSensitive(filePath))
            {
                withheld += byLine.Count;
            }
            else
            {
                kept.AddRange(byLine.Values);
            }
        }

        var candidates = FallbackSearchRanker.OrderedHits(kept).Take(_MaxShortlistEntries).ToList();

        var ranking = await _ranker.RankAsync(query, candidates, cancellationToken);

        return (ranking ?? new SearchRankingResult([])) with { Withheld = withheld };
    }

    private string ResolvePath(string? path)
    {
        return string.IsNullOrWhiteSpace(path)
            ? _projectRoot
            : Path.TrimEndingDirectorySeparator(Path.GetFullPath(path, _projectRoot));
    }

    private async Task<List<SearchHit>> SearchScopeAsync(string query, string scope, CancellationToken cancellationToken)
    {
        var argv = MatchArguments(query, respectIgnore: false);
        argv.AddRange(["--", scope]);
        var result = await RipgrepRunner.RunAsync(argv, _projectRoot, cancellationToken);
        var matches = ParseMatches(result.StandardOutput, cancellationToken);
        if (result.ExitCode >= 2 && matches.Count == 0 && !(Directory.Exists(scope) && result.HasOnlyTraversalErrors))
        {
            throw new SearchException(result.FirstErrorLine);
        }

        return matches;
    }

    // rg bypasses ignore rules for explicit paths, so only pass files admitted by discovery.
    internal async Task<List<SearchHit>> SearchListedFilesAsync(string query, IReadOnlyList<string> eligibleFiles, CancellationToken cancellationToken)
    {
        if (eligibleFiles.Count == 0)
        {
            // Validate the regex even when there are no files to search.
            return await MatchNamesAsync(query, [], cancellationToken);
        }

        var hits = new List<SearchHit>();
        string? error = null;
        var baseArguments = MatchArguments(query, respectIgnore: true);
        baseArguments.Add("--");
        foreach (var argv in RipgrepRunner.BatchArguments(baseArguments, eligibleFiles, _FilesPerBatch, _UnixCharacterLimit))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = await RipgrepRunner.RunAsync(argv, _projectRoot, cancellationToken);
            hits.AddRange(ParseMatches(result.StandardOutput, cancellationToken));
            if (result.ExitCode >= 2 && !result.HasOnlyTraversalErrors)
            {
                // --json emits a summary even for a walk without matches. A regex compilation failure
                // produces no records at all, so retrying the same query on every batch won't help.
                if (result.StandardOutput.Length == 0 && hits.Count == 0)
                {
                    throw new SearchException(result.FirstErrorLine);
                }

                error ??= result.FirstErrorLine;
            }
        }

        if (hits.Count == 0 && error is not null)
        {
            throw new SearchException(error);
        }

        return hits;
    }

    private static List<string> MatchArguments(string query, bool respectIgnore)
    {
        var argv = RipgrepRunner.BuildBaseArguments(respectIgnore);
        argv.AddRange(["--json", "-e", query]);

        return argv;
    }

    private async Task<List<SearchHit>> SearchSymbolsAsync(string query, IReadOnlyList<string> files, CancellationToken cancellationToken)
    {
        // Discovery already returned ordered, unique paths. A parser fault must not discard other hits.
        var definitions = await _symbolIndex.ReadFilesAsync(files, cancellationToken, skipParserFailures: true);

        if (definitions.Count == 0)
        {
            return [];
        }

        // Match all names in one backend invocation so regex dialect and case sensitivity agree
        // with text retrieval and no per-definition backtracking timeout can accumulate.
        return await MatchNamesAsync(query, definitions, cancellationToken);
    }

    private async Task<List<SearchHit>> MatchNamesAsync(string query, IReadOnlyList<SymbolDefinition> definitions, CancellationToken cancellationToken)
    {
        var argv = MatchArguments(query, respectIgnore: true);
        argv.AddRange(["--", "-"]);
        var names = EncodeNames(definitions, cancellationToken);
        var result = await RipgrepRunner.RunWithInputAsync(argv, _projectRoot, cancellationToken, names);

        if (result.ExitCode >= 2)
        {
            throw new SearchException(result.FirstErrorLine);
        }

        return ParseMatches(result.StandardOutput, cancellationToken, definitions);
    }

    private static byte[] EncodeNames(IReadOnlyList<SymbolDefinition> definitions, CancellationToken cancellationToken)
    {
        // SymbolIndex guarantees one line per name. Include the final LF in the allocation.
        var byteCount = definitions.Count;
        foreach (var definition in definitions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            byteCount = checked(byteCount + Encoding.UTF8.GetByteCount(definition.Name));
        }

        var names = new byte[byteCount];
        var offset = 0;
        foreach (var definition in definitions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            offset += Encoding.UTF8.GetBytes(definition.Name, names.AsSpan(offset));
            names[offset++] = (byte)'\n';
        }

        return names;
    }

    private static List<SearchHit> ParseMatches(string output, CancellationToken cancellationToken, IReadOnlyList<SymbolDefinition>? definitions = null)
    {
        var matches = new List<SearchHit>();
        HashSet<string>? binaryPaths = null;
        string? lastPath = null;

        // Only LF delimits records. Unicode line separators can occur inside JSON strings.
        foreach (var range in output.AsSpan().Split('\n'))
        {
            if (range.Start.Value == output.Length)
            {
                break;
            }

            cancellationToken.ThrowIfCancellationRequested();
            using var document = JsonDocument.Parse(output.AsMemory()[range]);
            var root = document.RootElement;
            var type = root.GetProperty("type"u8);
            if (type.ValueEquals("match"u8) && ReadMatch(root.GetProperty("data"u8), definitions, lastPath) is { } match)
            {
                matches.Add(match);
                lastPath = match.FilePath;
            }
            else if (type.ValueEquals("end"u8))
            {
                var end = root.GetProperty("data"u8);
                if (!end.TryGetProperty("binary_offset"u8, out var offset) || offset.ValueKind == JsonValueKind.Null)
                {
                    continue;
                }

                if (definitions is not null)
                {
                    return []; // All names belong to the same stdin stream.
                }

                binaryPaths ??= new HashSet<string>(ProjectPaths.Comparer);
                binaryPaths.Add(Path.GetFullPath(Decode(end.GetProperty("path"u8))));
            }
        }

        if (binaryPaths is not null)
        {
            matches.RemoveAll(match => binaryPaths.Contains(match.FilePath));
        }

        return matches;
    }

    private static SearchHit? ReadMatch(JsonElement data, IReadOnlyList<SymbolDefinition>? definitions, string? lastPath)
    {
        var number = data.GetProperty("line_number"u8).GetInt32();
        if (number <= 0)
        {
            return null;
        }

        // For stdin the line number alone identifies the symbol.
        if (definitions is not null)
        {
            if (number > definitions.Count)
            {
                return null;
            }

            var definition = definitions[number - 1];

            return new SearchHit(definition.FilePath, definition.NameLine, $"{definition.Kind} {definition.Name}");
        }

        var path = data.GetProperty("path"u8);
        var filePath = lastPath is not null && path.TryGetProperty("text"u8, out var text) && text.ValueEquals(lastPath)
            ? lastPath
            : Path.GetFullPath(Decode(path));

        return new SearchHit(filePath, number, PreviewLine(Decode(data.GetProperty("lines"u8))));
    }

    // rg --json ignores --max-columns.
    private static string PreviewLine(string content)
    {
        var length = content.Length;
        if (content.EndsWith('\n'))
        {
            length--;
        }

        if (length > 0 && content[length - 1] == '\r')
        {
            length--;
        }

        if (length <= RipgrepRunner.MaxLineColumns)
        {
            return content[..length];
        }

        length = RipgrepRunner.MaxLineColumns;
        if (char.IsHighSurrogate(content[length - 1]) && char.IsLowSurrogate(content[length]))
        {
            length--;
        }

        return string.Concat(content.AsSpan(0, length), RipgrepRunner.OmittedLineMarker);
    }

    private static string Decode(JsonElement value)
    {
        return value.TryGetProperty("text"u8, out var text)
            ? text.GetString()!
            : Encoding.UTF8.GetString(value.GetProperty("bytes"u8).GetBytesFromBase64());
    }
}
