using CodeNinja.Config;
using CodeNinja.Search;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tools;

/// <summary>
///     <c>Glob</c>: lists files matching a glob pattern (Claude Code shape). Returns absolute paths in path order.
/// </summary>
public sealed class GlobTool
{
    public const string Name = "Glob";

    private const string _Description =
        "Fast file pattern matching. Supports glob patterns like \"**/*.js\" or \"src/**/*.ts\". " +
        "Returns matching file paths as absolute paths in path order. Gitignored files are included unless respectIgnore is true. " +
        "Use this tool when you need to find files by name patterns. " +
        "Sensitive files such as .env files and private keys are left out; the result says how many matches were withheld.";

    private const string _Schema = """
                                  {
                                    "type": "object",
                                    "properties": {
                                      "pattern": { "type": "string", "description": "The glob pattern to match files against" },
                                      "path": { "type": "string", "description": "The directory to search in (absolute, or relative to the project root). Defaults to the project root." },
                                      "respectIgnore": { "type": "boolean", "description": "When true, skip files excluded by .gitignore/.ignore. Defaults to the project setting (false: ignored files are listed)." }
                                    },
                                    "required": ["pattern"],
                                    "additionalProperties": false
                                  }
                                  """;

    private readonly string _projectRoot;
    private readonly bool _respectIgnoreDefault;
    private readonly SensitiveFiles _sensitiveFiles;

    /// <param name="sensitiveFiles">The sensitive-file denylist; null applies the defaults with this project root.</param>
    public GlobTool(string projectRoot, bool respectIgnoreDefault, SensitiveFiles? sensitiveFiles = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        _projectRoot = projectRoot;
        _respectIgnoreDefault = respectIgnoreDefault;
        _sensitiveFiles = sensitiveFiles ?? new SensitiveFiles(projectRoot);
    }

    public ToolFunction Create()
    {
        return new ToolFunction(Name, _Description, _Schema, ToolAccess.Read, ExecuteAsync);
    }

    /// <summary>
    ///     Builds the full argv for a call: pinned prefix, then
    ///     <c>--files --null --glob &lt;pattern&gt; [--glob !.git/] -- &lt;path&gt;</c>.
    /// </summary>
    private List<string> BuildArguments(AIFunctionArguments args)
    {
        var argv = RipgrepRunner.BuildBaseArguments(RespectIgnore(args));
        argv.Add("--files");

        // NUL-terminated paths, so a file name with a line break is read whole.
        argv.Add("--null");
        RipgrepRunner.AddGlob(argv, ToolArgs.GetString(args, "pattern") ?? string.Empty);
        argv.Add("--");
        argv.Add(SearchPaths.Resolve(_projectRoot, ToolArgs.GetString(args, "path")));

        return argv;
    }

    private async Task<string> ExecuteAsync(AIFunctionArguments args, CancellationToken cancellationToken)
    {
        var argv = BuildArguments(args);
        var result = await RunAsync(argv, RespectIgnore(args), _projectRoot, cancellationToken);

        // Filtered here rather than in RunAsync, whose unfiltered listing Grep's listed-file search also uses.
        var (output, withheld) = SearchPaths.WithoutSensitivePaths(result.StandardOutput, _sensitiveFiles);

        return SearchPaths.FormatHits(result with { StandardOutput = output }, "No files found", null, withheld);
    }

    /// <summary>
    ///     Runs a <c>--files --null --glob</c> argv and returns its NUL-terminated paths. A <c>--glob</c> whitelist
    ///     overrides ignore files, so when ignore files must be respected the matches are intersected with the plain
    ///     (ignore-respecting) listing of the same path.
    /// </summary>
    internal static async Task<RipgrepResult> RunAsync(
        List<string> argv,
        bool respectIgnore,
        string projectRoot,
        CancellationToken cancellationToken,
        string? type = null)
    {
        var result = await RipgrepRunner.RunAsync(argv, projectRoot, cancellationToken);

        if ((!respectIgnore && string.IsNullOrEmpty(type)) || result.StandardOutput.Length == 0)
        {
            return result;
        }

        var listArgv = RipgrepRunner.BuildBaseArguments(true);
        listArgv.Add("--files");
        listArgv.Add("--null");
        if (!string.IsNullOrEmpty(type))
        {
            // A --glob whitelist overrides --type too, so the type filter applies to this glob-free listing.
            listArgv.Add("--type");
            listArgv.Add(type);
        }

        listArgv.Add("--");
        listArgv.Add(argv[^1]);
        var listing = await RipgrepRunner.RunAsync(listArgv, projectRoot, cancellationToken);
        var allowed = new HashSet<string>(SearchPaths.SplitNul(listing.StandardOutput), StringComparer.Ordinal);
        var kept = string.Concat(SearchPaths.SplitNul(result.StandardOutput).Where(allowed.Contains).Select(path => path + "\0"));

        // Intersect even on exit 2 with partial output, so ignored files never leak through.
        return result with { StandardOutput = kept, ExitCode = kept.Length == 0 && result.ExitCode < 2 ? 1 : result.ExitCode };
    }

    private bool RespectIgnore(AIFunctionArguments args)
    {
        return ToolArgs.GetBool(args, "respectIgnore") ?? _respectIgnoreDefault;
    }
}
