using CodeNinja.Search;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tools;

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

    private async Task<string> ExecuteAsync(AIFunctionArguments args, CancellationToken cancellationToken)
    {
        var result = await RunAsync(
            _projectRoot,
            SearchPaths.Resolve(_projectRoot, ToolArgs.GetString(args, "path")),
            ToolArgs.GetString(args, "pattern") ?? string.Empty,
            type: null,
            ToolArgs.GetBool(args, "respectIgnore") ?? _respectIgnoreDefault,
            cancellationToken);

        // Filtered here rather than in RunAsync, whose unfiltered listing Grep's listed-file search also uses.
        var (output, withheld) = SearchPaths.WithoutSensitivePaths(result.StandardOutput, _sensitiveFiles);

        return SearchPaths.FormatHits(result with { StandardOutput = output }, "No files found", null, withheld);
    }

    // A positive --glob overrides both --type and ignore rules. Apply those on a separate, scoped walk.
    internal static async Task<RipgrepResult> RunAsync(
        string projectRoot,
        string scope,
        string? glob,
        string? type,
        bool respectIgnore,
        CancellationToken cancellationToken)
    {
        scope = ScopeSpelling(projectRoot, scope);
        RipgrepResult? matches = null;
        if (glob is not null)
        {
            matches = await ListGlobAsync(projectRoot, scope, glob, respectIgnore, cancellationToken);
            // Validate a supplied type even when the glob found nothing.
            if (string.IsNullOrEmpty(type) && (!respectIgnore || matches.StandardOutput.Length == 0))
            {
                return matches;
            }
        }

        try
        {
            var (files, listing) = await RepositoryFiles.DiscoverFilteredAsync(projectRoot, scope, respectIgnore, type, cancellationToken);
            if (matches is not null)
            {
                // Intersect even on exit 2 with partial output, so ignored files never leak through.
                var matched = new HashSet<string>(SearchPaths.SplitNul(matches.StandardOutput), ProjectPaths.Comparer);
                files.RemoveAll(path => !matched.Contains(path));
                if (matches.ExitCode >= 2)
                {
                    listing = matches;
                }
            }

            return WithFiles(listing, files);
        }
        catch (SearchException ex)
        {
            return new RipgrepResult(2, string.Empty, ex.Message);
        }
    }

    // A macOS volume can accept different casing than rg sees when it walks the parent.
    // Use directory entries rather than realpath so a requested symlink keeps its alias.
    private static string ScopeSpelling(string projectRoot, string scope)
    {
        if (!OperatingSystem.IsMacOS() || scope == projectRoot || (!File.Exists(scope) && !Directory.Exists(scope))) return scope;

        var directory = scope.StartsWith(projectRoot, StringComparison.Ordinal) && ProjectPaths.TryRelative(projectRoot, scope) is not null
            ? projectRoot : Path.GetPathRoot(scope)!;
        var options = new EnumerationOptions { AttributesToSkip = 0, MatchCasing = MatchCasing.CaseInsensitive };
        try
        {
            foreach (var part in scope[directory.Length..].Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                directory = EntrySpelling(directory, part, options);
            }
            return directory;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return scope; // Leave traversal diagnostics to rg.
        }
    }

    private static string EntrySpelling(string directory, string part, EnumerationOptions options)
    {
        var requested = Path.Combine(directory, part);
        var spelling = requested;
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory, part, options))
        {
            // A case-sensitive volume can contain both spellings. Prefer the exact one.
            if (entry == requested) return entry;
            if (entry.Equals(requested, StringComparison.OrdinalIgnoreCase)) spelling = entry;
        }
        return spelling;
    }

    private static async Task<RipgrepResult> ListGlobAsync(
        string projectRoot,
        string scope,
        string glob,
        bool respectIgnore,
        CancellationToken cancellationToken)
    {
        var argv = RipgrepRunner.BuildBaseArguments(respectIgnore);
        argv.AddRange(["--files", "--null"]);
        RipgrepRunner.AddGlob(argv, glob);
        if (!File.Exists(scope))
        {
            argv.AddRange(["--", scope]);
            return await RipgrepRunner.RunAsync(argv, projectRoot, cancellationToken);
        }

        // rg never filters an explicitly named file. List just its parent and retain only the requested path.
        var parent = Path.GetDirectoryName(scope)!;
        if (RepositoryFiles.HasLinkAncestor(scope, parent, includeRoot: false))
        {
            argv.Add("--follow");
        }

        argv.AddRange(["--max-depth", "1", "--", parent]);
        var result = await RipgrepRunner.RunAsync(argv, projectRoot, cancellationToken);
        return WithFiles(result, SearchPaths.SplitNul(result.StandardOutput).Where(path => ProjectPaths.Comparer.Equals(path, scope)));
    }

    private static RipgrepResult WithFiles(RipgrepResult result, IEnumerable<string> files)
    {
        var output = string.Concat(files.Select(path => path + "\0"));
        return result with { StandardOutput = output, ExitCode = result.ExitCode >= 2 ? result.ExitCode : output.Length == 0 ? 1 : 0 };
    }
}
