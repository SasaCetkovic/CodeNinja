using CodeNinja.CodeIntel;
using CodeNinja.Search;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tools;

/// <summary>Current file/directory outlines and exact repository definition lookup.</summary>
public sealed class SymbolsTool
{
    public const string Name = "Symbols";

    private const string _Description =
        "Lists definitions captured by registered tags queries in a file or directory, including nested definitions, " +
        "or finds every captured repository definition of an exact name. " +
        "Some declaration kinds are not indexed, and malformed source may produce incomplete results. " +
        "Provide exactly one of file_path (absolute path to a file or directory) or name (case-sensitive exact match). " +
        "File outlines show <path>:<start>-<end>: <kind> <name>; directory outlines group definitions under each file path " +
        "with inclusive one-based declaration line ranges; name lookup shows the symbol's name line. " +
        "Supports C#, Go, Python, Rust, TypeScript/TSX and JavaScript/JSX. Directory outlines and repository lookup always respect ignore files; " +
        "directory outlines omit sensitive files. Reads current disk content on each call.";

    private const string _Schema = """
                                  {
                                    "type": "object",
                                    "properties": {
                                      "file_path": { "type": "string", "description": "The absolute path of the file or directory to outline" },
                                      "name": { "type": "string", "minLength": 1, "pattern": "\\S", "description": "The exact, case-sensitive definition name to find in the repository" }
                                    },
                                    "oneOf": [ { "required": ["file_path"] }, { "required": ["name"] } ],
                                    "additionalProperties": false
                                  }
                                  """;

    private readonly SymbolIndex _index;
    private readonly string _projectRoot;
    private readonly SensitiveFiles _sensitiveFiles;

    public SymbolsTool(string projectRoot, SymbolIndex? index = null, SensitiveFiles? sensitiveFiles = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        _projectRoot = Path.GetFullPath(projectRoot);
        _index = index ?? new SymbolIndex();
        _sensitiveFiles = sensitiveFiles ?? new SensitiveFiles(_projectRoot);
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

    /// <summary>The definitions in <c>file_path</c> (a file or directory), with their declaration line ranges.</summary>
    private async Task<string> OutlineAsync(AIFunctionArguments args, CancellationToken cancellationToken)
    {
        if (!ToolArgs.TryGetAbsoluteFilePath(args, out var path, out var error))
        {
            return error;
        }

        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

        if (Directory.Exists(path))
        {
            return await OutlineDirectoryAsync(path, cancellationToken);
        }

        if (!File.Exists(path))
        {
            return $"error: file not found: {path}";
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

    /// <summary>Every captured definition in ignore-respecting files under <paramref name="directory" />, grouped by file path.</summary>
    private async Task<string> OutlineDirectoryAsync(string directory, CancellationToken cancellationToken)
    {
        List<string> files;
        try
        {
            files = await RepositoryFiles.DiscoverAsync(_projectRoot, directory, cancellationToken);
        }
        catch (SearchException ex)
        {
            return $"error: repository discovery failed: {ex.Message}";
        }

        var allowed = files.Where(file => !_sensitiveFiles.IsSensitive(file)).ToList();
        var definitions = await _index.BuildAsync(allowed, cancellationToken);

        if (definitions.Count == 0)
        {
            return $"No definitions found in {directory}";
        }

        var lines = new List<string>(definitions.Count + allowed.Count);
        string? currentFile = null;
        foreach (var definition in definitions)
        {
            if (!string.Equals(currentFile, definition.FilePath, StringComparison.Ordinal))
            {
                currentFile = definition.FilePath;
                lines.Add($"{currentFile}:");
            }

            lines.Add($"  {definition.StartLine}-{definition.EndLine}: {definition.Kind} {definition.Name}");
        }

        return string.Join('\n', lines);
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
