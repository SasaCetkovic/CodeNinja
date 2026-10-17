using System.Reflection;

namespace CodeNinja.CodeIntel;

/// <summary>A language registration is data, including the assembly containing its embedded query.</summary>
public sealed class LanguageDefinition
{
    private readonly Lazy<string> _tagsQuery;

    public LanguageDefinition(
        string name,
        string grammarName,
        IEnumerable<string> extensions,
        string queryResourceName,
        Assembly? queryAssembly = null)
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
        QueryAssembly = queryAssembly ?? typeof(LanguageDefinition).Assembly;

        // Read once; a failed read is not cached, so every call reports it again.
        _tagsQuery = new Lazy<string>(ReadTagsQuery, LazyThreadSafetyMode.PublicationOnly);
    }

    public string Name { get; }
    public string GrammarName { get; }
    public IReadOnlyList<string> Extensions { get; }
    private string QueryResourceName { get; }
    public Assembly QueryAssembly { get; }

    /// <summary>The embedded tags query text, read from the assembly on first use.</summary>
    public string LoadTagsQuery()
    {
        return _tagsQuery.Value;
    }

    private string ReadTagsQuery()
    {
        using var stream = QueryAssembly.GetManifestResourceStream(QueryResourceName)
                           ?? throw new InvalidOperationException($"Embedded tags query '{QueryResourceName}' for '{Name}' was not found in '{QueryAssembly.GetName().Name}'.");

        using var reader = new StreamReader(stream);
        var query = reader.ReadToEnd();

        if (string.IsNullOrWhiteSpace(query))
        {
            throw new InvalidOperationException($"Embedded tags query '{QueryResourceName}' for '{Name}' is empty.");
        }

        return query;
    }
}
