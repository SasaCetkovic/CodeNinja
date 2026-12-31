using System.Globalization;
using System.Text;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tools;

public static class ReadTool
{
    public const string Name = "Read";
    private const int _DefaultLimit = 2000;
    private const int _MaxLineLength = 2000;

    private const string _Description =
        "Reads a file from the local filesystem. The file_path parameter must be an absolute path, not a relative path. " +
        "By default, it reads up to 2000 lines starting from the beginning of the file. You can optionally specify a line offset " +
        "(1-based) and limit, which is especially handy for long files. Any lines longer than 2000 characters will be truncated, " +
        "ending in a marker that says how many characters were left out. Set full to true to get the selected lines whole, with " +
        "no line or result truncated; without a limit it then reads every line from offset, and a result longer than the " +
        "tools.read.maxFullChars setting (default 100,000 characters) is an error. " +
        "Results are returned using cat -n format, with line numbers starting at 1.";

    private const string _Schema = """
                                  {
                                    "type": "object",
                                    "properties": {
                                      "file_path": { "type": "string", "description": "The absolute path to the file to read" },
                                      "offset": { "type": "integer", "minimum": 0, "description": "The line number to start reading from (1-based). Only provide if the file is too large to read at once" },
                                      "limit": { "type": "integer", "minimum": 1, "description": "The number of lines to read. Only provide if the file is too large to read at once." },
                                      "full": { "type": "boolean", "description": "Return the selected lines whole, without truncating long lines or the result. Use it when a line was truncated or the whole file is needed." }
                                    },
                                    "required": ["file_path"],
                                    "additionalProperties": false
                                  }
                                  """;

    public static ToolFunction Create(int maxFullChars = ReadToolSettings.DefaultMaxFullChars, bool grepHint = true)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxFullChars);

        // The description stays the same whatever the setting, so changing it leaves the tools prefix unchanged.
        return ToolFunction.NativeFile(
            Name,
            _Description,
            _Schema,
            ToolAccess.Read,
            (args, call, token) => ExecuteAsync(args, maxFullChars, grepHint, call, token),
            keepWholeOutput: IsFull);
    }

    // Full reads bypass invoker truncation because ExecuteAsync enforces maxFullChars.
    private static bool IsFull(AIFunctionArguments args)
    {
        return ToolArgs.GetBool(args, "full") == true;
    }

    private static async Task<string> ExecuteAsync(
        AIFunctionArguments args,
        int maxFullChars,
        bool grepHint,
        NativeFileCall? call,
        CancellationToken cancellationToken)
    {
        if (!ToolArgs.TryGetAbsoluteFilePath(args, out var filePath, out var error))
        {
            return error;
        }

        if (ToolArgs.ExistingFileError(filePath) is { } failure)
        {
            // File.Exists can also fail on inaccessible files. The observer separately checks metadata.
            if (call != null) call.Missing = !Directory.Exists(filePath);
            return failure;
        }

        var full = IsFull(args);
        var offset = Math.Max(1, ToolArgs.GetInt(args, "offset") ?? 1);
        var limit = ToolArgs.GetInt(args, "limit") is > 0 and var requested
            ? requested
            : full ? int.MaxValue : _DefaultLimit;

        var lines = full
            ? new NumberedLines(offset, limit, maxLineLength: null, maxChars: maxFullChars)
            : new NumberedLines(offset, limit, _MaxLineLength, maxChars: null);
        await foreach (var line in File.ReadLinesAsync(filePath, cancellationToken))
        {
            lines.Add(line);
        }

        if (call != null) call.CompleteRead = lines.IsWhole;
        return lines.ToResult(grepHint);
    }

    private static string FullTooLong(int maxChars, int offset, int fit, bool grepHint)
    {
        var max = maxChars.ToString(CultureInfo.InvariantCulture);
        var first = offset.ToString(CultureInfo.InvariantCulture);
        if (fit == 0)
        {
            return $"error: with full: true line {first} alone would come to more than {max} characters, the limit set by " +
                   "tools.read.maxFullChars; " + (grepHint ? "find the text you need in it with Grep" : "omit full for a truncated view");
        }

        var count = fit.ToString(CultureInfo.InvariantCulture);

        return $"error: with full: true the result would be longer than {max} characters, the limit set by tools.read.maxFullChars; " +
               $"the first {count} lines from line {first} fit (offset {first}, limit {count}); read the rest from later offsets" +
               (grepHint ? ", or find the text you need with Grep" : "");
    }

    private static string Footer(int remaining)
    {
        return $"(file continues: {remaining.ToString(CultureInfo.InvariantCulture)} more lines; use offset to read more)\n";
    }

    private static string CutLine(string line, int maxLength)
    {
        if (line.Length <= maxLength)
        {
            return line;
        }

        var kept = maxLength;
        if (char.IsHighSurrogate(line[kept - 1]) && char.IsLowSurrogate(line[kept]))
        {
            kept--;
        }

        var omitted = (line.Length - kept).ToString(CultureInfo.InvariantCulture);

        return string.Concat(line.AsSpan(0, kept), $" [... {omitted} more characters on this line; Read with full: true for whole lines]");
    }

    private sealed class NumberedLines(int offset, int limit, int? maxLineLength, int? maxChars)
    {
        private readonly StringBuilder _text = new();

        // The footer length depends on how many lines remain, so we can't know what fits until EOF.
        private readonly List<int>? _ends = maxChars is null ? null : [];
        private int _emitted;
        private int _lineNumber;
        private bool _overflowed;
        private bool _cut;

        public bool IsWhole => offset == 1 && !_cut && _emitted == _lineNumber;

        public void Add(string line)
        {
            _lineNumber++;

            if (_lineNumber < offset)
            {
                return;
            }

            if (_emitted >= limit || _overflowed)
            {
                return; // keep counting so the reply can say how much is left
            }

            var text = maxLineLength is { } maxLength ? CutLine(line, maxLength) : line;
            _cut |= !ReferenceEquals(text, line);
            var number = _lineNumber.ToString(CultureInfo.InvariantCulture).PadLeft(6);
            if (maxChars is { } max && (long)_text.Length + number.Length + text.Length + 2 > max)
            {
                _overflowed = true;

                return;
            }

            _text.Append(number).Append('\t').Append(text).Append('\n');
            _emitted++;
            _ends?.Add(_text.Length);
        }

        public string ToResult(bool grepHint)
        {
            if (_lineNumber == 0)
            {
                return "(file is empty)";
            }

            if (_emitted == 0 && !_overflowed)
            {
                return $"(no lines at offset {offset}; the file has {_lineNumber} lines)";
            }

            var remaining = _lineNumber - (offset - 1) - _emitted;
            var footer = remaining > 0 ? Footer(remaining) : string.Empty;
            if (maxChars is { } max && (_overflowed || _text.Length + footer.Length > max))
            {
                return FullTooLong(max, offset, Fit(max), grepHint);
            }

            return _text.Append(footer).ToString();
        }

        private int Fit(int max)
        {
            var selected = _lineNumber - (offset - 1);
            var fit = _emitted;
            while (fit > 0 && _ends![fit - 1] + Footer(selected - fit).Length > max)
            {
                fit--;
            }

            return fit;
        }
    }
}
