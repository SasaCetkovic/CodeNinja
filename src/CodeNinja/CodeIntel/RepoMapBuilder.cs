using System.Globalization;
using System.Text;

namespace CodeNinja.CodeIntel;

/// <summary>
/// Builds a definition/reference graph from supplied files using the shared registry and captures.
/// Discovery belongs to the caller. Each reference transfers weight from its innermost declaration
/// (or a file node for top-level references) equally to all definitions of that exact name.
/// PageRank uses damping 0.85, uniform teleportation and uniform redistribution of dangling weight.
/// </summary>
public sealed class RepoMapBuilder
{
    private readonly LanguageRegistry _registry;
    private readonly CodeParser _parser;

    public RepoMapBuilder(LanguageRegistry? registry = null, CodeParser? parser = null)
    {
        _registry = registry ?? LanguageRegistry.Default;
        _parser = parser ?? new CodeParser();
    }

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

        var definitions = parsed.SelectMany(file => file.Result.Captures
            .Where(c => c.CaptureName.StartsWith("definition.", StringComparison.Ordinal))
            .GroupBy(c => (c.Name, c.NodeRange))
            .Select(group => group.OrderBy(c => c.CaptureName == "definition.method" ? 0 : 1)
                .ThenBy(c => c.CaptureName, StringComparer.Ordinal).First())
            .Select(c => new SymbolDefinition(file.Path, c.CaptureName["definition.".Length..],
                c.Name, c.NameRange, c.NodeRange)))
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
        var edges = Enumerable.Range(0, definitions.Length + parsed.Count)
            .Select(_ => new SortedDictionary<int, double>()).ToArray();
        for (var fileIndex = 0; fileIndex < parsed.Count; fileIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var file = parsed[fileIndex];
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
                var owner = local.Where(d => d.Definition.DeclarationRange.Start.Offset <= reference.NameRange.Start.Offset
                        && d.Definition.DeclarationRange.End.Offset >= reference.NameRange.End.Offset)
                    .OrderBy(d => d.Definition.DeclarationRange.End.Offset - d.Definition.DeclarationRange.Start.Offset)
                    .ThenBy(d => d.Index).Select(d => (int?)d.Index).FirstOrDefault();
                var outgoing = edges[owner ?? definitions.Length + fileIndex];
                foreach (var target in targets)
                    outgoing[target] = outgoing.GetValueOrDefault(target) + 1.0 / targets.Length;
            }
        }

        var ranks = Rank(edges, cancellationToken);
        var entries = definitions.Select((definition, index) => new RepoMapEntry(definition,
                Path.GetRelativePath(root, definition.FilePath).Replace(Path.DirectorySeparatorChar, '/'), ranks[index]))
            // Equal ranks have a stable path/location/name order even in symmetric cycles.
            .OrderByDescending(e => Math.Round(e.Rank, 12))
            .ThenBy(e => e.RelativePath, StringComparer.Ordinal)
            .ThenBy(e => e.Definition.NameRange.Start.Offset)
            .ThenBy(e => e.Definition.Kind, StringComparer.Ordinal)
            .ThenBy(e => e.Definition.Name, StringComparer.Ordinal);

        const string heading = "Repository map (one-based line:column):\n";
        var text = new StringBuilder(heading);
        var bytes = Encoding.UTF8.GetByteCount(heading) + 2;
        var included = new List<RepoMapEntry>();
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var definition = entry.Definition;
            var line = string.Create(CultureInfo.InvariantCulture,
                $"{Escape(entry.RelativePath)}:{definition.NameLine}:{definition.NameRange.Start.Column + 1}: {Escape(definition.Kind)} {Escape(definition.Name)}\n");
            var lineBytes = Encoding.UTF8.GetByteCount(line);
            if ((long)bytes + lineBytes > tokenBudget) continue;
            text.Append(line);
            bytes += lineBytes;
            included.Add(entry);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return included.Count == 0 ? RepoMapSnapshot.Empty : new RepoMapSnapshot(text.ToString(), included);
    }

    private static double[] Rank(SortedDictionary<int, double>[] edges, CancellationToken cancellationToken)
    {
        const double damping = 0.85;
        var count = edges.Length;
        var ranks = Enumerable.Repeat(1.0 / count, count).ToArray();
        var totals = edges.Select(e => e.Values.Sum()).ToArray();
        for (var iteration = 0; iteration < 100; iteration++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var dangling = Enumerable.Range(0, count).Where(i => totals[i] == 0).Sum(i => ranks[i]);
            var next = Enumerable.Repeat((1 - damping + damping * dangling) / count, count).ToArray();
            for (var source = 0; source < count; source++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (totals[source] == 0) continue;
                foreach (var (target, weight) in edges[source])
                    next[target] += damping * ranks[source] * weight / totals[source];
            }
            var difference = Enumerable.Range(0, count).Sum(i => Math.Abs(next[i] - ranks[i]));
            ranks = next;
            if (difference < 1e-12) break;
        }
        return ranks;
    }

    private static string Escape(string text) => text.Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal)
        .Replace("\t", "\\t", StringComparison.Ordinal);
}
