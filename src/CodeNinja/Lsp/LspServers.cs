namespace CodeNinja.Lsp;

public sealed record LspServerDefinition(
    string Id,
    string Language,
    IReadOnlyDictionary<string, string> LanguageIds,
    string Command,
    IReadOnlyList<string> Args,
    IReadOnlyList<string> ProjectFiles,
    IReadOnlyList<string>? RootMarkers = null)
{
    public bool Serves(string path)
    {
        return LanguageIdOf(path) is not null;
    }

    public bool IsProjectFile(string path)
    {
        return Matches(ProjectFiles, path) || IsRootMarker(path);
    }

    internal bool IsRootMarker(string path)
    {
        return RootMarkers is not null && Matches(RootMarkers, path);
    }

    private static bool Matches(IReadOnlyList<string> patterns, string path)
    {
        var name = Path.GetFileName(path);

        return patterns.Any(pattern => pattern.StartsWith("*.", StringComparison.Ordinal)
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

    // Keep this order in sync with LspSettings.BuiltInServerIds.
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

    private static readonly IReadOnlyDictionary<string, LspServerDefinition> _defaults = BuiltIn
        .SelectMany(server => server.LanguageIds.Keys.Select(extension => (extension, server)))
        .ToDictionary(pair => pair.extension, pair => pair.server, StringComparer.OrdinalIgnoreCase);

    public static LspServerDefinition? FindByPath(string path, LspSettings? settings = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        return Resolve(settings).GetValueOrDefault(Path.GetExtension(path));
    }

    internal static IReadOnlyDictionary<string, LspServerDefinition> Resolve(LspSettings? settings)
    {
        if (settings?.Servers is not { Count: > 0 } configured) return _defaults;

        var entries = new Dictionary<string, LspServerSettings>(configured, StringComparer.OrdinalIgnoreCase);
        var byExtension = new Dictionary<string, LspServerDefinition>(StringComparer.OrdinalIgnoreCase);

        // Remove explicit mappings from the defaults before assigning them. This also keeps a displaced
        // built-in from sending watched-file events for extensions now owned by another server.
        var claimed = entries.Values.SelectMany(e => e.LanguageIds?.Keys ?? Enumerable.Empty<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var server in BuiltIn)
        {
            entries.Remove(server.Id, out var entry);
            var ids = Ids(entry?.LanguageIds ?? []);
            foreach (var (extension, languageId) in server.LanguageIds)
            {
                if (!claimed.Contains(extension)) ids.Add(extension, languageId);
            }

            var definition = server with
            {
                LanguageIds = ids,
                Command = entry?.Command ?? server.Command,
                Args = entry is null ? server.Args : entry.Args?.ToArray() ?? [],
                RootMarkers = entry?.RootMarkers?.ToArray()
            };
            foreach (var extension in ids.Keys) byExtension.Add(extension, definition);
        }

        // Settings validation requires both the command and extension map on a new server.
        foreach (var (id, entry) in entries)
        {
            var definition = new LspServerDefinition(id, id, Ids(entry.LanguageIds!), entry.Command!, entry.Args?.ToArray() ?? [], [], entry.RootMarkers?.ToArray());
            foreach (var extension in definition.LanguageIds.Keys) byExtension.Add(extension, definition);
        }

        return byExtension;
    }

    private static Dictionary<string, string> Ids(Dictionary<string, string> ids)
    {
        return new Dictionary<string, string>(ids, StringComparer.OrdinalIgnoreCase);
    }
}
