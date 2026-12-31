using System.Globalization;
using System.Text;
using CodeNinja.Search;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tools;

public sealed class GrepTool
{
    public const string Name = "Grep";

    private const string _Description =
        "Searches file contents with a regular expression. Supports full regex syntax (e.g. \"log.*Error\", \"function\\s+\\w+\"). " +
        "Filter files by glob (e.g. \"*.js\", \"**/*.tsx\"), type (e.g. \"js\", \"py\", \"rust\"), or both (files must satisfy both). " +
        "output_mode: \"files_with_matches\" (default) lists matching file paths, \"content\" shows matching lines, \"count\" counts matching lines per file, " +
        "or individual matches when multiline is true and the pattern can span lines. " +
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
                                      "output_mode": { "type": "string", "enum": ["content", "files_with_matches", "count"], "description": "Output mode: \"content\" shows matching lines, \"files_with_matches\" shows file paths (default), \"count\" counts matching lines per file (individual matches when multiline is true and the pattern can span lines)." },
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

    // Windows' extended-length path limit, in UTF-16 units.
    private const int _LongestPath = 32_767;

    private const string _NoticeOffset = " (found \"\\0\" byte around offset ";

    private const int _FilesPerBatch = 500;

    private const int _MaxOutputChars = 1_000_000;

    internal const string CappedMarker = "[output capped: further output discarded]";

    private static readonly string[] _noticeKinds =
        [": binary file matches", ": WARNING: stopped searching binary file after match"];

    private readonly string _projectRoot;
    private readonly bool _respectIgnoreDefault;
    private readonly SensitiveFiles _sensitiveFiles;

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

    private (List<string> Arguments, bool HasContext) BuildArguments(AIFunctionArguments args)
    {
        var hasContext = false;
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

                // Filtering needs an unambiguous path and a way to distinguish matches from context,
                // even when the caller hides line numbers.
                argv.Add("--null");
                argv.Add("--line-number");
                var after = AddCount(argv, "--after-context", ToolArgs.GetInt(args, "-A"));
                var before = AddCount(argv, "--before-context", ToolArgs.GetInt(args, "-B"));
                var both = AddCount(argv, "--context", ToolArgs.GetInt(args, "-C"));
                // An explicit -A or -B, even zero, overrides -C on that side.
                hasContext = (after ?? both) > 0 || (before ?? both) > 0;

                break;
            case "count":
                argv.Add("--count");
                argv.Add("--with-filename");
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

        return (argv, hasContext);
    }

    private async Task<string> ExecuteAsync(AIFunctionArguments args, CancellationToken cancellationToken)
    {
        var (argv, hasContext) = BuildArguments(args);
        var mode = ToolArgs.GetString(args, "output_mode") ?? "files_with_matches";
        var glob = ToolArgs.GetString(args, "glob") is { Length: > 0 } pattern ? pattern : null;
        var type = ToolArgs.GetString(args, "type") is { Length: > 0 } fileType ? fileType : null;
        var respectIgnore = ToolArgs.GetBool(args, "respectIgnore") ?? _respectIgnoreDefault;

        // Leave the common type-only project search to rg. Explicit files bypass filters and explicitly
        // named directories can bypass ancestor ignores, even when ignore rules are the only filter.
        var filteredScope = (respectIgnore || glob is not null || type is not null) && !string.IsNullOrWhiteSpace(ToolArgs.GetString(args, "path"));
        var listFiles = (glob is not null && (type is not null || respectIgnore)) ||
                        (filteredScope && (File.Exists(argv[^1]) || (respectIgnore && Directory.Exists(argv[^1]))));
        var result = listFiles
            ? await SearchListedFilesAsync(argv, glob, type, respectIgnore, hasContext, cancellationToken)
            : await RipgrepRunner.RunAsync(argv, _projectRoot, cancellationToken, maxOutputChars: _MaxOutputChars);

        // The cap may split a record. Files mode already ignores paths without a terminating NUL.
        var raw = result.OutputCapped && mode is "content" or "count"
            ? result.StandardOutput[..(result.StandardOutput.LastIndexOf('\n') + 1)]
            : result.StandardOutput;

        // Exclusion globs don't apply to explicit paths, including every file in a listed-file batch.
        var (output, withheld) = mode switch
        {
            "content" => ContentLines(raw, ToolArgs.GetBool(args, "-n") ?? true),
            "count" => CountLines(raw),
            _ => SearchPaths.WithoutSensitivePaths(raw, _sensitiveFiles)
        };

        var hits = SearchPaths.FormatHits(
            result with { StandardOutput = output },
            "No matches found",
            ToolArgs.GetInt(args, "head_limit"),
            withheld);

        return result.OutputCapped ? hits + "\n" + CappedMarker : hits;
    }

