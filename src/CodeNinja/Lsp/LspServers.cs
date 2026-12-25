namespace CodeNinja.Lsp;

public sealed record LspServerDefinition(
    string Id,
    string Language,
    IReadOnlyDictionary<string, string> LanguageIds,
    string Command,
    IReadOnlyList<string> Args,
    IReadOnlyList<string> ProjectFiles)
{
    public bool Serves(string path)
    {
        return LanguageIdOf(path) is not null;
    }

    public bool IsProjectFile(string path)
    {
        var name = Path.GetFileName(path);

        return ProjectFiles.Any(pattern => pattern.StartsWith("*.", StringComparison.Ordinal)
            ? name.EndsWith(pattern[1..], StringComparison.OrdinalIgnoreCase)
            : string.Equals(name, pattern, ProjectPaths.Comparison));
    }

    public string? LanguageIdOf(string path)
    {
        return LanguageIds.GetValueOrDefault(Path.GetExtension(path));
    }
}

public static class LspServers
{
    public const string SupportedLanguages = "C#, Go, Python, Rust, TypeScript/TSX and JavaScript/JSX";

    // Keep this order in sync with LspSettings.ServerIds.
    public static IReadOnlyList<LspServerDefinition> BuiltIn { get; } =
    [
        new(
            "csharp",
            "C#",
            Ids(new() { { ".cs", "csharp" } }),
            "csharp-ls",
            [],
            ["*.csproj", "*.sln", "*.slnx", "Directory.Build.props", "Directory.Packages.props"]),
        new("go", "Go", Ids(new() { { ".go", "go" } }), "gopls", [], ["go.mod", "go.sum", "go.work"]),
        new(
            "python",
            "Python",
            Ids(new() { { ".py", "python" }, { ".pyi", "python" } }),
            "pyright-langserver",
            ["--stdio"],
            ["pyproject.toml", "pyrightconfig.json"]),
        new("rust", "Rust", Ids(new() { { ".rs", "rust" } }), "rust-analyzer", [], ["Cargo.toml", "Cargo.lock"]),
        new(
            "typescript",
            "TypeScript",
            Ids(new()
            {
                { ".ts", "typescript" },
                { ".mts", "typescript" },
                { ".cts", "typescript" },
                { ".tsx", "typescriptreact" },
                { ".js", "javascript" },
                { ".mjs", "javascript" },
                { ".cjs", "javascript" },
                { ".jsx", "javascriptreact" }
            }),
            "tsc",
            ["--lsp", "--stdio"],
            ["package.json", "tsconfig.json", "jsconfig.json"])
    ];

    public static LspServerDefinition? FindByPath(string path, LspSettings? settings = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        var server = BuiltIn.FirstOrDefault(s => s.Serves(path));

        return server is null ? null : WithOverride(server, settings);
    }

    public static LspServerDefinition WithOverride(LspServerDefinition server, LspSettings? settings)
    {
        ArgumentNullException.ThrowIfNull(server);
        var entry = settings?.Servers?.FirstOrDefault(e => string.Equals(e.Key, server.Id, StringComparison.OrdinalIgnoreCase)).Value;

        return string.IsNullOrWhiteSpace(entry?.Command)
            ? server
            : server with { Command = entry.Command, Args = (entry.Args ?? []).ToArray() };
    }

    private static Dictionary<string, string> Ids(Dictionary<string, string> ids)
    {
        return new Dictionary<string, string>(ids, StringComparer.OrdinalIgnoreCase);
    }
}
