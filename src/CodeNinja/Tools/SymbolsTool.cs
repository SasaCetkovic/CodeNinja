using CodeNinja.CodeIntel;
using CodeNinja.Config;
using CodeNinja.Exceptions;
using CodeNinja.Search;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tools;

/// <summary>Current file outlines and exact repository definition lookup.</summary>
public sealed class SymbolsTool
{
    public const string Name = "Symbols";

    private const string _Description =
        "Lists definitions captured by registered tags queries in a file, including nested definitions, " +
        "or finds every captured repository definition of an exact name. " +
        "Some declaration kinds are not indexed, and malformed source may produce incomplete results. " +
        "Provide exactly one of file_path (absolute path) or name (case-sensitive exact match). " +
        "Outlines show inclusive one-based declaration line ranges; name lookup shows the symbol's name line. " +
        "Supports C#, Go, Python, Rust, TypeScript/TSX and JavaScript/JSX. Repository lookup always respects ignore files. " +
        "Reads current disk content on each call.";

    private const string _Schema = """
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
        return new ToolFunction(Name, _Description, _Schema, ToolAccess.Read, ExecuteAsync);
    }

    private async Task<string> ExecuteAsync(AIFunctionArguments args, CancellationToken cancellationToken)
    {
        if (args.ContainsKey("file_path") == args.ContainsKey("name"))
        {
            return "error: provide exactly one of file_path or name";
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            return args.ContainsKey("file_path")
                ? await OutlineAsync(args, cancellationToken)
                : await FindDefinitionsAsync(args, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return $"error: Symbols failed: {ex.Message}";
        }
    }

    /// <summary>The definitions in <c>file_path</c>, with their declaration line ranges.</summary>
    private async Task<string> OutlineAsync(AIFunctionArguments args, CancellationToken cancellationToken)
    {
        if (!ToolArgs.TryGetAbsoluteFilePath(args, out var path, out var error))
        {
            return error;
        }

        path = Path.GetFullPath(path);

        if (ToolArgs.ExistingFileError(path) is { } missing)
        {
            return missing;
        }

        if (!_index.SupportsPath(path))
        {
            return $"Unsupported source file: {path}";
        }

        var outline = await _index.ReadFileAsync(path, cancellationToken);

        return outline.Count == 0
            ? $"No definitions found in {path}"
            : string.Join('\n', outline.Select(d => $"{d.FilePath}:{d.StartLine}-{d.EndLine}: {d.Kind} {d.Name}"));
    }

    /// <summary>Every repository definition named exactly <c>name</c>, at its name line.</summary>
    private async Task<string> FindDefinitionsAsync(AIFunctionArguments args, CancellationToken cancellationToken)
    {
        var name = ToolArgs.GetString(args, "name");

        if (string.IsNullOrWhiteSpace(name))
        {
            return "error: name must not be blank";
        }

        List<string> files;
        try
        {
            files = await RepositoryFiles.DiscoverAsync(_projectRoot, null, cancellationToken);
        }
        catch (SearchException ex)
        {
            return $"error: repository discovery failed: {ex.Message}";
        }

        var definitions = await _index.BuildAsync(files, cancellationToken);
        var matches = definitions.Where(d => string.Equals(d.Name, name, StringComparison.Ordinal)).ToArray();

        return matches.Length == 0
            ? $"No definitions found for name '{name}'"
            : string.Join('\n', matches.Select(d => $"{d.FilePath}:{d.NameLine}: {d.Kind} {d.Name}"));
    }
}
