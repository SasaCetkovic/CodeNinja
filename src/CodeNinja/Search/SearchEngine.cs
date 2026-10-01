using System.Text;
using System.Text.Json;
using CodeNinja.CodeIntel;

namespace CodeNinja.Search;

/// <summary>
/// Combines text matches and symbol definitions into a bounded shortlist before ranking (AD-11).
/// </summary>
public sealed class SearchEngine
{
    public const int MaxShortlistEntries = 255;
    private const int FilesPerBatch = 256;
    private const int MaxCommandLineCharacters = 30_000;
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private readonly string _projectRoot;
    private readonly ISearchRanker _ranker;
    private readonly SymbolIndex _symbolIndex;
    private readonly bool _respectIgnoreDefault;

    public SearchEngine(
        string projectRoot,
        ISearchRanker? ranker = null,
        SymbolIndex? symbolIndex = null,
        bool respectIgnoreDefault = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        _projectRoot = Path.GetFullPath(projectRoot);
        _ranker = ranker ?? FallbackSearchRanker.Instance;
        _symbolIndex = symbolIndex ?? new SymbolIndex();
        _respectIgnoreDefault = respectIgnoreDefault;
    }

    /// <summary>Retrieves, deduplicates and caps candidates in Grep order, then dispatches to the ranking seam.</summary>
    public async Task<SearchRankingResult> SearchAsync(
        string query,
        string? path = null,
        bool? respectIgnore = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        string searchPath = ResolvePath(path);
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
        bool effectiveRespectIgnore = respectIgnore ?? _respectIgnoreDefault;
        var eligibleFiles = await DiscoverEligibleFilesAsync(searchPath, cancellationToken).ConfigureAwait(false);
        var textHits = await SearchTextAsync(query, searchPath, effectiveRespectIgnore, eligibleFiles,
            cancellationToken).ConfigureAwait(false);
        var symbolHits = await SearchSymbolsAsync(query, eligibleFiles, cancellationToken).ConfigureAwait(false);

        // Text wins when a symbol and text match share the same normalized file and line.
        var byFile = new Dictionary<string, Dictionary<int, SearchHit>>(PathComparer);
        foreach (var hit in textHits.Concat(symbolHits))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string filePath = Path.GetFullPath(hit.FilePath);
            if (!byFile.TryGetValue(filePath, out var byLine))
            {
                byFile[filePath] = byLine = new Dictionary<int, SearchHit>();
            }
            byLine.TryAdd(hit.LineNumber, hit with { FilePath = filePath });
        }

