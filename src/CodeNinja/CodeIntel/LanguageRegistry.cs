namespace CodeNinja.CodeIntel;

/// <summary>Extension routing and grammar/query selection, without language-specific parser logic.</summary>
public sealed class LanguageRegistry
{
    private readonly Dictionary<string, LanguageDefinition> _extensions = new(StringComparer.OrdinalIgnoreCase);

    private LanguageRegistry(IEnumerable<LanguageDefinition> definitions)
    {
        ArgumentNullException.ThrowIfNull(definitions);
        Definitions = Array.AsReadOnly(definitions.ToArray());
        foreach (var definition in Definitions)
        {
            ArgumentNullException.ThrowIfNull(definition);

            foreach (var extension in definition.Extensions)
            {
                if (!_extensions.TryAdd(extension, definition))
                {
                    throw new ArgumentException($"Extension '{extension}' has more than one language registration.", nameof(definitions));
                }
            }
        }
    }

    public IReadOnlyList<LanguageDefinition> Definitions { get; }

    public static LanguageRegistry Default { get; } = new([
        new LanguageDefinition("C#", "c-sharp", [".cs"], "CodeNinja.CodeIntel.Queries.c-sharp.tags.scm",
            supplementQueryResourceName: "CodeNinja.CodeIntel.Queries.c-sharp.supplement.scm"),
        new LanguageDefinition("Go", "go", [".go"], "CodeNinja.CodeIntel.Queries.go.tags.scm"),
        new LanguageDefinition("Python", "python", [".py"], "CodeNinja.CodeIntel.Queries.python.tags.scm"),
        new LanguageDefinition("Rust", "rust", [".rs"], "CodeNinja.CodeIntel.Queries.rust.tags.scm"),
        new LanguageDefinition("TypeScript", "typescript", [".ts"], "CodeNinja.CodeIntel.Queries.typescript.tags.scm",
            supplementQueryResourceName: "CodeNinja.CodeIntel.Queries.typescript.supplement.scm"),
        new LanguageDefinition("TypeScript TSX", "tsx", [".tsx"], "CodeNinja.CodeIntel.Queries.typescript.tags.scm",
            supplementQueryResourceName: "CodeNinja.CodeIntel.Queries.typescript.supplement.scm"),
        new LanguageDefinition("JavaScript", "javascript", [".js", ".jsx", ".mjs", ".cjs"], "CodeNinja.CodeIntel.Queries.javascript.tags.scm")
    ]);

    private LanguageDefinition? FindByExtension(string extension)
    {
        ArgumentNullException.ThrowIfNull(extension);

        return _extensions.GetValueOrDefault(extension);
    }

    public LanguageDefinition? FindByPath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);

        return FindByExtension(Path.GetExtension(path));
    }
}