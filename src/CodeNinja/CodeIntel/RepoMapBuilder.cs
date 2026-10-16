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
///     returns to teleportation instead of being re-concentrated on the remaining edges.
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
    public async Task<RepoMapSnapshot> BuildAsync(string projectRoot, IEnumerable<string> files, int tokenBudget, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        ArgumentNullException.ThrowIfNull(files);
        cancellationToken.ThrowIfCancellationRequested();

        if (tokenBudget <= 0)
        {
            return RepoMapSnapshot.Empty;
        }

        var root = Path.GetFullPath(projectRoot);
        var parsed = await ParseAsync(root, files, cancellationToken);
        var graph = new DefinitionGraph(root, parsed);

        if (graph.Definitions.Length == 0)
        {
            return RepoMapSnapshot.Empty;
        }

        var teleportation = graph.Teleportation();
        graph.AddReferences(cancellationToken);
        var ranks = new PageRank(graph.Edges, graph.ResolvedReferences, teleportation).Run(cancellationToken);

        return Render(graph.RankedEntries(ranks), tokenBudget, cancellationToken);
    }

    /// <summary>
    ///     Reads and parses the files of a registered language, in ordinal path order; unreadable files are left out.
    /// </summary>
    private async Task<List<ParsedFile>> ParseAsync(string root, IEnumerable<string> files, CancellationToken cancellationToken)
    {
        var candidates = files.Select(path => Path.GetFullPath(path, root)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
            .Select(path => (Path: path, Language: _registry.FindByPath(path)))
            .Where(candidate => candidate.Language is not null)
            .ToArray();

        // Files are read and parsed in parallel; the parser rents its native state per call, and the results keep
        // the sorted file order, so the map does not depend on scheduling.
        var results = new ParseResult?[candidates.Length];
        await Parallel.ForEachAsync(Enumerable.Range(0, candidates.Length), cancellationToken, async (index, token) =>
        {
            var (path, language) = candidates[index];
            results[index] = await ReadAndParseAsync(path, language!, token);
        });
        cancellationToken.ThrowIfCancellationRequested();

        var parsed = new List<ParsedFile>(candidates.Length);
        for (var i = 0; i < candidates.Length; i++)
        {
            if (results[i] is { } result)
            {
                parsed.Add(new ParsedFile(candidates[i].Path, result));
            }
        }

        return parsed;
    }

    /// <summary>
    ///     One file's parse result; null when the file cannot be read.
    /// </summary>
    private async Task<ParseResult?> ReadAndParseAsync(string path, LanguageDefinition language, CancellationToken cancellationToken)
    {
        string source;
        try
        {
            source = await File.ReadAllTextAsync(path, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Unreadable or vanished files are skipped; parser and native faults still fail the build.
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();

        return _parser.Parse(language, source);
    }

    /// <summary>
    ///     The map of the ranked <paramref name="entries" /> within <paramref name="tokenBudget" />: lines go in rank order,
    ///     and a line that does not fit is skipped.
    /// </summary>
    private static RepoMapSnapshot Render(IEnumerable<RepoMapEntry> entries, int tokenBudget, CancellationToken cancellationToken)
    {
        const string heading = "Repository map (one-based line:column):\n";
        var text = new StringBuilder(heading);
        long bytes = Encoding.UTF8.GetByteCount(heading);
        var included = new List<RepoMapEntry>();
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var definition = entry.Definition;
            var line = string.Create(
                CultureInfo.InvariantCulture,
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
    ///     <paramref name="name" />: the shortest one, the lowest index among equals; null when none does.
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

    private static string Escape(string text)
    {
        return text.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal)
            .Replace("\t", "\\t", StringComparison.Ordinal);
    }

    /// <summary>A definition of one file, with its index in that file's definitions.</summary>
    private readonly record struct IndexedDefinition(SymbolDefinition Definition, int Index);

    /// <summary>A definition with the index of its file.</summary>
    private readonly record struct LocatedDefinition(SymbolDefinition Definition, int File);

    /// <summary>A parsed file, by full path.</summary>
    private sealed record ParsedFile(string Path, ParseResult Result);

    /// <summary>
    ///     The parsed files' definitions in map order and the reference edges between them. Nodes
    ///     <c>0 .. Definitions.Length - 1</c> are the definitions; after them, each file has a node for its top-level
    ///     references.
    /// </summary>
    private sealed class DefinitionGraph
    {
        private readonly List<IndexedDefinition>?[] _byFile;
        private readonly Dictionary<string, int[]> _byName;
        private readonly bool[] _definitionIsTest;
        private readonly bool[] _fileIsTest;
        private readonly int[] _fileOf;
        private readonly List<ParsedFile> _files;
        private readonly Dictionary<string, HashSet<int>> _filesByName = new(StringComparer.Ordinal);
        private readonly string[] _relativePaths;

        public DefinitionGraph(string root, List<ParsedFile> files)
        {
            _files = files;

            // Each file's relative path, once.
            _relativePaths = new string[files.Count];
            _fileIsTest = new bool[files.Count];
            for (var i = 0; i < files.Count; i++)
            {
                _relativePaths[i] = Path.GetRelativePath(root, files[i].Path);
                _fileIsTest[i] = IsTestPath(_relativePaths[i]);
            }

            var located = Locate();
            Definitions = new SymbolDefinition[located.Length];
            _fileOf = new int[located.Length];
            _byFile = new List<IndexedDefinition>?[files.Count];
            var byNameList = new Dictionary<string, List<int>>(StringComparer.Ordinal);
            for (var i = 0; i < located.Length; i++)
            {
                Index(located[i], i, byNameList);
            }

            _byName = byNameList.ToDictionary(pair => pair.Key, pair => pair.Value.ToArray(), StringComparer.Ordinal);

            _definitionIsTest = new bool[Definitions.Length];
            for (var i = 0; i < Definitions.Length; i++)
            {
                _definitionIsTest[i] = _fileIsTest[_fileOf[i]];
            }

            // Outgoing edges per node, created on a node's first edge.
            Edges = new Dictionary<int, double>?[NodeCount];
            ResolvedReferences = new double[NodeCount];
        }

        /// <summary>The definitions in map order.</summary>
        public SymbolDefinition[] Definitions { get; }

        /// <summary>Each node's outgoing edge weights by target node; null until the node's first edge.</summary>
        public Dictionary<int, double>?[] Edges { get; }

        /// <summary>Each node's number of references that name a definition.</summary>
        public double[] ResolvedReferences { get; }

        private int NodeCount => Definitions.Length + _files.Count;

        /// <summary>
        ///     The personalized teleportation vector, summing to 1: a test definition or file gets a tenth of the weight.
        /// </summary>
        public double[] Teleportation()
        {
            var v = new double[NodeCount];
            for (var i = 0; i < Definitions.Length; i++)
            {
                v[i] = _definitionIsTest[i] ? 0.1 : 1.0;
            }

            for (var i = 0; i < _files.Count; i++)
            {
                v[Definitions.Length + i] = _fileIsTest[i] ? 0.1 : 1.0;
            }

            var sumV = v.Sum();
            for (var i = 0; i < v.Length; i++)
            {
                v[i] /= sumV;
            }

            return v;
        }

        /// <summary>
        ///     Adds an edge for each reference, file by file, from its innermost enclosing declaration (or its file's node) to
        ///     every definition of its name.
        /// </summary>
        public void AddReferences(CancellationToken cancellationToken)
        {
            for (var fileIndex = 0; fileIndex < _files.Count; fileIndex++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                AddFileReferences(fileIndex, cancellationToken);
            }
        }

        /// <summary>
        ///     The definitions with their ranks, highest first.
        /// </summary>
        public IEnumerable<RepoMapEntry> RankedEntries(double[] ranks)
        {
            var slashPaths = _relativePaths.Select(path => path.Replace(Path.DirectorySeparatorChar, '/')).ToArray();

            return Definitions.Select((definition, index) => new RepoMapEntry(definition, slashPaths[_fileOf[index]], ranks[index]))

                // Equal ranks have a stable path/location/name order even in symmetric cycles.
                .OrderByDescending(e => Math.Round(e.Rank, 12))
                .ThenBy(e => IsTestPath(e.RelativePath) ? 1 : 0)
                .ThenBy(e => e.RelativePath, StringComparer.Ordinal)
                .ThenBy(e => e.Definition.NameRange.Start.Offset)
                .ThenBy(e => e.Definition.Kind, StringComparer.Ordinal)
                .ThenBy(e => e.Definition.Name, StringComparer.Ordinal);
        }

        /// <summary>
        ///     Every file's definitions with their file's index, in map order: relative path, then declaration and name
        ///     start, kind and name.
        /// </summary>
        private LocatedDefinition[] Locate()
        {
            return _files
                .SelectMany((file, fileIndex) => SymbolIndex.ProjectDefinitions(file.Path, file.Result.Captures)
                    .Select(definition => new LocatedDefinition(definition, fileIndex)))
                .OrderBy(d => _relativePaths[d.File], StringComparer.Ordinal)
                .ThenBy(d => d.Definition.DeclarationRange.Start.Offset).ThenBy(d => d.Definition.NameRange.Start.Offset)
                .ThenBy(d => d.Definition.Kind, StringComparer.Ordinal).ThenBy(d => d.Definition.Name, StringComparer.Ordinal).ToArray();
        }

        /// <summary>
        ///     Records the definition at <paramref name="index" /> under its file and its name.
        /// </summary>
        private void Index(LocatedDefinition located, int index, Dictionary<string, List<int>> byName)
        {
            var (definition, file) = located;
            Definitions[index] = definition;
            _fileOf[index] = file;
            (_byFile[file] ??= []).Add(new IndexedDefinition(definition, index));
            if (!byName.TryGetValue(definition.Name, out var indexes))
            {
                byName[definition.Name] = indexes = [];
            }

            indexes.Add(index);
            if (!_filesByName.TryGetValue(definition.Name, out var nameFiles))
            {
                _filesByName[definition.Name] = nameFiles = [];
            }

            nameFiles.Add(file);
        }

        private void AddFileReferences(int fileIndex, CancellationToken cancellationToken)
        {
            var file = _files[fileIndex];
            var sourceMultiplier = _fileIsTest[fileIndex] ? 0.1 : 1.0;

            // In definition order, which within a file is declaration-start order.
            var local = _byFile[fileIndex] ?? [];
            var declarationNames = local.Select(d => (d.Definition.Name, d.Definition.NameRange)).ToHashSet();
            foreach (var reference in file.Result.Captures
                         .Where(c => c.CaptureName.StartsWith("reference.", StringComparison.Ordinal))

                         // Some queries also capture declaration names as references. Recursive calls
                         // have a different name range and must retain their genuine self-edge.
                         .Where(c => !declarationNames.Contains((c.Name, c.NameRange)))
                         .DistinctBy(c => (c.Name, c.NameRange)))
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!_byName.TryGetValue(reference.Name, out var targets))
                {
                    continue;
                }

                var distinctFileCount = _filesByName[reference.Name].Count;
                var source = Owner(local, reference.NameRange) ?? Definitions.Length + fileIndex;
                ResolvedReferences[source] += 1.0;
                var outgoing = Edges[source] ??= [];
                foreach (var target in targets)
                {
                    var targetMultiplier = _definitionIsTest[target] ? 0.1 : 1.0;
                    var weight = 1.0 / (targets.Length * distinctFileCount) * sourceMultiplier * targetMultiplier;
                    CollectionsMarshal.GetValueRefOrAddDefault(outgoing, target, out _) += weight;
                }
            }
        }
    }

    /// <summary>
    ///     PageRank over the reference edges, with damping 0.85 and personalized teleportation, at most 100 iterations.
    ///     Each node's outgoing weight is divided by its resolved reference count.
    /// </summary>
    private sealed class PageRank
    {
        private const double _Damping = 0.85;

        private readonly double[] _resolvedReferences;
        private readonly int[][] _targets;
        private readonly double[] _teleportation;
        private readonly double[] _totals;
        private readonly double[][] _weights;

        public PageRank(Dictionary<int, double>?[] edges, double[] resolvedReferences, double[] teleportation)
        {
            _resolvedReferences = resolvedReferences;
            _teleportation = teleportation;

            // Each node's edges in target order, summed in that order, as the sorted per-node maps they replace did.
            var count = edges.Length;
            _targets = new int[count][];
            _weights = new double[count][];
            _totals = new double[count];
            for (var source = 0; source < count; source++)
            {
                if (edges[source] is not { } outgoing)
                {
                    _targets[source] = [];
                    _weights[source] = [];

                    continue;
                }

                _targets[source] = outgoing.Keys.ToArray();
                _weights[source] = outgoing.Values.ToArray();
                Array.Sort(_targets[source], _weights[source]);
                var total = 0.0;
                foreach (var weight in _weights[source])
                {
                    total += weight;
                }

                _totals[source] = total;
            }
        }

        public double[] Run(CancellationToken cancellationToken)
        {
            var ranks = (double[])_teleportation.Clone();
            for (var iteration = 0; iteration < 100; iteration++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var next = Iterate(ranks, cancellationToken);

                var difference = 0.0;
                for (var i = 0; i < next.Length; i++)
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

        /// <summary>One iteration from <paramref name="ranks" />.</summary>
        private double[] Iterate(double[] ranks, CancellationToken cancellationToken)
        {
            var count = ranks.Length;
            var teleportDangling = 1 - _Damping + _Damping * TeleportedMass(ranks);
            var next = new double[count];
            for (var i = 0; i < count; i++)
            {
                next[i] = teleportDangling * _teleportation[i];
            }

            for (var source = 0; source < count; source++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (_totals[source] == 0)
                {
                    continue;
                }

                var sourceTargets = _targets[source];
                var sourceWeights = _weights[source];
                for (var e = 0; e < sourceTargets.Length; e++)
                {
                    next[sourceTargets[e]] += _Damping * ranks[source] * sourceWeights[e] / _resolvedReferences[source];
                }
            }

            return next;
        }

        /// <summary>
        ///     The rank that teleports instead of following an edge: all of a dangling node's, and the part of a node's that
        ///     its down-weighted edges do not carry.
        /// </summary>
        private double TeleportedMass(double[] ranks)
        {
            var dangling = 0.0;
            var leaked = 0.0;
            for (var i = 0; i < ranks.Length; i++)
            {
                if (_totals[i] == 0)
                {
                    dangling += ranks[i];
                }
            }

            // Down-weighted edges carry less than a full reference; the remainder teleports like dangling mass.
            for (var i = 0; i < ranks.Length; i++)
            {
                if (_totals[i] > 0)
                {
                    leaked += ranks[i] * Math.Max(0, 1 - _totals[i] / _resolvedReferences[i]);
                }
            }

            return dangling + leaked;
        }
    }
}
