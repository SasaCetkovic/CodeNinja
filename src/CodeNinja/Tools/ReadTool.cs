using System.Globalization;
using System.Text;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tools;

/// <summary>
/// <c>Read</c>: reads a text file by absolute path and returns <c>cat -n</c> style lines (Claude Code shape).
/// </summary>
public static class ReadTool
{
    public const string Name = "Read";
    public const int DefaultLimit = 2000;
    public const int MaxLineLength = 2000;

    private const string Description =
        "Reads a file from the local filesystem. The file_path parameter must be an absolute path, not a relative path. " +
        "By default, it reads up to 2000 lines starting from the beginning of the file. You can optionally specify a line offset " +
        "(1-based) and limit, which is especially handy for long files. Any lines longer than 2000 characters will be truncated. " +
        "Results are returned using cat -n format, with line numbers starting at 1.";

    private const string Schema = """
        {
          "type": "object",
          "properties": {
            "file_path": { "type": "string", "description": "The absolute path to the file to read" },
            "offset": { "type": "integer", "minimum": 0, "description": "The line number to start reading from (1-based). Only provide if the file is too large to read at once" },
            "limit": { "type": "integer", "minimum": 1, "description": "The number of lines to read. Only provide if the file is too large to read at once." }
          },
          "required": ["file_path"],
          "additionalProperties": false
        }
        """;

    public static ToolFunction Create() =>
        new(Name, Description, Schema, "read", ExecuteAsync);

    public static async Task<string> ExecuteAsync(AIFunctionArguments args, CancellationToken cancellationToken)
    {
        string filePath = ToolArgs.GetString(args, "file_path") ?? string.Empty;
        if (!Path.IsPathFullyQualified(filePath))
        {
            return "error: file_path must be an absolute path";
        }

        if (Directory.Exists(filePath))
        {
            return $"error: {filePath} is a directory";
        }

        if (!File.Exists(filePath))
        {
            return $"error: file not found: {filePath}";
        }

        int offset = Math.Max(1, ToolArgs.GetInt(args, "offset") ?? 1);
        int limit = ToolArgs.GetInt(args, "limit") ?? DefaultLimit;
        if (limit < 1)
        {
            limit = DefaultLimit;
        }

        var sb = new StringBuilder();
        int lineNumber = 0;
        int emitted = 0;
        await foreach (string line in File.ReadLinesAsync(filePath, cancellationToken).ConfigureAwait(false))
        {
            lineNumber++;
            if (lineNumber < offset)
            {
                continue;
            }

            if (emitted >= limit)
            {
                continue; // keep counting so the reply can say how much is left
            }

            string text = line.Length > MaxLineLength ? line[..MaxLineLength] : line;
            sb.Append(lineNumber.ToString(CultureInfo.InvariantCulture).PadLeft(6)).Append('\t').Append(text).Append('\n');
            emitted++;
        }

        if (lineNumber == 0)
        {
            return "(file is empty)";
        }

        if (emitted == 0)
        {
            return $"(no lines at offset {offset}; the file has {lineNumber} lines)";
        }

        int remaining = lineNumber - (offset - 1) - emitted;
        if (remaining > 0)
        {
            sb.Append($"(file continues: {remaining} more lines; use offset to read more)\n");
        }

        return sb.ToString();
    }
}
