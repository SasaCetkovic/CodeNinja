namespace CodeNinja.CodeIntel;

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
        Bundled("C#", "c-sharp", [".cs"], supplement: true),
        Bundled("Go", "go", [".go"]),
        Bundled("Python", "python", [".py"]),
        Bundled("Rust", "rust", [".rs"]),
        Bundled("TypeScript", "typescript", [".ts"], supplement: true),
        Bundled("TypeScript TSX", "tsx", [".tsx"], supplement: true),
        Bundled("JavaScript", "javascript", [".js", ".jsx", ".mjs", ".cjs"]),
        Bundled("Bash", "bash", [".sh", ".bash", ".bashrc", ".bash_profile", ".bash_login", ".bash_logout", ".bash_aliases"]),
        // Extension lookup is case insensitive. Treat .h (and .H) as C; use explicit C++ header suffixes for C++.
        Bundled("C", "c", [".c", ".h"], supplement: true),
        Bundled("C++", "cpp", [".cpp", ".cc", ".cxx", ".c++", ".hpp", ".hh", ".hxx", ".h++", ".ipp", ".tpp", ".inl", ".ixx", ".cppm"], supplement: true),
        Bundled("CSS", "css", [".css"]),
        Bundled("HTML", "html", [".html", ".htm"]),
        Bundled("JSON", "json", [".json"]),
        Bundled("Razor", "razor", [".razor", ".cshtml"]),
        .. PlatformGrammars()
    ]);

    private static LanguageDefinition Bundled(string name, string grammar, string[] extensions, bool supplement = false)
    {
        var family = grammar == "tsx" ? "typescript" : grammar;
        var resource = $"CodeNinja.CodeIntel.Queries.{family}";

        return new LanguageDefinition(name, grammar, extensions, resource + ".tags.scm", supplementQueryResourceName: supplement ? resource + ".supplement.scm" : null);
    }

    private static IEnumerable<LanguageDefinition> PlatformGrammars()
    {
        // TreeSitter.DotNet 1.3.0 ships TOML only on Windows. Its Windows Swift DLL uses unsupported ABI 10.
        if (OperatingSystem.IsWindows())
        {
            yield return Bundled("TOML", "toml", [".toml"]);
        }
        else if (Optional("TOML", "toml", ".toml") is { } toml)
        {
            yield return toml;
        }

        if (Optional("Swift", "swift", ".swift") is { } swift)
        {
            yield return swift;
        }
    }

    internal static string OptionalGrammarPath(string grammar)
    {
        // Only look inside the application installation, never the project or the system library search path.
        var filename = OperatingSystem.IsWindows() ? $"tree-sitter-{grammar}.dll"
            : OperatingSystem.IsMacOS() ? $"libtree-sitter-{grammar}.dylib" : $"libtree-sitter-{grammar}.so";

        return Path.Combine(AppContext.BaseDirectory, "CodeIntel", "Grammars", filename);
    }

    private static LanguageDefinition? Optional(string name, string grammar, string extension)
    {
        var path = OptionalGrammarPath(grammar);
        if (!File.Exists(path))
        {
            return null;
        }

        var definition = new LanguageDefinition(name, grammar, [extension], $"CodeNinja.CodeIntel.Queries.{grammar}.tags.scm") { NativeLibraryPath = path };
        try
        {
            // Check ABI and query compatibility once, before advertising the language to any tool.
            new CodeParser().Parse(definition, string.Empty);
            return definition;
        }
        catch (CodeParserException)
        {
            return null;
        }
    }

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