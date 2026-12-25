using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tools;

// Wire arguments arrive as JsonElements; tests can pass plain CLR values.
public static class ToolArgs
{
    private const string _NotAbsoluteFilePath = "error: file_path must be an absolute path";

    public static bool TryGetAbsoluteFilePath(AIFunctionArguments args, out string filePath, [NotNullWhen(false)] out string? error)
    {
        filePath = GetString(args, "file_path") ?? string.Empty;
        error = Path.IsPathFullyQualified(filePath) ? null : _NotAbsoluteFilePath;

        return error is null;
    }

    public static string? DirectoryError(string filePath)
    {
        return Directory.Exists(filePath) ? $"error: {filePath} is a directory" : null;
    }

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

    public static bool TryGetStringArray(object? value, [NotNullWhen(true)] out string[]? items)
    {
        items = null;
        switch (value)
        {
            case null or string or byte[]:
                return false;
            case string[] array:
                if (array.Any(item => item is null))
                {
                    return false;
                }

                items = [.. array];
                return true;
            case JsonElement { ValueKind: JsonValueKind.Array } element:
            {
                var list = new List<string>(element.GetArrayLength());
                foreach (var entry in element.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.String)
                    {
                        return false;
                    }

                    list.Add(entry.GetString()!);
                }

                items = list.ToArray();
                return true;
            }
            case JsonDocument document:
                return TryGetStringArray(document.RootElement, out items);
            case JsonArray array:
            {
                var list = new List<string>(array.Count);
                foreach (var entry in array)
                {
                    if (!TryGetJsonValueString(entry, out var text))
                    {
                        return false;
                    }

                    list.Add(text);
                }

                items = list.ToArray();
                return true;
            }
            case JsonNode:
                return false;
            case System.Collections.IEnumerable sequence
                when value is not System.Collections.IDictionary
                     and not IReadOnlyDictionary<string, object?>
                     and not IReadOnlyDictionary<string, JsonElement>:
            {
                var list = new List<string>();
                foreach (var entry in sequence)
                {
                    switch (entry)
                    {
                        case string text:
                            list.Add(text);
                            break;
                        case JsonElement { ValueKind: JsonValueKind.String } element:
                            list.Add(element.GetString()!);
                            break;
                        case JsonNode node when TryGetJsonValueString(node, out var text):
                            list.Add(text);
                            break;
                        default:
                            return false;
                    }
                }

                items = list.ToArray();
                return true;
            }
            default:
                return false;
        }
    }

    private static bool TryGetJsonValueString(JsonNode? node, [NotNullWhen(true)] out string? text)
    {
        if (node is JsonValue jv && jv.GetValueKind() == JsonValueKind.String)
        {
            if (jv.TryGetValue<string>(out text))
            {
                return true;
            }

            if (jv.TryGetValue<JsonElement>(out var element) && element.ValueKind == JsonValueKind.String)
            {
                text = element.GetString()!;
                return true;
            }
        }

        text = null;
        return false;
    }
}
