using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tools;

/// <summary>
/// A built-in tool exposed to the model as an <see cref="AIFunction"/> (AD-7).
/// Carries a canonical (recursively key-sorted) JSON schema and <c>cn.access</c> metadata.
/// Argument validation is not done here: the choke point validates before invoking.
/// </summary>
public sealed class ToolFunction : AIFunction
{
    public const string AccessKey = "cn.access";
    public const string PathArgsKey = "cn.pathArgs";

    private readonly Func<AIFunctionArguments, CancellationToken, Task<string>> _handler;
    private readonly IReadOnlyDictionary<string, object?> _additionalProperties;

    public ToolFunction(
        string name,
        string description,
        string schemaJson,
        string access,
        Func<AIFunctionArguments, CancellationToken, Task<string>> handler,
        IReadOnlyList<string>? pathArgs = null,
        bool managesOwnTimeout = false,
        bool preserveSuccessfulResult = false,
        Action<FunctionInvocationContext, object?>? invocationCompleted = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(schemaJson);
        ArgumentException.ThrowIfNullOrWhiteSpace(access);
        Name = name;
        Description = description ?? string.Empty;
        JsonSchema = Canonicalize(schemaJson);
        _handler = handler ?? throw new ArgumentNullException(nameof(handler));
        ManagesOwnTimeout = managesOwnTimeout;
        PreserveSuccessfulResult = preserveSuccessfulResult;
        InvocationCompleted = invocationCompleted;
        var properties = new Dictionary<string, object?> { [AccessKey] = access };
        if (pathArgs is { Count: > 0 })
        {
            properties[PathArgsKey] = pathArgs.ToArray();
        }
        _additionalProperties = properties;
    }

    /// <summary>
    /// The tool's <c>cn.access</c> (<c>read</c>, <c>write</c> or <c>exec</c>); a tool without it is treated as <c>exec</c>.
    /// </summary>
    public static string ToolAccess(AIFunction function)
    {
        ArgumentNullException.ThrowIfNull(function);
        return function.AdditionalProperties.TryGetValue(AccessKey, out var value) && value is string access && !string.IsNullOrWhiteSpace(access)
            ? access
            : "exec";
    }

    public override string Name { get; }

    /// <summary>
    /// True when the tool enforces its own timeout (e.g. <c>Bash</c>), so the invoker skips the generic <c>tools.timeoutSeconds</c> limit.
    /// Deliberately not in <see cref="AdditionalProperties"/>.
    /// </summary>
    public bool ManagesOwnTimeout { get; }

    /// <summary>Keep successful output intact, including trailing whitespace, when composing hook context.</summary>
    public bool PreserveSuccessfulResult { get; }

    /// <summary>Optional transient coordination notified after the entire invocation pipeline completes.</summary>
    public Action<FunctionInvocationContext, object?>? InvocationCompleted { get; }

    public override string Description { get; }

    public override JsonElement JsonSchema { get; }

    public override IReadOnlyDictionary<string, object?> AdditionalProperties => _additionalProperties;

    protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        return await _handler(arguments, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Parses schema JSON and rebuilds every object with its keys ordered ordinally (recursively); array order is kept.
    /// </summary>
    public static JsonElement Canonicalize(string schemaJson)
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
/// Small argument readers tolerant of <see cref="JsonElement"/> values (from the wire) and plain CLR values (from tests).
/// </summary>
public static class ToolArgs
{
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
                if (je.TryGetInt32(out int n)) return n;
                return (int)Math.Clamp(je.GetDouble(), int.MinValue, int.MaxValue);
            case JsonElement { ValueKind: JsonValueKind.String } js when int.TryParse(js.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int p):
                return p;
            case string s when int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int ps):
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
            string s when bool.TryParse(s, out bool pb) => pb,
            _ => null
        };
    }
}
