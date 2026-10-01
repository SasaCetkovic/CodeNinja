using System.Globalization;
using CodeNinja.Search;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tools;

/// <summary>
/// <c>Grep</c>: regex search over file contents (Claude Code shape). Returns raw hits in path order with absolute paths.
/// </summary>
public sealed class GrepTool
{
    public const string Name = "Grep";

    private const string Description =
        "Searches file contents with a regular expression. Supports full regex syntax (e.g. \"log.*Error\", \"function\\s+\\w+\"). " +
        "Filter files with the glob parameter (e.g. \"*.js\", \"**/*.tsx\") or the type parameter (e.g. \"js\", \"py\", \"rust\"). " +
        "output_mode: \"files_with_matches\" (default) lists matching file paths, \"content\" shows matching lines, \"count\" shows match counts per file. " +
        "Results are in path order with absolute paths. Gitignored files are included unless respectIgnore is true. " +
        "Use multiline: true for patterns that span lines.";

    private const string Schema = """
        {
          "type": "object",
          "properties": {
            "pattern": { "type": "string", "description": "The regular expression pattern to search for in file contents" },
            "path": { "type": "string", "description": "File or directory to search in (absolute, or relative to the project root). Defaults to the project root." },
            "glob": { "type": "string", "description": "Glob pattern to filter files (e.g. \"*.js\", \"*.{ts,tsx}\")" },
            "type": { "type": "string", "description": "File type to search (e.g. js, py, rust, go, java). More efficient than glob for standard file types." },
            "output_mode": { "type": "string", "enum": ["content", "files_with_matches", "count"], "description": "Output mode: \"content\" shows matching lines, \"files_with_matches\" shows file paths (default), \"count\" shows match counts." },
            "-i": { "type": "boolean", "description": "Case insensitive search" },
            "-n": { "type": "boolean", "description": "Show line numbers in output. Requires output_mode: \"content\". Defaults to true." },
            "-A": { "type": "integer", "minimum": 0, "description": "Number of lines to show after each match. Requires output_mode: \"content\"." },
            "-B": { "type": "integer", "minimum": 0, "description": "Number of lines to show before each match. Requires output_mode: \"content\"." },
            "-C": { "type": "integer", "minimum": 0, "description": "Number of lines to show before and after each match. Requires output_mode: \"content\"." },
            "multiline": { "type": "boolean", "description": "Enable multiline mode where . matches newlines and patterns can span lines. Default: false." },
            "head_limit": { "type": "integer", "minimum": 1, "description": "Limit output to the first N lines/entries." },
            "respectIgnore": { "type": "boolean", "description": "When true, skip files excluded by .gitignore/.ignore. Defaults to the project setting (false: ignored files are searched)." }
          },
          "required": ["pattern"],
          "additionalProperties": false
        }
        """;

    private readonly string _projectRoot;
    private readonly bool _respectIgnoreDefault;

