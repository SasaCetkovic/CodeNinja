using System.Globalization;
using System.Text;
using CodeNinja.Config;

namespace CodeNinja.CodeIntel;

/// <summary>
///     Builds a definition/reference graph from supplied files using the shared registry and captures.
///     Discovery belongs to the caller. Each reference transfers weight from its innermost declaration
///     (or a file node for top-level references) to definitions of that name, down-weighted for ubiquitous names and test paths.
///     Each node's outgoing weight is normalized by its resolved reference count, so mass removed by down-weighting
///     returns to teleportation instead of being re-concentrated on the remaining edges (DW-48).
///     PageRank uses damping 0.85, personalized teleportation and dangling redistribution de-prioritizing test files.
///     The rendered map is sized in estimated tokens (<see cref="TokenEstimator" />), not bytes.
/// </summary>
public sealed class RepoMapBuilder
{
    private static readonly HashSet<string> TestDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "test", "tests", "__tests__", "spec", "specs"
    };

    private readonly CodeParser _parser;
    private readonly LanguageRegistry _registry;

    public RepoMapBuilder(LanguageRegistry? registry = null, CodeParser? parser = null)
    {
        _registry = registry ?? LanguageRegistry.Default;
        _parser = parser ?? new CodeParser();
    }

    /// <summary>
    ///     Renders the ranked map within <paramref name="tokenBudget" /> estimated tokens (<see cref="TokenEstimator" />):
    ///     the heading plus every included line never exceeds it. Lines go in rank order; a line that does not fit is
    ///     skipped, and later, shorter lines may still fit. The blank line that joins the map to the system message is not
    ///     part of its size. A budget of 0 or less reads no file; it, and a map where no line fits, give
    ///     <see cref="RepoMapSnapshot.Empty" />.
    /// </summary>
    public async Task<RepoMapSnapshot> BuildAsync(string projectRoot, IEnumerable<string> files,
        int tokenBudget, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        ArgumentNullException.ThrowIfNull(files);
        cancellationToken.ThrowIfCancellationRequested();

        if (tokenBudget <= 0) return RepoMapSnapshot.Empty;

        var root = Path.GetFullPath(projectRoot);
        var parsed = new List<(string Path, ParseResult Result)>();
        foreach (var path in files.Select(path => Path.GetFullPath(path, root)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var language = _registry.FindByPath(path);

            if (language is null) continue;
            string source;
            try
            {
                source = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Unreadable or vanished files are skipped; parser and native faults still fail the build (DW-43).
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();
            parsed.Add((path, _parser.Parse(language, source)));
            cancellationToken.ThrowIfCancellationRequested();
        }

        var definitions = parsed.SelectMany(file => SymbolIndex.ProjectDefinitions(file.Path, file.Result.Captures))
            .OrderBy(d => Path.GetRelativePath(root, d.FilePath), StringComparer.Ordinal)
            .ThenBy(d => d.DeclarationRange.Start.Offset).ThenBy(d => d.NameRange.Start.Offset)
            .ThenBy(d => d.Kind, StringComparer.Ordinal).ThenBy(d => d.Name, StringComparer.Ordinal).ToArray();

        if (definitions.Length == 0) return RepoMapSnapshot.Empty;

        var byName = definitions.Select((d, i) => (Definition: d, Index: i))
            .GroupBy(d => d.Definition.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(d => d.Index).ToArray(), StringComparer.Ordinal);

        var byFile = definitions.Select((d, i) => (Definition: d, Index: i))
            .GroupBy(d => d.Definition.FilePath, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);

        var distinctFileCounts = definitions
            .GroupBy(d => d.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(d => d.FilePath).Distinct(StringComparer.Ordinal).Count(), StringComparer.Ordinal);

        var fileIsTest = parsed
            .Select(p => IsTestPath(Path.GetRelativePath(root, p.Path)))
            .ToArray();

        var defIsTest = definitions
            .Select(d => IsTestPath(Path.GetRelativePath(root, d.FilePath)))
            .ToArray();

        var totalNodes = definitions.Length + parsed.Count;
        var v = new double[totalNodes];
        for (var i = 0; i < definitions.Length; i++)
            v[i] = defIsTest[i] ? 0.1 : 1.0;

        for (var i = 0; i < parsed.Count; i++)
            v[definitions.Length + i] = fileIsTest[i] ? 0.1 : 1.0;

        var sumV = v.Sum();
        for (var i = 0; i < totalNodes; i++)
            v[i] /= sumV;

        var edges = Enumerable.Range(0, totalNodes)
            .Select(_ => new SortedDictionary<int, double>()).ToArray();

        var resolvedReferences = new double[totalNodes];
        for (var fileIndex = 0; fileIndex < parsed.Count; fileIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var file = parsed[fileIndex];
            var sourceMultiplier = fileIsTest[fileIndex] ? 0.1 : 1.0;
            var local = byFile.GetValueOrDefault(file.Path) ?? [];
            var declarationNames = local.Select(d => (d.Definition.Name, d.Definition.NameRange)).ToHashSet();
            foreach (var reference in file.Result.Captures
                         .Where(c => c.CaptureName.StartsWith("reference.", StringComparison.Ordinal))

                         // Some queries also capture declaration names as references. Recursive calls
                         // have a different name range and must retain their genuine self-edge.
                         .Where(c => !declarationNames.Contains((c.Name, c.NameRange)))
                         .DistinctBy(c => (c.Name, c.NameRange)))
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!byName.TryGetValue(reference.Name, out var targets)) continue;
                var distinctFileCount = distinctFileCounts[reference.Name];
                var owner = local.Where(d => d.Definition.DeclarationRange.Start.Offset <= reference.NameRange.Start.Offset
                                             && d.Definition.DeclarationRange.End.Offset >= reference.NameRange.End.Offset)
                    .OrderBy(d => d.Definition.DeclarationRange.End.Offset - d.Definition.DeclarationRange.Start.Offset)
                    .ThenBy(d => d.Index).Select(d => (int?)d.Index).FirstOrDefault();

                var source = owner ?? definitions.Length + fileIndex;
                resolvedReferences[source] += 1.0;
                var outgoing = edges[source];
                foreach (var target in targets)
                {
                    var targetMultiplier = defIsTest[target] ? 0.1 : 1.0;
                    var weight = 1.0 / (targets.Length * distinctFileCount) * sourceMultiplier * targetMultiplier;
                    outgoing[target] = outgoing.GetValueOrDefault(target) + weight;
                }
            }
        }

        var ranks = Rank(edges, resolvedReferences, v, cancellationToken);
        var entries = definitions.Select((definition, index) => new RepoMapEntry(definition,
                Path.GetRelativePath(root, definition.FilePath).Replace(Path.DirectorySeparatorChar, '/'), ranks[index]))

            // Equal ranks have a stable path/location/name order even in symmetric cycles.
            .OrderByDescending(e => Math.Round(e.Rank, 12))
            .ThenBy(e => IsTestPath(e.RelativePath) ? 1 : 0)
            .ThenBy(e => e.RelativePath, StringComparer.Ordinal)
            .ThenBy(e => e.Definition.NameRange.Start.Offset)
            .ThenBy(e => e.Definition.Kind, StringComparer.Ordinal)
            .ThenBy(e => e.Definition.Name, StringComparer.Ordinal);

        const string heading = "Repository map (one-based line:column):\n";
        var text = new StringBuilder(heading);
        long bytes = Encoding.UTF8.GetByteCount(heading);
        var included = new List<RepoMapEntry>();
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var definition = entry.Definition;
            var line = string.Create(CultureInfo.InvariantCulture,
                $"{Escape(entry.RelativePath)}:{definition.NameLine}:{definition.NameRange.Start.Column + 1}: {Escape(definition.Kind)} {Escape(definition.Name)}\n");

            var lineBytes = Encoding.UTF8.GetByteCount(line);

            if (TokenEstimator.FromUtf8ByteCount(bytes + lineBytes) > tokenBudget) continue;
            text.Append(line);
            bytes += lineBytes;
            included.Add(entry);
        }

        cancellationToken.ThrowIfCancellationRequested();

        return included.Count == 0 ? RepoMapSnapshot.Empty : new RepoMapSnapshot(text.ToString(), included);
    }

    public static bool IsTestPath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return false;
        var normalized = relativePath.Replace('\\', '/');
        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);

        if (segments.Length == 0) return false;

        for (var i = 0; i < segments.Length - 1; i++)
            if (TestDirectoryNames.Contains(segments[i]))
                return true;

        var fileName = segments[^1];

        // C# suffixes are case-sensitive so names like Latest.cs or Contests.cs stay production files.
        return fileName.EndsWith("Tests.cs", StringComparison.Ordinal)
               || fileName.EndsWith("Test.cs", StringComparison.Ordinal)
               || fileName.EndsWith("_test.go", StringComparison.OrdinalIgnoreCase)
               || (fileName.StartsWith("test_", StringComparison.OrdinalIgnoreCase) && fileName.EndsWith(".py", StringComparison.OrdinalIgnoreCase))
               || fileName.EndsWith("_test.py", StringComparison.OrdinalIgnoreCase)
               || fileName.EndsWith("_test.rs", StringComparison.OrdinalIgnoreCase)
               || fileName.Equals("tests.rs", StringComparison.OrdinalIgnoreCase)
               || fileName.EndsWith(".test.ts", StringComparison.OrdinalIgnoreCase)
               || fileName.EndsWith(".test.js", StringComparison.OrdinalIgnoreCase)
               || fileName.EndsWith(".test.tsx", StringComparison.OrdinalIgnoreCase)
               || fileName.EndsWith(".test.jsx", StringComparison.OrdinalIgnoreCase)
               || fileName.EndsWith(".spec.ts", StringComparison.OrdinalIgnoreCase)
               || fileName.EndsWith(".spec.js", StringComparison.OrdinalIgnoreCase)
               || fileName.EndsWith(".spec.tsx", StringComparison.OrdinalIgnoreCase)
               || fileName.EndsWith(".spec.jsx", StringComparison.OrdinalIgnoreCase);
    }

    private static double[] Rank(SortedDictionary<int, double>[] edges, double[] resolvedReferences, double[] v,
        CancellationToken cancellationToken)
    {
        const double damping = 0.85;
        var count = edges.Length;
        var ranks = (double[])v.Clone();
        var totals = edges.Select(e => e.Values.Sum()).ToArray();
        for (var iteration = 0; iteration < 100; iteration++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var dangling = Enumerable.Range(0, count).Where(i => totals[i] == 0).Sum(i => ranks[i]);

            // Down-weighted edges carry less than a full reference; the remainder teleports like dangling mass.
            var leaked = Enumerable.Range(0, count).Where(i => totals[i] > 0)
                .Sum(i => ranks[i] * Math.Max(0, 1 - totals[i] / resolvedReferences[i]));

            var next = new double[count];
            var teleportDangling = 1 - damping + damping * (dangling + leaked);
            for (var i = 0; i < count; i++)
                next[i] = teleportDangling * v[i];

            for (var source = 0; source < count; source++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (totals[source] == 0) continue;
                foreach (var (target, weight) in edges[source])
                    next[target] += damping * ranks[source] * weight / resolvedReferences[source];
            }

            var difference = Enumerable.Range(0, count).Sum(i => Math.Abs(next[i] - ranks[i]));
            ranks = next;

            if (difference < 1e-12) break;
        }

        return ranks;
    }

    private static string Escape(string text)
    {
        return text.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal)
            .Replace("\t", "\\t", StringComparison.Ordinal);
    }
}