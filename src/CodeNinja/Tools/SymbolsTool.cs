using CodeNinja.CodeIntel;
using CodeNinja.Search;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tools;

/// <summary>Current file outlines and exact repository definition lookup.</summary>
public sealed class SymbolsTool
{
    public const string Name = "Symbols";

    private const string Description =
        "Lists definitions captured by registered tags queries in a file, including nested definitions, " +
        "or finds every captured repository definition of an exact name. " +
        "Some declaration kinds are not indexed, and malformed source may produce incomplete results. " +
        "Provide exactly one of file_path (absolute path) or name (case-sensitive exact match). " +
        "Outlines show inclusive one-based declaration line ranges; name lookup shows the symbol's name line. " +
        "Supports C#, Go, Python, Rust, TypeScript/TSX and JavaScript/JSX. Repository lookup always respects ignore files. " +
        "Reads current disk content on each call.";

    private const string Schema = """
                                  {
                                    "type": "object",
                                    "properties": {
                                      "file_path": { "type": "string", "description": "The absolute path of the file to outline" },
                                      "name": { "type": "string", "minLength": 1, "pattern": "\\S", "description": "The exact, case-sensitive definition name to find in the repository" }
                                    },
                                    "oneOf": [ { "required": ["file_path"] }, { "required": ["name"] } ],
                                    "additionalProperties": false
                                  }
                                  """;

    private readonly SymbolIndex _index;

    private readonly string _projectRoot;

    public SymbolsTool(string projectRoot, SymbolIndex? index = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        _projectRoot = Path.GetFullPath(projectRoot);
        _index = index ?? new SymbolIndex();
    }

    public ToolFunction Create()
    {
        return new ToolFunction(Name, Description, Schema, "read", ExecuteAsync);
    }

    public List<string> BuildArguments()
    {
        return RepositoryFiles.BuildArguments(_projectRoot);
    }

    public async Task<string> ExecuteAsync(AIFunctionArguments args, CancellationToken cancellationToken)
    {
        if (args.ContainsKey("file_path") == args.ContainsKey("name"))
            return "error: provide exactly one of file_path or name";

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (args.ContainsKey("file_path"))
            {
                var path = ToolArgs.GetString(args, "file_path") ?? string.Empty;

                if (!Path.IsPathFullyQualified(path)) return "error: file_path must be an absolute path";
                path = Path.GetFullPath(path);

                if (Directory.Exists(path)) return $"error: {path} is a directory";
                if (!File.Exists(path)) return $"error: file not found: {path}";
                if (!_index.SupportsPath(path)) return $"Unsupported source file: {path}";

                var outline = await _index.ReadFileAsync(path, cancellationToken).ConfigureAwait(false);

                return outline.Count == 0
                    ? $"No definitions found in {path}"
                    : string.Join('\n', outline.Select(d => $"{d.FilePath}:{d.StartLine}-{d.EndLine}: {d.Kind} {d.Name}"));
            }

            var name = ToolArgs.GetString(args, "name");

            if (string.IsNullOrWhiteSpace(name)) return "error: name must not be blank";

            List<string> files;
            try
            {
                files = await RepositoryFiles.DiscoverAsync(_projectRoot, null, cancellationToken).ConfigureAwait(false);
            }
            catch (SearchException ex)
            {
                return $"error: repository discovery failed: {ex.Message}";
            }

            var definitions = await _index.BuildAsync(files, cancellationToken).ConfigureAwait(false);
            var matches = definitions.Where(d => string.Equals(d.Name, name, StringComparison.Ordinal)).ToArray();

            return matches.Length == 0
                ? $"No definitions found for name '{name}'"
                : string.Join('\n', matches.Select(d => $"{d.FilePath}:{d.NameLine}: {d.Kind} {d.Name}"));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return $"error: Symbols failed: {ex.Message}";
        }
    }
}