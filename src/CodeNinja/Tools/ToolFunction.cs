using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodeNinja.Config;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tools;

/// <summary>
///     A built-in tool exposed to the model as an <see cref="AIFunction" />.
///     Carries a canonical (recursively key-sorted) JSON schema and <c>cn.access</c> metadata (its <see cref="ToolAccess" />).
///     Argument validation is not done here: the choke point validates before invoking.
/// </summary>
public sealed class ToolFunction : AIFunction
{
    private const string _AccessKey = "cn.access";
    public const string PathArgsKey = "cn.pathArgs";

    private readonly Func<AIFunctionArguments, CancellationToken, Task<string>> _handler;

    public ToolFunction(
        string name,
        string description,
        string schemaJson,
        ToolAccess access,
        Func<AIFunctionArguments, CancellationToken, Task<string>> handler,
        IReadOnlyList<string>? pathArgs = null,
        bool managesOwnTimeout = false,
        bool preserveSuccessfulResult = false,
        Action<FunctionInvocationContext, object?>? invocationCompleted = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(schemaJson);
        Name = name;
        Description = description ?? string.Empty;
        JsonSchema = Canonicalize(schemaJson);
        _handler = handler ?? throw new ArgumentNullException(nameof(handler));
        ManagesOwnTimeout = managesOwnTimeout;
        PreserveSuccessfulResult = preserveSuccessfulResult;
        InvocationCompleted = invocationCompleted;
        var properties = new Dictionary<string, object?> { [_AccessKey] = access };
        if (pathArgs is { Count: > 0 })
        {
            properties[PathArgsKey] = pathArgs.ToArray();
        }

        AdditionalProperties = properties;
    }

    public override string Name { get; }

    /// <summary>
    ///     True when the tool enforces its own timeout (e.g. <c>Bash</c>), so the invoker skips the generic <c>tools.timeoutSeconds</c> limit.
    ///     Deliberately not in <see cref="AdditionalProperties" />.
    /// </summary>
    public bool ManagesOwnTimeout { get; }

    /// <summary>Keep successful output intact, including trailing whitespace, when composing hook context.</summary>
    public bool PreserveSuccessfulResult { get; }

    /// <summary>Optional transient coordination notified after the entire invocation pipeline completes.</summary>
    public Action<FunctionInvocationContext, object?>? InvocationCompleted { get; }

    public override string Description { get; }

    public override JsonElement JsonSchema { get; }

    public override IReadOnlyDictionary<string, object?> AdditionalProperties { get; }

    /// <summary>The tool's <c>cn.access</c>; a tool without it is treated as <see cref="ToolAccess.Exec" />.</summary>
    public static ToolAccess GetAccess(AIFunction function)
    {
        ArgumentNullException.ThrowIfNull(function);

        return function.AdditionalProperties.TryGetValue(_AccessKey, out var value) && value is ToolAccess access
            ? access
            : ToolAccess.Exec;
    }

    protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        return await _handler(arguments, cancellationToken);
    }

    /// <summary>
    ///     Parses schema JSON and rebuilds every object with its keys ordered ordinally (recursively); array order is kept.
    /// </summary>
    private static JsonElement Canonicalize(string schemaJson)
    {
        var node = JsonNode.Parse(schemaJson);

        return JsonSerializer.SerializeToElement(SortKeys(node));
    }

    private static JsonNode? SortKeys(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                var sorted = new JsonObject();
                foreach (var kvp in obj.OrderBy(p => p.Key, StringComparer.Ordinal).ToList())
                {
                    sorted[kvp.Key] = SortKeys(kvp.Value?.DeepClone());
                }

                return sorted;
            case JsonArray arr:
                var copy = new JsonArray();
                foreach (var item in arr)
                {
                    copy.Add(SortKeys(item?.DeepClone()));
                }

                return copy;
            default:
                return node?.DeepClone();
        }
    }
}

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
