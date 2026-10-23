using System.Text;
using System.Text.Json;
using CodeNinja.CodeIntel;

namespace CodeNinja.Search;

/// <summary>
///     Combines text matches and symbol definitions into a bounded shortlist before ranking.
/// </summary>
public sealed class SearchEngine
{
    private const int _MaxShortlistEntries = 255;
    private const int _FilesPerBatch = 256;
    private const int _MaxCommandLineCharacters = 30_000;

    private readonly string _projectRoot;
    private readonly ISearchRanker _ranker;
    private readonly bool _respectIgnoreDefault;
    private readonly SensitiveFiles _sensitiveFiles;
    private readonly SymbolIndex _symbolIndex;

    /// <param name="sensitiveFiles">The sensitive-file denylist; null applies the defaults with this project root.</param>
    public SearchEngine(
        string projectRoot,
        ISearchRanker? ranker = null,
        SymbolIndex? symbolIndex = null,
        bool respectIgnoreDefault = false,
        SensitiveFiles? sensitiveFiles = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        _projectRoot = Path.GetFullPath(projectRoot);
        _ranker = ranker ?? FallbackSearchRanker.Instance;
        _symbolIndex = symbolIndex ?? new SymbolIndex();
        _respectIgnoreDefault = respectIgnoreDefault;
        _sensitiveFiles = sensitiveFiles ?? new SensitiveFiles(_projectRoot);
    }

    /// <summary>
    ///     Retrieves and deduplicates candidates, drops those from sensitive files (counting them in
    ///     <see cref="SearchRankingResult.Withheld" />), caps the rest in Grep order, then dispatches to the ranking seam, so
    ///     the ranker never sees a withheld hit.
    /// </summary>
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
        var textHits = await SearchTextAsync(query, searchPath, effectiveRespectIgnore, eligibleFiles, cancellationToken);

        var symbolHits = await SearchSymbolsAsync(query, eligibleFiles, cancellationToken);

        // Text wins when a symbol and text match share the same normalized file and line.
        var byFile = new Dictionary<string, Dictionary<int, SearchHit>>(ProjectPaths.Comparer);
        foreach (var hit in textHits.Concat(symbolHits))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var filePath = Path.GetFullPath(hit.FilePath);
            if (!byFile.TryGetValue(filePath, out var byLine))
            {
                byFile[filePath] = byLine = new Dictionary<int, SearchHit>();
            }

