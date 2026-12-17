using System.Text.Json;
using System.Text.Json.Nodes;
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
    private readonly Func<AIFunctionArguments, bool>? _keepWholeOutput;

    public ToolFunction(
        string name,
        string description,
        string schemaJson,
        ToolAccess access,
        Func<AIFunctionArguments, CancellationToken, Task<string>> handler,
        IReadOnlyList<string>? pathArgs = null,
        bool managesOwnTimeout = false,
        bool preserveSuccessfulResult = false,
        Action<FunctionInvocationContext, object?>? invocationCompleted = null,
        Func<AIFunctionArguments, bool>? keepWholeOutput = null,
        ToolTruncation truncation = ToolTruncation.Head)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(schemaJson);
        if (!Enum.IsDefined(access))
        {
            throw new ArgumentOutOfRangeException(nameof(access), access, "Unknown tool access.");
        }

        if (!Enum.IsDefined(truncation))
        {
            throw new ArgumentOutOfRangeException(nameof(truncation), truncation, "Unknown tool truncation.");
        }

        Name = name;
        Description = description ?? string.Empty;
        JsonSchema = Canonicalize(schemaJson);
        _handler = handler ?? throw new ArgumentNullException(nameof(handler));
        ManagesOwnTimeout = managesOwnTimeout;
        PreserveSuccessfulResult = preserveSuccessfulResult;
        InvocationCompleted = invocationCompleted;
        _keepWholeOutput = keepWholeOutput;
        Truncation = truncation;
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

    /// <summary>How output longer than <c>tools.maxResultChars</c> is cut before spilling the full text.</summary>
    public ToolTruncation Truncation { get; }

    /// <summary>
    ///     True when a successful call with these arguments returns its output whole: the invoker neither truncates it to
    ///     <c>tools.maxResultChars</c> nor spills it (<c>Read</c> with <c>full: true</c>, which bounds its own output). Unlike
    ///     <see cref="PreserveSuccessfulResult" />, hook context is composed as for any other result.
    /// </summary>
    public bool KeepsWholeOutput(AIFunctionArguments arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        return _keepWholeOutput?.Invoke(arguments) == true;
    }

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

        return JsonSerializer.SerializeToElement(SortKeys(node), CommonJsonContext.Default.JsonNode);
    }

    private static JsonNode? SortKeys(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject jsonObject:
                var sorted = new JsonObject();
                foreach (var property in jsonObject.OrderBy(p => p.Key, StringComparer.Ordinal).ToList())
                {
                    sorted[property.Key] = SortKeys(property.Value?.DeepClone());
                }

                return sorted;
            case JsonArray array:
                var copy = new JsonArray();
                foreach (var item in array)
                {
                    copy.Add(SortKeys(item?.DeepClone()));
                }

                return copy;
            default:
                return node?.DeepClone();
        }
    }
}