    public GrepTool(string projectRoot, bool respectIgnoreDefault)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        _projectRoot = projectRoot;
        _respectIgnoreDefault = respectIgnoreDefault;
    }

    public ToolFunction Create() => new(Name, Description, Schema, "read", ExecuteAsync);

    /// <summary>
    /// Builds the full argv for a call (pinned prefix first).
    /// </summary>
    public List<string> BuildArguments(AIFunctionArguments args)
    {
        string pattern = ToolArgs.GetString(args, "pattern") ?? string.Empty;
        string mode = ToolArgs.GetString(args, "output_mode") ?? "files_with_matches";
        bool respectIgnore = ToolArgs.GetBool(args, "respectIgnore") ?? _respectIgnoreDefault;

        var argv = RipgrepRunner.BuildBaseArguments(respectIgnore);

        switch (mode)
        {
            case "content":
                argv.Add("--no-heading");
                argv.Add("--with-filename");
                argv.Add("--max-columns");
                argv.Add(RipgrepRunner.MaxLineColumns.ToString(CultureInfo.InvariantCulture));
                argv.Add("--max-columns-preview");
                if (ToolArgs.GetBool(args, "-n") ?? true)
                {
                    argv.Add("--line-number");
                }
                AddCount(argv, "--after-context", ToolArgs.GetInt(args, "-A"));
                AddCount(argv, "--before-context", ToolArgs.GetInt(args, "-B"));
                AddCount(argv, "--context", ToolArgs.GetInt(args, "-C"));
                break;
            case "count":
                argv.Add("--count");
                argv.Add("--with-filename");
                break;
            default:
                argv.Add("--files-with-matches");
                break;
        }

        if (ToolArgs.GetBool(args, "-i") == true)
        {
            argv.Add("--ignore-case");
        }

        if (ToolArgs.GetBool(args, "multiline") == true)
        {
            argv.Add("--multiline");
            argv.Add("--multiline-dotall");
        }

        string? glob = ToolArgs.GetString(args, "glob");
        if (!string.IsNullOrEmpty(glob))
        {
            RipgrepRunner.AddGlob(argv, glob);
        }

        string? type = ToolArgs.GetString(args, "type");
        if (!string.IsNullOrEmpty(type))
        {
            argv.Add("--type");
            argv.Add(type);
        }

        argv.Add("-e");
        argv.Add(pattern);
        argv.Add("--");
        argv.Add(SearchPaths.Resolve(_projectRoot, ToolArgs.GetString(args, "path")));
        return argv;
    }

    public async Task<string> ExecuteAsync(AIFunctionArguments args, CancellationToken cancellationToken)
    {
        var argv = BuildArguments(args);
        string? glob = ToolArgs.GetString(args, "glob");
        bool respectIgnore = ToolArgs.GetBool(args, "respectIgnore") ?? _respectIgnoreDefault;

        var result = respectIgnore && !string.IsNullOrEmpty(glob)
            ? await SearchListedFilesAsync(argv, glob, ToolArgs.GetString(args, "type"), cancellationToken).ConfigureAwait(false)
            : await RipgrepRunner.RunAsync(argv, _projectRoot, cancellationToken).ConfigureAwait(false);
        return SearchPaths.FormatHits(result, "No matches found", ToolArgs.GetInt(args, "head_limit"));
    }

    private const int FilesPerBatch = 500;

    /// <summary>
    /// A <c>--glob</c> whitelist overrides ignore files, so with ignore files respected the candidate files are
    /// listed first (the same way <c>Glob</c> lists them) and then searched explicitly, in path order.
    /// </summary>
    private async Task<RipgrepResult> SearchListedFilesAsync(List<string> argv, string glob, string? type, CancellationToken cancellationToken)
    {
        string searchPath = argv[^1];
        var listArgv = RipgrepRunner.BuildBaseArguments(respectIgnore: true);
        listArgv.Add("--files");
        RipgrepRunner.AddGlob(listArgv, glob);
        listArgv.Add("--");
        listArgv.Add(searchPath);

        var listing = await GlobTool.RunAsync(listArgv, respectIgnore: true, _projectRoot, cancellationToken, type).ConfigureAwait(false);
        if (listing.ExitCode >= 2 && listing.StandardOutput.Length == 0)
        {
            return listing;
        }

        var files = GlobTool.SplitLines(listing.StandardOutput).ToList();
        var output = new List<string>();
        var errors = new List<string>();
        int exitCode = 1;

        for (int start = 0; start < files.Count; start += FilesPerBatch)
        {
            var batchArgv = argv.Take(argv.Count - 1).ToList();
            batchArgv.AddRange(files.Skip(start).Take(FilesPerBatch));
            var batch = await RipgrepRunner.RunAsync(batchArgv, _projectRoot, cancellationToken).ConfigureAwait(false);

            string text = batch.StandardOutput.TrimEnd('\n', '\r');
            if (text.Length > 0)
            {
                output.Add(text);
                exitCode = 0;
            }
            else if (batch.ExitCode >= 2)
            {
                errors.Add(batch.StandardError);
            }
        }

        if (output.Count == 0 && errors.Count > 0)
        {
            return new RipgrepResult(2, string.Empty, errors[0]);
        }

        return new RipgrepResult(exitCode, string.Join('\n', output), string.Empty);
    }

    private static void AddCount(List<string> argv, string flag, int? value)
    {
        if (value is int n && n >= 0)
        {
            argv.Add(flag);
            argv.Add(n.ToString(CultureInfo.InvariantCulture));
        }
    }
}

/// <summary>
/// Shared path resolution and hit formatting for the search tools.
/// </summary>
internal static class SearchPaths
{
    /// <summary>
    /// Defaults to the project root; a relative path resolves against the project root.
    /// </summary>
    public static string Resolve(string projectRoot, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return Path.GetFullPath(projectRoot);
        }

        return Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(projectRoot, path));
    }

    public static string FormatHits(RipgrepResult result, string noHitsMessage, int? headLimit)
    {
        string output = result.StandardOutput.TrimEnd('\n', '\r');

        if (output.Length == 0)
        {
            return result.ExitCode >= 2 ? $"error: {result.FirstErrorLine}" : noHitsMessage;
        }

        if (headLimit is int limit && limit > 0)
        {
            var lines = output.Split('\n');
            if (lines.Length > limit)
            {
                output = string.Join('\n', lines.Take(limit));
            }
        }

        return output;
    }
}