        var candidates = byFile.Values.SelectMany(byLine => byLine.Values)
            .OrderBy(hit => hit.FilePath, StringComparer.Ordinal)
            .ThenBy(hit => hit.LineNumber)
            .Take(MaxShortlistEntries)
            .ToList();
        return await _ranker.RankAsync(query, candidates, cancellationToken).ConfigureAwait(false);
    }

    private string ResolvePath(string? path) => string.IsNullOrWhiteSpace(path) ? _projectRoot
        : Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(_projectRoot, path));

    private async Task<List<string>> DiscoverEligibleFilesAsync(string scope, CancellationToken cancellationToken)
    {
        bool fileScope = !Directory.Exists(scope);
        string discoveryRoot = FindDiscoveryRoot(scope, fileScope);
        var argv = RipgrepRunner.BuildBaseArguments(respectIgnore: true);
        argv.AddRange(["--files", "--null"]);
        // Ordinary discovery never follows links. Explicit link scopes need their lexical alias paths listed.
        if (HasLinkAncestor(scope, discoveryRoot, includeRoot: false)) argv.Add("--follow");
        argv.AddRange(["--", discoveryRoot]);
        var listing = await RipgrepRunner.RunAsync(argv, _projectRoot, cancellationToken).ConfigureAwait(false);
        if (listing.ExitCode >= 2)
        {
            for (string? current = scope; current is not null && IsWithin(current, discoveryRoot);
                 current = Path.GetDirectoryName(current))
            {
                string? scopeError = listing.StandardError.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .FirstOrDefault(error => error.StartsWith("rg: " + current + ": ", StringComparison.Ordinal) ||
                        error.StartsWith(current + ": ", StringComparison.Ordinal));
                if (scopeError is not null)
                    throw new SearchException(new RipgrepResult(2, string.Empty, scopeError).FirstErrorLine);
            }
        }

        // Traversal may fail in an unrelated directory after producing useful records. Keep those records;
        // process launch failures and cancellation still propagate from the runner.
        var files = new HashSet<string>(PathComparer);
        foreach (var file in listing.StandardOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string absolute = Path.GetFullPath(file, _projectRoot);
            if ((fileScope ? PathComparer.Equals(absolute, scope) : IsWithin(absolute, scope)) &&
                !HasLinkAncestor(absolute, scope, includeRoot: false)) files.Add(absolute);
        }
        return files.Order(StringComparer.Ordinal).ToList();
    }

    private string FindDiscoveryRoot(string scope, bool fileScope)
    {
        string directory = fileScope ? Path.GetDirectoryName(scope)! : scope;
        string root = IsWithin(scope, _projectRoot) ? _projectRoot : directory;
        // An explicit ignored directory overrides walker filtering at the starting point. Start outside
        // every enclosing ignore/repository context so exclusions of ancestor directories still apply.
        for (string? ancestor = directory; ancestor is not null; ancestor = Path.GetDirectoryName(ancestor))
        {
            if (IsWithin(root, ancestor) &&
                (Directory.Exists(Path.Combine(ancestor, ".git")) || File.Exists(Path.Combine(ancestor, ".git")) ||
                 File.Exists(Path.Combine(ancestor, ".gitignore")) || File.Exists(Path.Combine(ancestor, ".ignore")) ||
                 File.Exists(Path.Combine(ancestor, ".rgignore")))) root = ancestor;
        }
        return root;
    }

    private static bool IsWithin(string path, string directory)
    {
        string relative = Path.GetRelativePath(directory, path);
        return relative == "." || (!Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal));
    }

    private static bool HasLinkAncestor(string scope, string root, bool includeRoot = true)
    {
        for (string? current = scope; current is not null && IsWithin(current, root);
             current = Path.GetDirectoryName(current))
        {
            if (!includeRoot && PathComparer.Equals(current, root)) break;
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Missing or unreadable scopes are handled by retrieval, without suppressing cancellation.
            }
        }
        return false;
    }

    private async Task<List<SearchHit>> SearchTextAsync(string query, string scope, bool respectIgnore,
        IReadOnlyList<string> eligibleFiles, CancellationToken cancellationToken)
    {
        var hits = new List<SearchHit>();
        if (!respectIgnore)
        {
            var argv = MatchArguments(query, respectIgnore: false);
            argv.AddRange(["--", scope]);
            var result = await RipgrepRunner.RunAsync(argv, _projectRoot, cancellationToken).ConfigureAwait(false);
            AddTextResult(result, hits, Directory.Exists(scope), cancellationToken);
            return hits;
        }

        // Supplying an ignored path explicitly bypasses backend ignore filtering. Search only files
        // already admitted by discovery, batching them to keep the command line bounded.
        if (eligibleFiles.Count == 0)
        {
            await MatchNamesAsync(query, string.Empty, cancellationToken).ConfigureAwait(false);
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
            var result = await RipgrepRunner.RunAsync(argv, _projectRoot, cancellationToken).ConfigureAwait(false);
            var records = ParseMatches(result.StandardOutput, cancellationToken);
            if (result.ExitCode >= 2 && !IsRecoverableTraversalFailure(result)) error ??= result.FirstErrorLine;
            hits.AddRange(records.Select(record => new SearchHit(Path.GetFullPath(record.Path),
                record.LineNumber, record.Content)));
        }
        if (hits.Count == 0 && error is not null) throw new SearchException(error);
        return hits;
    }

    private static IEnumerable<IReadOnlyList<string>> BatchFiles(IReadOnlyList<string> files,
        IReadOnlyList<string> baseArguments)
    {
        // Doubling every character conservatively accounts for Windows quoting and escaped backslashes.
        int fixedLength = QuotedLength(RipgrepRunner.Executable) + baseArguments.Sum(QuotedLength);
        var batch = new List<string>();
        int length = fixedLength;
        foreach (string file in files)
        {
            int fileLength = QuotedLength(file);
            if (fixedLength + fileLength > MaxCommandLineCharacters)
                throw new SearchException("search arguments are too long");
            if (batch.Count == FilesPerBatch || length + fileLength > MaxCommandLineCharacters)
            {
                yield return batch;
                batch = [];
                length = fixedLength;
            }
            batch.Add(file);
            length += fileLength;
        }
        if (batch.Count > 0) yield return batch;
    }

    private static int QuotedLength(string argument) => checked(argument.Length * 2 + 3);

    private static List<string> MatchArguments(string query, bool respectIgnore)
    {
        var argv = RipgrepRunner.BuildBaseArguments(respectIgnore);
        argv.AddRange(["--json", "-e", query]);
        return argv;
    }

    private static void AddTextResult(RipgrepResult result, List<SearchHit> hits, bool directoryScope,
        CancellationToken cancellationToken)
    {
        var records = ParseMatches(result.StandardOutput, cancellationToken);
        if (result.ExitCode >= 2 && records.Count == 0 &&
            !(directoryScope && IsRecoverableTraversalFailure(result))) throw new SearchException(result.FirstErrorLine);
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

    private async Task<List<SearchHit>> SearchSymbolsAsync(string query, IReadOnlyList<string> files,
        CancellationToken cancellationToken)
    {
        var definitions = new List<SymbolDefinition>();
        foreach (string file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                definitions.AddRange(await _symbolIndex.ReadFileAsync(file, cancellationToken).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A disappearing or unreadable file must not discard healthy definitions.
            }
        }
        if (definitions.Count == 0) return [];

        // Match all names in one backend invocation so regex dialect and case sensitivity agree
        // with text retrieval and no per-definition backtracking timeout can accumulate.
        string names = string.Join('\n', definitions.Select(definition => definition.Name)) + "\n";
        var matches = await MatchNamesAsync(query, names, cancellationToken).ConfigureAwait(false);
        var hits = new List<SearchHit>();
        foreach (var match in matches)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (match.LineNumber < 1 || match.LineNumber > definitions.Count) continue;
            var definition = definitions[match.LineNumber - 1];
            hits.Add(new SearchHit(definition.FilePath, definition.NameLine, $"{definition.Kind} {definition.Name}"));
        }
        return hits;
    }

    private async Task<List<MatchRecord>> MatchNamesAsync(string query, string names, CancellationToken cancellationToken)
    {
        var argv = MatchArguments(query, respectIgnore: true);
        argv.AddRange(["--", "-"]);
        var result = await RipgrepRunner.RunAsync(argv, _projectRoot, cancellationToken, names).ConfigureAwait(false);
        if (result.ExitCode >= 2) throw new SearchException(result.FirstErrorLine);
        return ParseMatches(result.StandardOutput, cancellationToken);
    }

    private sealed record MatchRecord(string Path, int LineNumber, string Content);

    private static List<MatchRecord> ParseMatches(string output, CancellationToken cancellationToken)
    {
        var matches = new List<MatchRecord>();
        var binaryPaths = new HashSet<string>(PathComparer);
        using var reader = new StringReader(output);
        while (reader.ReadLine() is { } line)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            string? type = root.GetProperty("type").GetString();
            if (type == "end")
            {
                var end = root.GetProperty("data");
                if (end.TryGetProperty("binary_offset", out var offset) && offset.ValueKind != JsonValueKind.Null)
                    binaryPaths.Add(Decode(end.GetProperty("path")));
            }
            if (type != "match") continue;
            var data = root.GetProperty("data");
            int number = data.GetProperty("line_number").GetInt32();
            if (number <= 0) continue;
            string content = Decode(data.GetProperty("lines"));
            if (content.EndsWith('\n')) content = content[..^1];
            if (content.EndsWith('\r')) content = content[..^1];
            matches.Add(new MatchRecord(Decode(data.GetProperty("path")), number, content));
        }
        return matches.Where(match => !binaryPaths.Contains(match.Path)).ToList();
    }

    private static string Decode(JsonElement value) => value.TryGetProperty("text", out var text)
        ? text.GetString()! : Encoding.UTF8.GetString(Convert.FromBase64String(value.GetProperty("bytes").GetString()!));
}
