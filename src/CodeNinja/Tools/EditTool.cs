using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using CodeNinja.Config;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tools;

/// <summary>
///     <c>Edit</c>: exact (ordinal) string replacement in an existing file (Claude Code shape, <c>editFormat</c> <c>searchReplace</c>).
///     A failed edit leaves the file byte-for-byte unchanged; a leading UTF-8 BOM is preserved.
/// </summary>
public static class EditTool
{
    public const string Name = "Edit";

    private const string _Description =
        "Performs exact string replacements in files. The file_path parameter must be an absolute path. " +
        "old_string must match the file's text exactly, including whitespace and indentation. " +
        "The edit fails if old_string is not unique in the file; either include more surrounding context to make it unique " +
        "or set replace_all to true to replace every occurrence. new_string must differ from old_string.";

    private const string _Schema = """
                                  {
                                    "type": "object",
                                    "properties": {
                                      "file_path": { "type": "string", "description": "The absolute path to the file to modify" },
                                      "old_string": { "type": "string", "description": "The text to replace" },
                                      "new_string": { "type": "string", "description": "The text to replace it with (must be different from old_string)" },
                                      "replace_all": { "type": "boolean", "default": false, "description": "Replace all occurrences of old_string (default false)" }
                                    },
                                    "required": ["file_path", "old_string", "new_string"],
                                    "additionalProperties": false
                                  }
                                  """;

    private static readonly UTF8Encoding _utf8Strict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly byte[] _bom = [0xEF, 0xBB, 0xBF];

    public static ToolFunction Create()
    {
        return new ToolFunction(Name, _Description, _Schema, ToolAccess.Write, ExecuteAsync, ["file_path"]);
    }

    private static async Task<string> ExecuteAsync(AIFunctionArguments args, CancellationToken cancellationToken)
    {
        if (!ToolArgs.TryGetAbsoluteFilePath(args, out var filePath, out var error))
        {
            return error;
        }

        var oldString = ToolArgs.GetString(args, "old_string") ?? string.Empty;
        var newString = ToolArgs.GetString(args, "new_string") ?? string.Empty;
        var replaceAll = ToolArgs.GetBool(args, "replace_all") ?? false;

        if (StringsError(oldString, newString) is { } invalid)
        {
            return invalid;
        }

        if (ToolArgs.ExistingFileError(filePath) is { } missing)
        {
            return missing;
        }

        var bytes = await File.ReadAllBytesAsync(filePath, cancellationToken);
        var hasBom = bytes.AsSpan().StartsWith(_bom);
        if (!TryDecode(bytes, hasBom, out var text))
        {
            return $"error: {filePath} is not valid UTF-8 text";
        }

        var count = CountOccurrences(text, oldString);
        if (count == 0)
        {
            return NotFoundError(filePath, text, oldString);
        }

        if (count > 1 && !replaceAll)
        {
            return $"error: old_string found {count.ToString(CultureInfo.InvariantCulture)} times in {filePath}; " +
                   "set replace_all to true or include more surrounding context to make it unique";
        }

        var updated = replaceAll
            ? text.Replace(oldString, newString, StringComparison.Ordinal)
            : ReplaceFirst(text, oldString, newString);

        var body = _utf8Strict.GetBytes(updated);
        var output = hasBom ? [.. _bom, .. body] : body;

        // The token only decides whether the write starts: a cancel mid-write could leave the file truncated, so a
        // started write is never cut short by cancellation. It runs off the caller's thread, so the invoker's timeout and
        // a Ctrl+C still release the call while a slow write finishes.
        await Task.Run(() => File.WriteAllBytes(filePath, output), cancellationToken);

        var noun = count == 1 ? "replacement" : "replacements";

        return $"The file {filePath} has been updated ({count.ToString(CultureInfo.InvariantCulture)} {noun}).";
    }

    /// <summary>The result for an empty <c>old_string</c> or one equal to <c>new_string</c>; null when they are usable.</summary>
    private static string? StringsError(string oldString, string newString)
    {
        if (oldString.Length == 0)
        {
            return "error: old_string must not be empty";
        }

        if (string.Equals(oldString, newString, StringComparison.Ordinal))
        {
            return "error: old_string and new_string are identical";
        }

        return null;
    }

    /// <summary>The file's text after a leading BOM, strictly decoded; false when it is not valid UTF-8.</summary>
    private static bool TryDecode(byte[] bytes, bool hasBom, [NotNullWhen(true)] out string? text)
    {
        try
        {
            text = _utf8Strict.GetString(bytes, hasBom ? _bom.Length : 0, bytes.Length - (hasBom ? _bom.Length : 0));

            return true;
        }
        catch (DecoderFallbackException)
        {
            text = null;

            return false;
        }
    }

    private static string NotFoundError(string filePath, string text, string oldString)
    {
        // The file's CRLF line breaks cannot match an LF-only multi-line old_string; say so instead of fuzzy matching.
        var crlfHint = text.Contains("\r\n", StringComparison.Ordinal)
                       && oldString.Contains('\n', StringComparison.Ordinal)
                       && !oldString.Contains("\r\n", StringComparison.Ordinal);

        return crlfHint
            ? $"error: old_string not found in {filePath} (the file uses CRLF line endings; use \\r\\n line breaks in old_string)"
            : $"error: old_string not found in {filePath}";
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }

    private static string ReplaceFirst(string text, string oldString, string newString)
    {
        var index = text.IndexOf(oldString, StringComparison.Ordinal);

        return string.Concat(text.AsSpan(0, index), newString, text.AsSpan(index + oldString.Length));
    }
}