    private FilteredOutput ContentLines(string output, bool lineNumbers)
    {
        return new ContentFilter(output, lineNumbers, _sensitiveFiles).Run();
    }

    private static bool IsExistingFile(string path)
    {
        return Path.IsPathFullyQualified(path) && File.Exists(path);
    }

    private static int NoticeSuffixStart(ReadOnlySpan<char> line)
    {
        if (line.IsEmpty || line[^1] != ')')
        {
            return -1;
        }

        var digits = line.Length - 1;
        while (digits > 0 && char.IsAsciiDigit(line[digits - 1]))
        {
            digits--;
        }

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
                withheld += WithheldCount(count);

                continue;
            }

            kept.Add(path + ":" + count);
        }

        return new FilteredOutput(string.Join('\n', kept), withheld);
    }

    private static int WithheldCount(string count)
    {
        return int.TryParse(count, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 1;
    }

    // --glob overrides both ignore files and --type, so let Glob intersect the filters before the search.
    private async Task<RipgrepResult> SearchListedFilesAsync(
        List<string> argv,
        string? glob,
        string? type,
        bool respectIgnore,
        bool hasContext,
        CancellationToken cancellationToken)
    {
        var listing = await GlobTool.RunAsync(_projectRoot, argv[^1], glob, type, respectIgnore, cancellationToken);
        if (listing.StandardOutput.Length == 0)
        {
            if (listing.ExitCode >= 2)
            {
                return listing;
            }

            // Validate the regex even if no file passed both filters.
            argv[^1] = "-";
            return await RipgrepRunner.RunAsync(argv, _projectRoot, cancellationToken, standardInput: string.Empty);
        }

        var files = SearchPaths.SplitNul(listing.StandardOutput);
        argv.RemoveAt(argv.Count - 1); // Replace the scope with only the files admitted by the listing.
        var output = new ListedFileOutput(hasContext);
        foreach (var batchArgv in RipgrepRunner.BatchArguments(argv, files, _FilesPerBatch))
        {
            var batch = await RipgrepRunner.RunAsync(batchArgv, _projectRoot, cancellationToken, maxOutputChars: output.Room);
            output.Add(batch, batchArgv);
            if (output.Capped)
            {
                break;
            }
        }

        var result = output.ToResult();
        return result.ExitCode == 1 && listing.ExitCode >= 2 ? listing with { StandardOutput = string.Empty } : result;
    }

    private static int? AddCount(List<string> argv, string flag, int? value)
    {
        if (value is int n && n >= 0)
        {
            argv.Add(flag);
            argv.Add(n.ToString(CultureInfo.InvariantCulture));

            return n;
        }

        return null;
    }

    private sealed class ContentFilter(string output, bool lineNumbers, SensitiveFiles sensitiveFiles)
    {
        private readonly StringBuilder _kept = new(output.Length);
        private bool _anyKept;
        private int _lineEnd;
        private int _lineStart;
        private int _next;

        // Several apparent notices can share one terminator. Avoid rescanning the same suffix.
        private int _nulAfter = -1;
        private bool _separatorPending;
        private int _start;
        private bool _unconfirmed;
        private int _withheld;

        public FilteredOutput Run()
        {
            while (_lineStart < output.Length)
            {
                var newline = output.IndexOf('\n', _lineStart);
                _lineEnd = newline < 0 ? output.Length : newline;
                _next = newline < 0 ? output.Length : newline + 1;

                if (ReadLine() is { } text)
                {
                    Keep(text);
                }
            }

            return new FilteredOutput(_kept.ToString(), _withheld);
        }

        private string? ReadLine()
        {
            var line = output.AsSpan(_lineStart, _lineEnd - _lineStart);

            if (_lineStart == _start && line is "--")
            {
                _separatorPending = _anyKept;
                _start = _lineStart = _next;

                return null;
            }

            var nul = line.IndexOf('\0');
            if (nul >= 0)
            {
                return ReadRecord(_lineStart + nul);
            }

            if (NoticeSuffixStart(line) is int suffix and >= 0)
            {
                return ReadNotice(_lineStart + suffix);
            }

            // A newline can be part of the path, so keep the record start.
            _lineStart = _next;

            return null;
        }

        private string? ReadRecord(int nul)
        {
            // rg uses ':' for matches and '-' for context. Only matches count toward the withheld total.
            var path = output[_start..nul];
            var rest = output[(nul + 1).._lineEnd];
            var digits = LeadingDigits(rest);
            var numbered = digits > 0 && digits < rest.Length && rest[digits] is ':' or '-';
            _start = _lineStart = _next;
            var ambiguous = _unconfirmed;
            _unconfirmed = false;
            if (ambiguous || SearchPaths.IsWithheld(path, sensitiveFiles))
            {
                if (numbered && rest[digits] == ':')
                {
                    _withheld++;
                }

                return null;
            }

            if (!numbered)
            {
                return path + rest;
            }

            var separator = rest[digits];
            var number = rest[..digits];
            var after = rest[(digits + 1)..];

            return lineNumbers ? $"{path}{separator}{number}{separator}{after}" : $"{path}{separator}{after}";
        }

        // rg omits the NUL in binary-file notices. A multiline filename can look like a notice,
        // so prefer an existing full path and withhold the record if neither path can be confirmed.
        private string? ReadNotice(int suffixStart)
        {
            var nulAfter = NulAfterLine();
            var longerExists = nulAfter < output.Length && nulAfter - _start <= _LongestPath &&
                               IsExistingFile(output[_start..nulAfter]);

            var noticePath = output[_start..suffixStart];
            if (longerExists || !IsExistingFile(noticePath))
            {
                _unconfirmed |= !longerExists;
                _lineStart = _next;

                return null;
            }

            var text = output[_start.._lineEnd];
            _start = _lineStart = _next;
            _unconfirmed = false;
            // A separator pending from a withheld text group doesn't belong to the notice.
            _separatorPending = false;

            return sensitiveFiles.IsSensitive(noticePath) ? null : text;
        }

        private int NulAfterLine()
        {
            if (_nulAfter < _next)
            {
                var found = output.IndexOf('\0', _next);
                _nulAfter = found < 0 ? output.Length : found;
            }

            return _nulAfter;
        }

        private void Keep(string text)
        {
            if (_anyKept)
            {
                _kept.Append('\n');
            }

            if (_separatorPending)
            {
                _kept.Append("--\n");
            }

            _kept.Append(text);
            _anyKept = true;
            _separatorPending = false;
        }

        private static int LeadingDigits(string text)
        {
            var digits = 0;
            while (digits < text.Length && char.IsAsciiDigit(text[digits]))
            {
                digits++;
            }

            return digits;
        }
    }

    private sealed class ListedFileOutput(bool hasContext)
    {
        private readonly List<string> _errors = [];
        private readonly StringBuilder _output = new();
        private int _exitCode = 1;

        public bool Capped { get; private set; }

        public int Room => _MaxOutputChars - _output.Length;

        public void Add(RipgrepResult batch, IReadOnlyList<string> arguments)
        {
            Capped = batch.OutputCapped;
            var text = batch.StandardOutput;
            if (text.Length > 0)
            {
                // rg separates text groups, but never prefixes a binary notice with "--".
                // Charge the separator only once we know what the next batch starts with.
                if (hasContext && _output.Length > 0 && StartsWithTextGroup(text, arguments))
                {
                    _output.Append("--\n");
                }

                _output.Append(text);
                if (_output.Length > _MaxOutputChars)
                {
                    _output.Length = _MaxOutputChars;
                    Capped = true;
                }
                _exitCode = 0;
            }
            else if (batch.ExitCode >= 2)
            {
                _errors.Add(batch.StandardError);
            }
        }

        private static bool StartsWithTextGroup(string text, IReadOnlyList<string> arguments)
        {
            // Only text records start with path + NUL. An earlier LF can be part of a
            // listed filename, or it can end a binary notice before the first text hit.
            var nul = text.IndexOf('\0');
            return nul >= 0 && (!text.AsSpan(0, nul).Contains('\n') || arguments.Contains(text[..nul]));
        }

        public RipgrepResult ToResult()
        {
            if (_output.Length == 0 && _errors.Count > 0)
            {
                return new RipgrepResult(2, string.Empty, _errors[0]);
            }

            return new RipgrepResult(_exitCode, _output.ToString(), string.Empty, Capped);
        }
    }
}