            byLine.TryAdd(hit.LineNumber, hit with { FilePath = filePath });
        }

        // Withheld entries are counted before the cap and never reach the ranker.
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

        var candidates = FallbackSearchRanker.GrepOrder(kept)
            .Take(_MaxShortlistEntries)
            .ToList();

        var ranking = await _ranker.RankAsync(query, candidates, cancellationToken);

        return (ranking ?? new SearchRankingResult([])) with { Withheld = withheld };
    }

    private string ResolvePath(string? path)
    {
        return string.IsNullOrWhiteSpace(path)
            ? _projectRoot
            : Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(_projectRoot, path));
    }

    private async Task<List<SearchHit>> SearchTextAsync(
        string query,
        string scope,
        bool respectIgnore,
        IReadOnlyList<string> eligibleFiles,
        CancellationToken cancellationToken)
    {
        var hits = new List<SearchHit>();
        if (!respectIgnore)
        {
            var argv = MatchArguments(query, respectIgnore: false);
            argv.AddRange(["--", scope]);
            var result = await RipgrepRunner.RunAsync(argv, _projectRoot, cancellationToken);
            AddTextResult(result, hits, Directory.Exists(scope), cancellationToken);

            return hits;
        }

        // Supplying an ignored path explicitly bypasses backend ignore filtering. Search only files
        // already admitted by discovery, batching them to keep the command line bounded.
        if (eligibleFiles.Count == 0)
        {
            await MatchNamesAsync(query, string.Empty, cancellationToken);

            return hits;
        }

        string? error = null;
        var baseArguments = MatchArguments(query, respectIgnore: true);
        baseArguments.Add("--");
        foreach (var batch in BatchFiles(eligibleFiles, baseArguments))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var argv = new List<string>(baseArguments);
            argv.AddRange(batch);
            var result = await RipgrepRunner.RunAsync(argv, _projectRoot, cancellationToken);
            var records = ParseMatches(result.StandardOutput, cancellationToken);
            if (result.ExitCode >= 2 && !IsRecoverableTraversalFailure(result))
            {
                error ??= result.FirstErrorLine;
            }

            hits.AddRange(records.Select(record => new SearchHit(Path.GetFullPath(record.Path), record.LineNumber, record.Content)));
        }

        if (hits.Count == 0 && error is not null)
        {
            throw new SearchException(error);
        }

        return hits;
    }

    private static IEnumerable<IReadOnlyList<string>> BatchFiles(IReadOnlyList<string> files, IReadOnlyList<string> baseArguments)
    {
        // Doubling every character conservatively accounts for Windows quoting and escaped backslashes.
        // The backend starts by its full path, which the command line carries.
        var executable = ExecutablePaths.Find(ExecutablePaths.Ripgrep) ?? ExecutablePaths.Ripgrep;
        var fixedLength = QuotedLength(executable) + baseArguments.Sum(QuotedLength);
        var batch = new List<string>();
        var length = fixedLength;
        foreach (var file in files)
        {
            var fileLength = QuotedLength(file);

            if (fixedLength + fileLength > _MaxCommandLineCharacters)
            {
                throw new SearchException("search arguments are too long");
            }

            if (batch.Count == _FilesPerBatch || length + fileLength > _MaxCommandLineCharacters)
            {
                yield return batch;
                batch = [];
                length = fixedLength;
            }

            batch.Add(file);
            length += fileLength;
        }

        if (batch.Count > 0)
        {
            yield return batch;
        }
    }

    private static int QuotedLength(string argument)
    {
        return checked(argument.Length * 2 + 3);
    }

    private static List<string> MatchArguments(string query, bool respectIgnore)
    {
        var argv = RipgrepRunner.BuildBaseArguments(respectIgnore);
        argv.AddRange(["--json", "-e", query]);

        return argv;
    }

    private static void AddTextResult(RipgrepResult result, List<SearchHit> hits, bool directoryScope, CancellationToken cancellationToken)
    {
        var records = ParseMatches(result.StandardOutput, cancellationToken);

        if (result.ExitCode >= 2 && records.Count == 0 &&
            !(directoryScope && IsRecoverableTraversalFailure(result)))
        {
            throw new SearchException(result.FirstErrorLine);
        }

        foreach (var record in records)
        {
            hits.Add(new SearchHit(Path.GetFullPath(record.Path), record.LineNumber, record.Content));
        }
    }

    private static bool IsRecoverableTraversalFailure(RipgrepResult result)
    {
        var errors = result.StandardError.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        return errors.Length > 0 && errors.All(error => error.Contains("(os error ", StringComparison.Ordinal));
    }

    private async Task<List<SearchHit>> SearchSymbolsAsync(string query, IReadOnlyList<string> files, CancellationToken cancellationToken)
    {
        var definitions = new List<SymbolDefinition>();
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                definitions.AddRange(await _symbolIndex.ReadFileAsync(file, cancellationToken));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CodeParserException)
            {
                // A disappearing, unreadable or unparseable file must not discard healthy definitions or text hits.
            }
        }

        if (definitions.Count == 0)
        {
            return [];
        }

        // Match all names in one backend invocation so regex dialect and case sensitivity agree
        // with text retrieval and no per-definition backtracking timeout can accumulate.
        var names = string.Join('\n', definitions.Select(definition => definition.Name)) + "\n";
        var matches = await MatchNamesAsync(query, names, cancellationToken);
        var hits = new List<SearchHit>();
        foreach (var match in matches)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (match.LineNumber < 1 || match.LineNumber > definitions.Count)
            {
                continue;
            }

            var definition = definitions[match.LineNumber - 1];
            hits.Add(new SearchHit(definition.FilePath, definition.NameLine, $"{definition.Kind} {definition.Name}"));
        }

        return hits;
    }

    private async Task<List<MatchRecord>> MatchNamesAsync(string query, string names, CancellationToken cancellationToken)
    {
        var argv = MatchArguments(query, respectIgnore: true);
        argv.AddRange(["--", "-"]);
        var result = await RipgrepRunner.RunAsync(argv, _projectRoot, cancellationToken, names);

        if (result.ExitCode >= 2)
        {
            throw new SearchException(result.FirstErrorLine);
        }

        return ParseMatches(result.StandardOutput, cancellationToken);
    }

    private static List<MatchRecord> ParseMatches(string output, CancellationToken cancellationToken)
    {
        var matches = new List<MatchRecord>();
        var binaryPaths = new HashSet<string>(ProjectPaths.Comparer);
        using var reader = new StringReader(output);
        while (reader.ReadLine() is { } line)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            var type = root.GetProperty("type").GetString();
            if (type == "end" && BinaryPath(root.GetProperty("data")) is { } binaryPath)
            {
                binaryPaths.Add(binaryPath);
            }

            if (type == "match" && ReadMatch(root.GetProperty("data")) is { } match)
            {
                matches.Add(match);
            }
        }

        return matches.Where(match => !binaryPaths.Contains(match.Path)).ToList();
    }

    /// <summary>
    ///     The path of an <c>end</c> record's file when the backend found it binary; null otherwise.
    /// </summary>
    private static string? BinaryPath(JsonElement end)
    {
        return end.TryGetProperty("binary_offset", out var offset) && offset.ValueKind != JsonValueKind.Null
            ? Decode(end.GetProperty("path"))
            : null;
    }

    /// <summary>
    ///     A <c>match</c> record's line without its line break, capped like the backend's preview; null without a line
    ///     number.
    /// </summary>
    private static MatchRecord? ReadMatch(JsonElement data)
    {
        var number = data.GetProperty("line_number").GetInt32();

        if (number <= 0)
        {
            return null;
        }

        var content = Decode(data.GetProperty("lines"));
        if (content.EndsWith('\n'))
        {
            content = content[..^1];
        }

        if (content.EndsWith('\r'))
        {
            content = content[..^1];
        }

        content = TruncateLine(content);

        return new MatchRecord(Decode(data.GetProperty("path")), number, content);
    }

    /// <summary>
    ///     <c>rg --json</c> ignores <c>--max-columns</c>, so long lines are capped here, mirroring rg's preview.
    /// </summary>
    private static string TruncateLine(string content)
    {
        if (content.Length <= RipgrepRunner.MaxLineColumns)
        {
            return content;
        }

        var length = RipgrepRunner.MaxLineColumns;
        if (char.IsHighSurrogate(content[length - 1]) && char.IsLowSurrogate(content[length]))
        {
            length--;
        }

        return string.Concat(content.AsSpan(0, length), RipgrepRunner.OmittedLineMarker);
    }

    private static string Decode(JsonElement value)
    {
        return value.TryGetProperty("text", out var text)
            ? text.GetString()!
            : Encoding.UTF8.GetString(Convert.FromBase64String(value.GetProperty("bytes").GetString()!));
    }

    private sealed record MatchRecord(string Path, int LineNumber, string Content);
}
