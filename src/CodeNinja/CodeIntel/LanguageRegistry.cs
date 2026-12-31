using TreeSitter;
using Grammars = TreeSitter.Grammars;

namespace CodeNinja.CodeIntel;

public sealed class LanguageRegistry
{
    private readonly Dictionary<string, LanguageDefinition> _extensions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Func<Language>> _grammars = new(StringComparer.Ordinal);

    private LanguageRegistry()
    {
        // In the pinned C# grammar only these nodes can enclose declarations, except through #if.
        Register("C#", "c-sharp", [".cs"], static () => Grammars.CSharp.CSharpGrammar.Language, supplement: true,
            traversal: new DefinitionTraversal(static type => type is "compilation_unit" or "declaration_list" or "namespace_declaration"
                or "class_declaration" or "interface_declaration" or "record_declaration" or "struct_declaration"
                or "extension_declaration" or "extension_body", CanPruneCSharp));
        Register("Go", "go", [".go"], static () => Grammars.Go.GoGrammar.Language);
        Register("Python", "python", [".py", ".pyi"], static () => Grammars.Python.PythonGrammar.Language);
        Register("Rust", "rust", [".rs"], static () => Grammars.Rust.RustGrammar.Language);
        Register("TypeScript", "typescript", [".ts", ".mts", ".cts"], static () => Grammars.TypeScript.TypeScriptGrammar.Language, supplement: true);
        Register("TypeScript TSX", "tsx", [".tsx"], static () => Grammars.Tsx.TsxGrammar.Language, supplement: true);
        Register("JavaScript", "javascript", [".js", ".jsx", ".mjs", ".cjs"], static () => Grammars.JavaScript.JavaScriptGrammar.Language);
        Register("Bash", "bash", [".sh", ".bash", ".bashrc", ".bash_profile", ".bash_login", ".bash_logout", ".bash_aliases"], static () => Grammars.Bash.BashGrammar.Language);
        // Extension lookup is case insensitive. Treat .h (and .H) as C; use explicit C++ header suffixes for C++.
        Register("C", "c", [".c", ".h"], static () => Grammars.C.CGrammar.Language, supplement: true);
        Register("C++", "cpp", [".cpp", ".cc", ".cxx", ".c++", ".hpp", ".hh", ".hxx", ".h++", ".ipp", ".tpp", ".inl", ".ixx", ".cppm"], static () => Grammars.Cpp.CppGrammar.Language, supplement: true);
        Register("CSS", "css", [".css"], static () => Grammars.Css.CssGrammar.Language);
        Register("HTML", "html", [".html", ".htm"], static () => Grammars.Html.HtmlGrammar.Language);
        Register("JSON", "json", [".json"], static () => Grammars.Json.JsonGrammar.Language, traversal: new DefinitionTraversal(static _ => false));
        Register("Razor", "razor", [".razor", ".cshtml"], static () => Grammars.Razor.RazorGrammar.Language);
        Register("Swift", "swift", [".swift"], static () => Grammars.Swift.SwiftGrammar.Language);
        Register("TOML", "toml", [".toml"], static () => Grammars.Toml.TomlGrammar.Language);

        Definitions = Array.AsReadOnly(_extensions.Values.Distinct().ToArray());
    }

    public static LanguageRegistry Default { get; } = new();
    public IReadOnlyList<LanguageDefinition> Definitions { get; }

    // Keep the large generated tables lazy. Explicit factories also root the grammar types for Native AOT.
    private void Register(
        string name,
        string grammar,
        string[] extensions,
        Func<Language> load,
        bool supplement = false,
        DefinitionTraversal? traversal = null)
    {
        var family = grammar == "tsx" ? "typescript" : grammar;
        var resource = $"CodeNinja.CodeIntel.Queries.{family}";
        var definition = new LanguageDefinition(name, grammar, extensions, resource + ".tags.scm", supplementQueryResourceName: supplement ? resource + ".supplement.scm" : null)
        {
            Traversal = traversal
        };
        _grammars.Add(grammar, load);
        foreach (var extension in definition.Extensions)
        {
            _extensions.Add(extension, definition);
        }
    }

    private static bool CanPruneCSharp(ReadOnlySpan<char> source)
    {
        // A conditional directive can introduce declarations even inside a statement block.
        while (source.IndexOf('#') is var index && index >= 0)
        {
            source = source[(index + 1)..].TrimStart();
            if (source.StartsWith("if", StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    internal Language LoadGrammar(string grammar) => _grammars[grammar]();

    public LanguageDefinition? FindByPath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);

        var extensions = _extensions.GetAlternateLookup<ReadOnlySpan<char>>();

        return extensions.TryGetValue(Path.GetExtension(path.AsSpan()), out var language) ? language : null;
    }
}
