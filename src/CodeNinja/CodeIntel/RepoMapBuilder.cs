using System.Globalization;
using System.Runtime.InteropServices;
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
    private static readonly HashSet<string> _testDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "test", "tests", "__tests__", "spec", "specs"
    };

    private readonly CodeParser _parser = new();
    private readonly LanguageRegistry _registry = LanguageRegistry.Default;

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

        if (tokenBudget <= 0)
        {
            return RepoMapSnapshot.Empty;
        }

        var root = Path.GetFullPath(projectRoot);
        var candidates = files.Select(path => Path.GetFullPath(path, root)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
            .Select(path => (Path: path, Language: _registry.FindByPath(path)))
            .Where(candidate => candidate.Language is not null)
            .ToArray();

        // Files are read and parsed in parallel (A1); the parser rents its native state per call, and the results keep
        // the sorted file order, so the map does not depend on scheduling.
        var results = new ParseResult?[candidates.Length];
        await Parallel.ForEachAsync(Enumerable.Range(0, candidates.Length), cancellationToken, async (index, token) =>
        {
            var (path, language) = candidates[index];
            string source;
            try
            {
                source = await File.ReadAllTextAsync(path, token);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Unreadable or vanished files are skipped; parser and native faults still fail the build (DW-43).
                return;
            }

            token.ThrowIfCancellationRequested();
            results[index] = _parser.Parse(language!, source);
        });
        cancellationToken.ThrowIfCancellationRequested();

        var parsed = new List<(string Path, ParseResult Result)>(candidates.Length);
        for (var i = 0; i < candidates.Length; i++)
        {
            if (results[i] is { } result)
            {
                parsed.Add((candidates[i].Path, result));
            }
        }

        // Each file's relative path, once (A6).
        var relativePaths = new string[parsed.Count];
        var fileIsTest = new bool[parsed.Count];
        for (var i = 0; i < parsed.Count; i++)
        {
            relativePaths[i] = Path.GetRelativePath(root, parsed[i].Path);
            fileIsTest[i] = IsTestPath(relativePaths[i]);
        }

        var located = parsed
            .SelectMany((file, fileIndex) => SymbolIndex.ProjectDefinitions(file.Path, file.Result.Captures)
                .Select(definition => (Definition: definition, File: fileIndex)))
            .OrderBy(d => relativePaths[d.File], StringComparer.Ordinal)
            .ThenBy(d => d.Definition.DeclarationRange.Start.Offset).ThenBy(d => d.Definition.NameRange.Start.Offset)
            .ThenBy(d => d.Definition.Kind, StringComparer.Ordinal).ThenBy(d => d.Definition.Name, StringComparer.Ordinal).ToArray();

        if (located.Length == 0)
        {
            return RepoMapSnapshot.Empty;
        }

        var definitions = new SymbolDefinition[located.Length];
        var fileOf = new int[located.Length];
        var byFile = new List<IndexedDefinition>?[parsed.Count];
        var byNameList = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var filesByName = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
        for (var i = 0; i < located.Length; i++)
        {
            var (definition, file) = located[i];
            definitions[i] = definition;
            fileOf[i] = file;
            (byFile[file] ??= []).Add(new IndexedDefinition(definition, i));
            if (!byNameList.TryGetValue(definition.Name, out var indexes))
            {
                byNameList[definition.Name] = indexes = [];
            }

            indexes.Add(i);
            if (!filesByName.TryGetValue(definition.Name, out var nameFiles))
            {
                filesByName[definition.Name] = nameFiles = [];
            }

            nameFiles.Add(file);
        }

        var byName = byNameList.ToDictionary(pair => pair.Key, pair => pair.Value.ToArray(), StringComparer.Ordinal);

        var defIsTest = new bool[definitions.Length];
        for (var i = 0; i < definitions.Length; i++)
        {
            defIsTest[i] = fileIsTest[fileOf[i]];
        }

        var totalNodes = definitions.Length + parsed.Count;
        var v = new double[totalNodes];
        for (var i = 0; i < definitions.Length; i++)
        {
            v[i] = defIsTest[i] ? 0.1 : 1.0;
        }

        for (var i = 0; i < parsed.Count; i++)
        {
            v[definitions.Length + i] = fileIsTest[i] ? 0.1 : 1.0;
        }

        var sumV = v.Sum();
        for (var i = 0; i < totalNodes; i++)
        {
            v[i] /= sumV;
        }

        // Outgoing edges per node, created on a node's first edge.
        var edges = new Dictionary<int, double>?[totalNodes];

        var resolvedReferences = new double[totalNodes];
        for (var fileIndex = 0; fileIndex < parsed.Count; fileIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var file = parsed[fileIndex];
            var sourceMultiplier = fileIsTest[fileIndex] ? 0.1 : 1.0;

            // In definition order, which within a file is declaration-start order.
            var local = byFile[fileIndex] ?? [];
            var declarationNames = local.Select(d => (d.Definition.Name, d.Definition.NameRange)).ToHashSet();
            foreach (var reference in file.Result.Captures
                         .Where(c => c.CaptureName.StartsWith("reference.", StringComparison.Ordinal))

                         // Some queries also capture declaration names as references. Recursive calls
                         // have a different name range and must retain their genuine self-edge.
                         .Where(c => !declarationNames.Contains((c.Name, c.NameRange)))
                         .DistinctBy(c => (c.Name, c.NameRange)))
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!byName.TryGetValue(reference.Name, out var targets))
                {
                    continue;
                }

                var distinctFileCount = filesByName[reference.Name].Count;
                var source = Owner(local, reference.NameRange) ?? definitions.Length + fileIndex;
                resolvedReferences[source] += 1.0;
                var outgoing = edges[source] ??= [];
                foreach (var target in targets)
                {
                    var targetMultiplier = defIsTest[target] ? 0.1 : 1.0;
                    var weight = 1.0 / (targets.Length * distinctFileCount) * sourceMultiplier * targetMultiplier;
                    CollectionsMarshal.GetValueRefOrAddDefault(outgoing, target, out _) += weight;
                }
            }
        }

        var ranks = Rank(edges, resolvedReferences, v, cancellationToken);
        var slashPaths = relativePaths.Select(path => path.Replace(Path.DirectorySeparatorChar, '/')).ToArray();
        var entries = definitions.Select((definition, index) => new RepoMapEntry(definition, slashPaths[fileOf[index]], ranks[index]))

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

            if (TokenEstimator.FromUtf8ByteCount(bytes + lineBytes) > tokenBudget)
            {
                continue;
            }

            text.Append(line);
            bytes += lineBytes;
            included.Add(entry);
        }

        cancellationToken.ThrowIfCancellationRequested();

        return included.Count == 0 ? RepoMapSnapshot.Empty : new RepoMapSnapshot(text.ToString(), included);
    }

    private static bool IsTestPath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return false;
        }

        var normalized = relativePath.Replace('\\', '/');
        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);

        if (segments.Length == 0)
        {
            return false;
        }

        for (var i = 0; i < segments.Length - 1; i++)
        {
            if (_testDirectoryNames.Contains(segments[i]))
            {
                return true;
            }
        }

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

    /// <summary>
    ///     The innermost declaration of <paramref name="local" /> (definitions in index order) that encloses
    ///     <paramref name="name" />: the shortest one, the lowest index among equals; null when none does (A6).
    /// </summary>
    private static int? Owner(List<IndexedDefinition> local, SourceRange name)
    {
        int? owner = null;
        var shortest = int.MaxValue;
        foreach (var (definition, index) in local)
        {
            // Declaration starts only grow from here on, so no later definition can enclose the name.
            if (definition.DeclarationRange.Start.Offset > name.Start.Offset)
            {
                break;
            }

            if (definition.DeclarationRange.End.Offset < name.End.Offset)
            {
                continue;
            }

            var span = definition.DeclarationRange.End.Offset - definition.DeclarationRange.Start.Offset;
            if (span >= shortest)
            {
                continue;
            }

            shortest = span;
            owner = index;
        }

        return owner;
    }

    private static double[] Rank(Dictionary<int, double>?[] edges, double[] resolvedReferences, double[] v,
        CancellationToken cancellationToken)
    {
        const double damping = 0.85;
        var count = edges.Length;
        var ranks = (double[])v.Clone();

        // Each node's edges in target order, summed in that order, as the sorted per-node maps they replace did.
        var targets = new int[count][];
        var weights = new double[count][];
        var totals = new double[count];
        for (var source = 0; source < count; source++)
        {
            if (edges[source] is not { } outgoing)
            {
                targets[source] = [];
                weights[source] = [];

                continue;
            }

            targets[source] = outgoing.Keys.ToArray();
            weights[source] = outgoing.Values.ToArray();
            Array.Sort(targets[source], weights[source]);
            var total = 0.0;
            foreach (var weight in weights[source])
            {
                total += weight;
            }

            totals[source] = total;
        }

        for (var iteration = 0; iteration < 100; iteration++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var dangling = 0.0;
            var leaked = 0.0;
            for (var i = 0; i < count; i++)
            {
                if (totals[i] == 0)
                {
                    dangling += ranks[i];
                }
            }

            // Down-weighted edges carry less than a full reference; the remainder teleports like dangling mass.
            for (var i = 0; i < count; i++)
            {
                if (totals[i] > 0)
                {
                    leaked += ranks[i] * Math.Max(0, 1 - totals[i] / resolvedReferences[i]);
                }
            }

            var next = new double[count];
            var teleportDangling = 1 - damping + damping * (dangling + leaked);
            for (var i = 0; i < count; i++)
            {
                next[i] = teleportDangling * v[i];
            }

            for (var source = 0; source < count; source++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (totals[source] == 0)
                {
                    continue;
                }

                var sourceTargets = targets[source];
                var sourceWeights = weights[source];
                for (var e = 0; e < sourceTargets.Length; e++)
                {
                    next[sourceTargets[e]] += damping * ranks[source] * sourceWeights[e] / resolvedReferences[source];
                }
            }

            var difference = 0.0;
            for (var i = 0; i < count; i++)
            {
                difference += Math.Abs(next[i] - ranks[i]);
            }

            ranks = next;

            if (difference < 1e-12)
            {
                break;
            }
        }

        return ranks;
    }

    private static string Escape(string text)
    {
        return text.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal)
            .Replace("\t", "\\t", StringComparison.Ordinal);
    }

    /// <summary>A definition of one file, with its index in that file's definitions.</summary>
    private readonly record struct IndexedDefinition(SymbolDefinition Definition, int Index);
}
