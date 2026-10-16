using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tools;

/// <summary>
///     Small argument readers tolerant of <see cref="JsonElement" /> values (from the wire) and plain CLR values (from tests).
/// </summary>
public static class ToolArgs
{
    /// <summary>The result of a file tool whose <c>file_path</c> is not absolute.</summary>
    private const string _NotAbsoluteFilePath = "error: file_path must be an absolute path";

    /// <summary>
    ///     The preamble the file tools (<c>Read</c>, <c>Edit</c>, <c>Write</c>, <c>Delete</c>, <c>Symbols</c>, <c>LSP</c>) share: the
    ///     <c>file_path</c> argument (empty when missing), and false with <paramref name="error" />, the result the tool
    ///     returns, when it is not absolute.
    /// </summary>
    public static bool TryGetAbsoluteFilePath(AIFunctionArguments args, out string filePath, [NotNullWhen(false)] out string? error)
    {
        filePath = GetString(args, "file_path") ?? string.Empty;
        error = Path.IsPathFullyQualified(filePath) ? null : _NotAbsoluteFilePath;

        return error is null;
    }

    /// <summary>The result for a <paramref name="filePath" /> that is a directory; null otherwise.</summary>
    public static string? DirectoryError(string filePath)
    {
        return Directory.Exists(filePath) ? $"error: {filePath} is a directory" : null;
    }

    /// <summary>The result for a <paramref name="filePath" /> that is a directory or names no file; null for a file.</summary>
    public static string? ExistingFileError(string filePath)
    {
        return DirectoryError(filePath) ?? (File.Exists(filePath) ? null : $"error: file not found: {filePath}");
    }

    public static string? GetString(AIFunctionArguments args, string name)
    {
        if (!args.TryGetValue(name, out var value) || value is null)
        {
            return null;
        }

        return value switch
        {
            string s => s,
            JsonElement { ValueKind: JsonValueKind.String } je => je.GetString(),
            JsonElement { ValueKind: JsonValueKind.Null } => null,
            JsonElement je => je.GetRawText(),
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString()
        };
    }

    public static int? GetInt(AIFunctionArguments args, string name)
    {
        if (!args.TryGetValue(name, out var value) || value is null)
        {
            return null;
        }

        switch (value)
        {
            case int i:
                return i;
            case long l:
                return (int)Math.Clamp(l, int.MinValue, int.MaxValue);
            case double d:
                return (int)Math.Clamp(d, int.MinValue, int.MaxValue);
            case JsonElement { ValueKind: JsonValueKind.Number } je:
                if (je.TryGetInt32(out var n))
                {
                    return n;
                }

                return (int)Math.Clamp(je.GetDouble(), int.MinValue, int.MaxValue);
            case JsonElement { ValueKind: JsonValueKind.String } js when int.TryParse(js.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var p):
                return p;
            case string s when int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ps):
                return ps;
            default:
                return null;
        }
    }

    public static bool? GetBool(AIFunctionArguments args, string name)
    {
        if (!args.TryGetValue(name, out var value) || value is null)
        {
            return null;
        }

        return value switch
        {
            bool b => b,
            JsonElement { ValueKind: JsonValueKind.True } => true,
            JsonElement { ValueKind: JsonValueKind.False } => false,
            string s when bool.TryParse(s, out var pb) => pb,
            _ => null
        };
    }
}
