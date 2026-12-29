using System.Reflection;
using System.Text;

namespace CodeNinja.CodeIntel;

// Only for rooted definition patterns. The original query still matches each candidate node.
internal sealed record DefinitionTraversal(Func<string, bool> IsContainer, Func<ReadOnlySpan<char>, bool>? CanUse = null);

public sealed class LanguageDefinition
{
    private readonly Lazy<string> _tagsQuery;

    public LanguageDefinition(
        string name,
        string grammarName,
        IEnumerable<string> extensions,
        string queryResourceName,
        Assembly? queryAssembly = null,
        string? supplementQueryResourceName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(grammarName);
        ArgumentException.ThrowIfNullOrWhiteSpace(queryResourceName);
        ArgumentNullException.ThrowIfNull(extensions);
        Name = name;
        GrammarName = grammarName;
        Extensions = Array.AsReadOnly(extensions.Select(e =>
        {
            if (string.IsNullOrWhiteSpace(e) || !e.StartsWith('.') || e.Length == 1)
            {
                throw new ArgumentException("Extensions must start with a dot and contain a suffix.", nameof(extensions));
            }

            return e;
        }).ToArray());

        if (Extensions.Count == 0)
        {
            throw new ArgumentException("At least one extension is required.", nameof(extensions));
        }

        QueryResourceName = queryResourceName;
        SupplementQueryResourceName = supplementQueryResourceName;
        QueryAssembly = queryAssembly ?? typeof(LanguageDefinition).Assembly;

        // PublicationOnly lets the next call retry a failed read.
        _tagsQuery = new Lazy<string>(ReadTagsQuery, LazyThreadSafetyMode.PublicationOnly);
    }

    public string Name { get; }
    public string GrammarName { get; }
    public IReadOnlyList<string> Extensions { get; }
    private string QueryResourceName { get; }
    private string? SupplementQueryResourceName { get; }
    public Assembly QueryAssembly { get; }
    internal DefinitionTraversal? Traversal { get; init; }

    public string LoadTagsQuery()
    {
        return _tagsQuery.Value;
    }

    // Only the pinned queries have this layout contract: each top-level pattern starts at column zero.
    // TreeSitterContractTests checks the slices against the grammar's own parsed pattern boundaries.
    internal string IndexQuery(string query)
    {
        if (!LanguageRegistry.Default.Definitions.Contains(this) || !query.Contains("@reference.", StringComparison.Ordinal))
        {
            return query;
        }

        var result = new StringBuilder(query.Length);
        var start = 0;
        foreach (var line in query.AsSpan().Split('\n'))
        {
            if (query.AsSpan()[line] is ['(' or '[', ..])
            {
                AppendDefinition(query.AsSpan(start, line.Start.Value - start));
                start = line.Start.Value;
            }
        }

        AppendDefinition(query.AsSpan(start));

        return result.ToString();

        void AppendDefinition(ReadOnlySpan<char> pattern)
        {
            if (pattern.Contains("@definition.", StringComparison.Ordinal))
            {
                result.Append(pattern);
            }
        }
    }

    private string ReadTagsQuery()
    {
        var query = ReadResource(QueryResourceName, "tags query");

        if (string.IsNullOrWhiteSpace(SupplementQueryResourceName))
        {
            return query;
        }

        var supplement = ReadResource(SupplementQueryResourceName, "supplement tags query");

        return query + "\n" + supplement;
    }

    private string ReadResource(string resourceName, string label)
    {
        using var stream = QueryAssembly.GetManifestResourceStream(resourceName)
                           ?? throw new InvalidOperationException($"Embedded {label} '{resourceName}' for '{Name}' was not found in '{QueryAssembly.GetName().Name}'.");

        using var reader = new StreamReader(stream);
        var text = reader.ReadToEnd();

        if (string.IsNullOrWhiteSpace(text))
        {
            throw new InvalidOperationException($"Embedded {label} '{resourceName}' for '{Name}' is empty.");
        }

        return text;
    }
}
