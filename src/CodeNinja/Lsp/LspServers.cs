using CodeNinja.Config;

namespace CodeNinja.Lsp;

/// <summary>
///     One language server: its <c>lsp.servers</c> id, the language label errors name, the LSP <c>languageId</c> of each
///     file extension it serves, the command that starts it, and its project files (a file name, or <c>*.ext</c> for an
///     extension), whose changes it is told about along with its source files'.
/// </summary>
public sealed record LspServerDefinition(
    string Id,
    string Language,
    IReadOnlyDictionary<string, string> LanguageIds,
    string Command,
    IReadOnlyList<string> Args,
    IReadOnlyList<string> ProjectFiles)
{
    /// <summary>Whether this server serves <paramref name="path" />, by its extension (ignoring case).</summary>
    public bool Serves(string path)
    {
        return LanguageIdOf(path) is not null;
    }

    /// <summary>Whether <paramref name="path" /> is one of this server's project files, such as <c>go.mod</c>.</summary>
    public bool IsProjectFile(string path)
    {
        var name = Path.GetFileName(path);

        return ProjectFiles.Any(pattern => pattern.StartsWith("*.", StringComparison.Ordinal)
            ? name.EndsWith(pattern[1..], StringComparison.OrdinalIgnoreCase)
            : string.Equals(name, pattern, ProjectPaths.Comparison));
    }

    /// <summary>The LSP <c>languageId</c> of <paramref name="path" />; null when this server does not serve it.</summary>
    public string? LanguageIdOf(string path)
    {
        return LanguageIds.GetValueOrDefault(Path.GetExtension(path));
    }
}

/// <summary>
///     The built-in language server table: the one data source for routing a file to its server, for the
///     <c>lsp.servers</c> overrides and for the errors that name a server.
/// </summary>
public static class LspServers
{
    /// <summary>The languages the table covers, as the unsupported-file error names them.</summary>
    public const string SupportedLanguages = "C#, Go, Python, Rust, TypeScript/TSX and JavaScript/JSX";

    /// <summary>The servers in <see cref="LspSettings.ServerIds" /> order, with their default commands.</summary>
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

    /// <summary>
    ///     The server for <paramref name="path" />, by extension, with its command and arguments replaced by the matching
    ///     <c>lsp.servers</c> entry (id matched ignoring case) when <paramref name="settings" /> has one; null when no
    ///     server serves the file.
    /// </summary>
    public static LspServerDefinition? FindByPath(string path, LspSettings? settings = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        var server = BuiltIn.FirstOrDefault(s => s.Serves(path));

        return server is null ? null : WithOverride(server, settings);
    }

    /// <summary><paramref name="server" /> with the command of its <c>lsp.servers</c> entry, when there is one.</summary>
    public static LspServerDefinition WithOverride(LspServerDefinition server, LspSettings? settings)
    {
        ArgumentNullException.ThrowIfNull(server);
        var entry = settings?.Servers?.FirstOrDefault(e => string.Equals(e.Key, server.Id, StringComparison.OrdinalIgnoreCase)).Value;

        return string.IsNullOrWhiteSpace(entry?.Command)
            ? server
            : server with { Command = entry.Command, Args = (entry.Args ?? []).ToArray() };
    }

    /// <summary>The language ids of a server's file extensions, the extensions matched ignoring case.</summary>
    private static Dictionary<string, string> Ids(Dictionary<string, string> ids)
    {
        return new Dictionary<string, string>(ids, StringComparer.OrdinalIgnoreCase);
    }
}
