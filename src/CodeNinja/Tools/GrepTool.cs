using System.Globalization;
using System.Text;
using CodeNinja.Config;
using CodeNinja.Search;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tools;

/// <summary>
///     <c>Grep</c>: regex search over file contents (Claude Code shape). Returns raw hits in path order with absolute paths.
/// </summary>
public sealed class GrepTool
{
    public const string Name = "Grep";

    private const string _Description =
        "Searches file contents with a regular expression. Supports full regex syntax (e.g. \"log.*Error\", \"function\\s+\\w+\"). " +
        "Filter files with the glob parameter (e.g. \"*.js\", \"**/*.tsx\") or the type parameter (e.g. \"js\", \"py\", \"rust\"). " +
        "output_mode: \"files_with_matches\" (default) lists matching file paths, \"content\" shows matching lines, \"count\" shows match counts per file. " +
        "Results are in path order with absolute paths. Gitignored files are included unless respectIgnore is true. " +
        "Use multiline: true for patterns that span lines. " +
        "Sensitive files such as .env files and private keys are left out; the result says how many matches were withheld.";

    private const string _Schema = """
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

    /// <summary>The longest path any file system accepts (Windows' extended-length limit), in UTF-16 units.</summary>
    private const int _LongestPath = 32_767;

    private const string _NoticeOffset = " (found \"\\0\" byte around offset ";

    private const int _FilesPerBatch = 500;

    /// <summary>
    ///     How much backend output one call reads (A9): the backend is stopped there, and the result ends with
    ///     <see cref="CappedMarker" />. <c>Glob</c>, <c>Search</c> and file discovery read their whole output.
    /// </summary>
    private const int _MaxOutputChars = 1_000_000;

    internal const string CappedMarker = "[output capped: further output discarded]";

    private static readonly string[] _noticeKinds =
        [": binary file matches", ": WARNING: stopped searching binary file after match"];

    private readonly string _projectRoot;
    private readonly bool _respectIgnoreDefault;
    private readonly SensitiveFiles _sensitiveFiles;

    /// <param name="sensitiveFiles">The sensitive-file denylist; null applies the defaults with this project root.</param>
    public GrepTool(string projectRoot, bool respectIgnoreDefault, SensitiveFiles? sensitiveFiles = null)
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
    ///     Builds the full argv for a call (pinned prefix first).
    /// </summary>
    private List<string> BuildArguments(AIFunctionArguments args)
    {
        var pattern = ToolArgs.GetString(args, "pattern") ?? string.Empty;
        var mode = ToolArgs.GetString(args, "output_mode") ?? "files_with_matches";
        var respectIgnore = ToolArgs.GetBool(args, "respectIgnore") ?? _respectIgnoreDefault;

        var argv = RipgrepRunner.BuildBaseArguments(respectIgnore);

        switch (mode)
        {
            case "content":
                argv.Add("--no-heading");
                argv.Add("--with-filename");
                argv.Add("--max-columns");
                argv.Add(RipgrepRunner.MaxLineColumns.ToString(CultureInfo.InvariantCulture));
                argv.Add("--max-columns-preview");

                // A NUL after the path and an always-present line number make every line's path and kind (match or
                // context) unambiguous, so sensitive files can be filtered; ContentLines restores the v1 format,
                // without the number when -n is false.
                argv.Add("--null");
                argv.Add("--line-number");
                AddCount(argv, "--after-context", ToolArgs.GetInt(args, "-A"));
                AddCount(argv, "--before-context", ToolArgs.GetInt(args, "-B"));
                AddCount(argv, "--context", ToolArgs.GetInt(args, "-C"));

                break;
            case "count":
                argv.Add("--count");
                argv.Add("--with-filename");

                // path NUL N: CountLines reads each whole path and restores the v1 path:N line.
                argv.Add("--null");

                break;
            default:
                argv.Add("--files-with-matches");

                // NUL-terminated paths, so a file name with a line break is read whole.
                argv.Add("--null");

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

        var glob = ToolArgs.GetString(args, "glob");
        if (!string.IsNullOrEmpty(glob))
        {
            RipgrepRunner.AddGlob(argv, glob);
        }

        var type = ToolArgs.GetString(args, "type");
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

    private async Task<string> ExecuteAsync(AIFunctionArguments args, CancellationToken cancellationToken)
    {
        var argv = BuildArguments(args);
        var mode = ToolArgs.GetString(args, "output_mode") ?? "files_with_matches";
        var glob = ToolArgs.GetString(args, "glob");
        var respectIgnore = ToolArgs.GetBool(args, "respectIgnore") ?? _respectIgnoreDefault;

        var result = respectIgnore && !string.IsNullOrEmpty(glob)
            ? await SearchListedFilesAsync(argv, glob, ToolArgs.GetString(args, "type"),
                mode is not ("content" or "count"), cancellationToken)
            : await RipgrepRunner.RunAsync(argv, _projectRoot, cancellationToken, maxOutputChars: _MaxOutputChars)
                ;

        // A capped run may end inside a record: line-based output keeps its whole lines, and the NUL-terminated paths
        // of the files mode drop a piece without its NUL.
        var raw = result.OutputCapped && mode is "content" or "count"
            ? result.StandardOutput[..(result.StandardOutput.LastIndexOf('\n') + 1)]
            : result.StandardOutput;

        // The final output is filtered on every path: the backend searches an explicitly passed file even when an
        // exclusion glob matches it, and listed-file batches pass every candidate explicitly.
        var (output, withheld) = mode switch
        {
            "content" => ContentLines(raw, ToolArgs.GetBool(args, "-n") ?? true),
            "count" => CountLines(raw),
            _ => SearchPaths.WithoutSensitivePaths(raw, _sensitiveFiles)
        };

        var hits = SearchPaths.FormatHits(result with { StandardOutput = output }, "No matches found",
            ToolArgs.GetInt(args, "head_limit"), withheld);

        return result.OutputCapped ? hits + "\n" + CappedMarker : hits;
    }

    /// <summary>
    ///     Filters <c>--null --line-number</c> content output record by record and rebuilds each kept record in the v1
    ///     format: <c>path</c> + sep + (<paramref name="lineNumbers" /> ? <c>N</c> + sep : "") + text, where sep is
    ///     <c>:</c> for a match and <c>-</c> for a context line; a kept binary-file notice is kept verbatim.
    /// </summary>
    /// <remarks>
    ///     At a record boundary (the output start, or just after a record's final line break) a line that is exactly
    ///     <c>--</c> is a group separator, kept only between two kept records. Otherwise the record's path runs from the
    ///     boundary, line breaks included, to the first NUL. A line that ends with a binary-file notice suffix is a
    ///     notice only when the longer path, from the boundary through that line to the next NUL after it, is not an
    ///     existing file, and the text before the suffix is a fully qualified path that names an existing file. Otherwise
    ///     it is part of a longer path: confirmed when that longer path exists, unconfirmed when it does not. A NUL record
    ///     is withheld when its path is not fully qualified, is sensitive, or ends a run with an unconfirmed line (that run
    ///     cannot be framed unambiguously): a match counts, a context line does not. A notice never counts, and one that
    ///     names a sensitive file is dropped. A trailing piece that never reaches its terminator is dropped uncounted.
    /// </remarks>
    private FilteredOutput ContentLines(string output, bool lineNumbers)
    {
        var kept = new StringBuilder(output.Length);
        var withheld = 0;
        var anyKept = false;
        var separatorPending = false;
        var start = 0;
        var lineStart = 0;
        var unconfirmed = false;

        // The first NUL at or after the start of the line after a notice-shaped line, cached; output.Length when none.
        var nulAfter = -1;
        while (lineStart < output.Length)
        {
            var newline = output.IndexOf('\n', lineStart);
            var lineEnd = newline < 0 ? output.Length : newline;
            var next = newline < 0 ? output.Length : newline + 1;
            var line = output.AsSpan(lineStart, lineEnd - lineStart);

            if (lineStart == start && line is "--")
            {
                separatorPending = anyKept;
                start = lineStart = next;

                continue;
            }

            string text;
            var nul = line.IndexOf('\0');
            if (nul >= 0)
            {
                // path NUL digits sep text, with sep ':' for a match and '-' for a context line. A path never holds a
                // NUL, so the first one after the boundary ends it.
                var path = output[start..(lineStart + nul)];
                var rest = output[(lineStart + nul + 1)..lineEnd];
                var digits = 0;
                while (digits < rest.Length && char.IsAsciiDigit(rest[digits])) digits++;
                var numbered = digits > 0 && digits < rest.Length && rest[digits] is ':' or '-';
                start = lineStart = next;
                var ambiguous = unconfirmed;
                unconfirmed = false;
                if (ambiguous || SearchPaths.IsWithheld(path, _sensitiveFiles))
                {
                    if (numbered && rest[digits] == ':')
                    {
                        withheld++;
                    }

                    continue;
                }

                if (numbered)
                {
                    var separator = rest[digits];
                    var number = rest[..digits];
                    var after = rest[(digits + 1)..];
                    text = lineNumbers ? $"{path}{separator}{number}{separator}{after}" : $"{path}{separator}{after}";
                }
                else
                {
                    text = path + rest;
                }
            }
            else if (NoticeSuffixStart(line) is int suffix and >= 0)
            {
                if (nulAfter < next)
                {
                    var found = output.IndexOf('\0', next);
                    nulAfter = found < 0 ? output.Length : found;
                }

                // No path is longer than LongestPath, so a longer run is never an existing file.
                var longerExists = nulAfter < output.Length && nulAfter - start <= _LongestPath &&
                                   IsExistingFile(output[start..nulAfter]);

                var noticePath = output[start..(lineStart + suffix)];
                if (longerExists || !IsExistingFile(noticePath))
                {
                    // Part of a longer path; unless that path exists, the record ending this run is withheld.
                    unconfirmed |= !longerExists;
                    lineStart = next;

                    continue;
                }

                // A binary-file notice (no NUL) never counts; one that names a sensitive file is dropped.
                text = output[start..lineEnd];
                start = lineStart = next;
                unconfirmed = false;

                if (_sensitiveFiles.IsSensitive(noticePath))
                {
                    continue;
                }
            }
            else
            {
                // Part of a path that continues to the next terminator.
                lineStart = next;

                continue;
            }

            if (anyKept)
            {
                kept.Append('\n');
            }

            if (separatorPending)
            {
                kept.Append("--\n");
            }

            kept.Append(text);
            anyKept = true;
            separatorPending = false;
        }

        return new FilteredOutput(kept.ToString(), withheld);
    }

    private static bool IsExistingFile(string path)
    {
        return Path.IsPathFullyQualified(path) && File.Exists(path);
    }

    /// <summary>
    ///     Where the exact binary-file notice suffix
    ///     <c>
    ///         : (binary file matches|WARNING: stopped searching binary file
    ///         after match) (found "\0" byte around offset N)
    ///     </c>
    ///     starts in <paramref name="line" />, or -1.
    /// </summary>
    private static int NoticeSuffixStart(ReadOnlySpan<char> line)
    {
        if (line.IsEmpty || line[^1] != ')')
        {
            return -1;
        }

        var digits = line.Length - 1;
        while (digits > 0 && char.IsAsciiDigit(line[digits - 1])) digits--;

        if (digits == line.Length - 1 || !line[..digits].EndsWith(_NoticeOffset, StringComparison.Ordinal))
        {
            return -1;
        }

        var head = line[..(digits - _NoticeOffset.Length)];

        foreach (var kind in _noticeKinds)
        {
            if (head.EndsWith(kind, StringComparison.Ordinal))
            {
                return head.Length - kind.Length;
            }
        }

        return -1;
    }

    /// <summary>
    ///     Filters <c>--count --null</c> output (<c>path NUL N</c> records) and rebuilds each kept record as the v1
    ///     <c>path:N</c> line. A withheld record counts its N; a trailing piece without a NUL is dropped uncounted.
    /// </summary>
    private FilteredOutput CountLines(string output)
    {
        var kept = new List<string>();
        var withheld = 0;
        var start = 0;
        while (start < output.Length)
        {
            var nul = output.IndexOf('\0', start);

            if (nul < 0)
            {
                break;
            }

            var newline = output.IndexOf('\n', nul + 1);
            var end = newline < 0 ? output.Length : newline;
            var path = output[start..nul];
            var count = output[(nul + 1)..end];
            start = newline < 0 ? output.Length : newline + 1;
            if (SearchPaths.IsWithheld(path, _sensitiveFiles))
            {
                withheld += int.TryParse(count, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 1;

                continue;
            }

            kept.Add(path + ":" + count);
        }

        return new FilteredOutput(string.Join('\n', kept), withheld);
    }

    /// <summary>
    ///     A <c>--glob</c> whitelist overrides ignore files, so with ignore files respected the candidate files are
    ///     listed first (the same way <c>Glob</c> lists them) and then searched explicitly, in path order.
    /// </summary>
    /// <param name="nulTerminated">
    ///     Whether the batch output is NUL-terminated paths (files mode), concatenated whole; otherwise each batch's
    ///     output is line-based (content, count), trimmed of its final line break and joined with <c>\n</c> as in v1.
    /// </param>
    private async Task<RipgrepResult> SearchListedFilesAsync(List<string> argv, string glob, string? type, bool nulTerminated,
        CancellationToken cancellationToken)
    {
        var searchPath = argv[^1];
        var listArgv = RipgrepRunner.BuildBaseArguments(true);
        listArgv.Add("--files");
        listArgv.Add("--null");
        RipgrepRunner.AddGlob(listArgv, glob);
        listArgv.Add("--");
        listArgv.Add(searchPath);

        var listing = await GlobTool.RunAsync(listArgv, true, _projectRoot, cancellationToken, type);

        if (listing.ExitCode >= 2 && listing.StandardOutput.Length == 0)
        {
            return listing;
        }

        var files = SearchPaths.SplitNul(listing.StandardOutput);
        var output = new List<string>();
        var errors = new List<string>();
        var exitCode = 1;
        var room = _MaxOutputChars;
        var capped = false;

        for (var start = 0; start < files.Count && !capped; start += _FilesPerBatch)
        {
            var batchArgv = argv.Take(argv.Count - 1).ToList();
            batchArgv.AddRange(files.Skip(start).Take(_FilesPerBatch));
            var batch = await RipgrepRunner.RunAsync(batchArgv, _projectRoot, cancellationToken,
                maxOutputChars: Math.Max(room, 0));

            capped = batch.OutputCapped;
            var text = nulTerminated || capped ? batch.StandardOutput : batch.StandardOutput.TrimEnd('\n', '\r');
            if (text.Length > 0)
            {
                output.Add(text);
                exitCode = 0;

                // The joining line break counts against the cap too.
                room -= text.Length + (nulTerminated ? 0 : 1);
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

        return new RipgrepResult(exitCode, string.Join(nulTerminated ? string.Empty : "\n", output), string.Empty, capped);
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
///     Shared path resolution, NUL-terminated path filtering and hit formatting for the search tools.
/// </summary>
internal static class SearchPaths
{
    /// <summary>
    ///     Defaults to the project root; a relative path resolves against the project root.
    /// </summary>
    public static string Resolve(string projectRoot, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return Path.GetFullPath(projectRoot);
        }

        return Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(projectRoot, path));
    }

    /// <summary>
    ///     The tool result for (already filtered) backend output: the hits, cut to <paramref name="headLimit" /> lines, or
    ///     <paramref name="noHitsMessage" />, or an <c>error:</c> line. When <paramref name="withheld" /> is positive, the
    ///     withheld-count line comes first; it is not counted by <paramref name="headLimit" />.
    /// </summary>
    public static string FormatHits(RipgrepResult result, string noHitsMessage, int? headLimit, int withheld = 0)
    {
        var notice = withheld > 0 ? SensitiveFiles.WithheldNotice(withheld) + "\n" : string.Empty;
        var output = result.StandardOutput.TrimEnd('\n', '\r');

        if (output.Length == 0)
        {
            return notice + (result.ExitCode >= 2 ? $"error: {result.FirstErrorLine}" : noHitsMessage);
        }

        // The first `limit` lines: everything before the limit-th line break, when there is one.
        if (headLimit is int limit && limit > 0)
        {
            var end = -1;
            for (var i = 0; i < limit; i++)
            {
                var next = output.AsSpan(end + 1).IndexOf('\n');
                if (next < 0)
                {
                    end = -1;

                    break;
                }

                end += next + 1;
            }

            if (end >= 0)
            {
                output = output[..end];
            }
        }

        return notice + output;
    }

    /// <summary>
    ///     The paths of NUL-terminated backend output (<c>--files --null</c>, <c>--files-with-matches --null</c>), in
    ///     order, each read whole (line breaks included). A trailing piece without its NUL is dropped.
    /// </summary>
    public static List<string> SplitNul(string output)
    {
        var records = output.Split('\0');

        // The last piece follows the final NUL: empty when the output is complete, an unterminated tail otherwise.
        return records[..^1].ToList();
    }

    /// <summary>
    ///     Whether a framed result path is withheld: it names a sensitive file, or it is not fully qualified. The backend
    ///     prints every path under the absolute scope <see cref="Resolve" /> passes, so any other path is a framing error.
    /// </summary>
    public static bool IsWithheld(string path, SensitiveFiles sensitiveFiles)
    {
        return !Path.IsPathFullyQualified(path) || sensitiveFiles.IsSensitive(path);
    }

    /// <summary>
    ///     Filters NUL-terminated backend paths (see <see cref="SplitNul" />) and returns the kept paths joined with
    ///     <c>\n</c>, as v1 printed them, and the number withheld (one per path).
    /// </summary>
    public static FilteredOutput WithoutSensitivePaths(string output, SensitiveFiles sensitiveFiles)
    {
        var withheld = 0;
        var kept = new List<string>();
        foreach (var path in SplitNul(output))
        {
            if (IsWithheld(path, sensitiveFiles))
            {
                withheld++;

                continue;
            }

            kept.Add(path);
        }

        return new FilteredOutput(string.Join('\n', kept), withheld);
    }
}
