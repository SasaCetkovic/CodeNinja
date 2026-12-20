using System.Reflection;

namespace CodeNinja.CodeIntel;

/// <summary>A language registration is data, including the assembly containing its embedded query and optional supplement.</summary>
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

        // Read once; a failed read is not cached, so every call reports it again.
        _tagsQuery = new Lazy<string>(ReadTagsQuery, LazyThreadSafetyMode.PublicationOnly);
    }

    public string Name { get; }
    public string GrammarName { get; }
    public IReadOnlyList<string> Extensions { get; }
    private string QueryResourceName { get; }
    private string? SupplementQueryResourceName { get; }
    public Assembly QueryAssembly { get; }

    /// <summary>
    ///     The embedded tags query text, read from the assembly on first use, with the optional CodeNinja supplement
    ///     appended after a newline when configured.
    /// </summary>
    public string LoadTagsQuery()
    {
        return _tagsQuery.Value;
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
