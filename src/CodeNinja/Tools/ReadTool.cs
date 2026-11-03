using System.Globalization;
using System.Text;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tools;

/// <summary>
///     <c>Read</c>: reads a text file by absolute path and returns <c>cat -n</c> style lines (Claude Code shape).
/// </summary>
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

    /// <param name="maxFullChars">
    ///     The longest result of a <c>full: true</c> call (<c>tools.read.maxFullChars</c>); a longer one is an
    ///     <c>error:</c> result.
    /// </param>
    public static ToolFunction Create(int maxFullChars = ReadToolSettings.DefaultMaxFullChars)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxFullChars);

        // The description stays the same whatever the setting, so changing it leaves the tools prefix unchanged.
        return new ToolFunction(
            Name,
            _Description,
            _Schema,
            ToolAccess.Read,
            (args, cancellationToken) => ExecuteAsync(args, maxFullChars, cancellationToken),
            keepWholeOutput: IsFull);
    }

    /// <summary>A <c>full: true</c> call, whose output the invoker leaves whole: <see cref="ExecuteAsync" /> bounds it.</summary>
    private static bool IsFull(AIFunctionArguments args)
    {
        return ToolArgs.GetBool(args, "full") == true;
    }

    private static async Task<string> ExecuteAsync(AIFunctionArguments args, int maxFullChars, CancellationToken cancellationToken)
    {
        if (!ToolArgs.TryGetAbsoluteFilePath(args, out var filePath, out var error))
        {
            return error;
        }

        if (ToolArgs.ExistingFileError(filePath) is { } failure)
        {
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

        return lines.ToResult();
    }

    /// <summary>The refusal of a <c>full</c> read whose first <paramref name="fit" /> lines from <paramref name="offset" /> fit.</summary>
    private static string FullTooLong(int maxChars, int offset, int fit)
    {
        var max = maxChars.ToString(CultureInfo.InvariantCulture);
        var first = offset.ToString(CultureInfo.InvariantCulture);
        if (fit == 0)
        {
            return $"error: with full: true line {first} alone would come to more than {max} characters, the limit set by " +
                   "tools.read.maxFullChars; find the text you need in it with Grep";
        }

        var count = fit.ToString(CultureInfo.InvariantCulture);

        return $"error: with full: true the result would be longer than {max} characters, the limit set by tools.read.maxFullChars; " +
               $"the first {count} lines from line {first} fit (offset {first}, limit {count}); read the rest from later offsets, " +
               "or find the text you need with Grep";
    }

    private static string Footer(int remaining)
    {
        return $"(file continues: {remaining.ToString(CultureInfo.InvariantCulture)} more lines; use offset to read more)\n";
    }

    /// <summary>
    ///     The first <paramref name="maxLength" /> UTF-16 units of a longer line, one fewer when the cut would split a
    ///     surrogate pair, then a marker counting the units left out.
    /// </summary>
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

    /// <summary>
    ///     The <c>cat -n</c> lines from <c>offset</c>, at most <c>limit</c> of them, each cut at <c>maxLineLength</c> unless
    ///     it is null, and the count of every line read. With <c>maxChars</c>, a line that would take the text past it is
    ///     not kept, and the result is then an <c>error:</c> that says how many lines fit.
    /// </summary>
    private sealed class NumberedLines(int offset, int limit, int? maxLineLength, int? maxChars)
    {
        private readonly StringBuilder _text = new();

        // The text's length after each kept line, to find how many lines fit with the footer they would end with.
        private readonly List<int>? _ends = maxChars is null ? null : [];
        private int _emitted;
        private int _lineNumber;
        private bool _overflowed;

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

        public string ToResult()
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
                return FullTooLong(max, offset, Fit(max));
            }

            return _text.Append(footer).ToString();
        }

        /// <summary>
        ///     The most lines from <c>offset</c> that fit in <paramref name="max" /> with the footer a read of just them
        ///     would end with.
        /// </summary>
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
