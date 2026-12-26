using System.Text.Json;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tools;

/// <summary>Direct calls bypass the argument validation in <see cref="ToolInvoker" />.</summary>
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

    // Private dispatch data for the two MCP discovery tools; never part of a provider schema.
    internal McpCatalog? Catalog { get; init; }

    public bool ManagesOwnTimeout { get; }

    /// <summary>Transcript markers can depend on exact output, including trailing whitespace.</summary>
    public bool PreserveSuccessfulResult { get; }

    public ToolTruncation Truncation { get; }

    /// <summary>Only tools that bound their own output should bypass truncation and spill.</summary>
    public bool KeepsWholeOutput(AIFunctionArguments arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        return _keepWholeOutput?.Invoke(arguments) == true;
    }

    public Action<FunctionInvocationContext, object?>? InvocationCompleted { get; }

    public override string Description { get; }

    public override JsonElement JsonSchema { get; }

    public override IReadOnlyDictionary<string, object?> AdditionalProperties { get; }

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

    private static JsonElement Canonicalize(string schemaJson)
    {
        return JsonElement.Parse(JsonValues.ToCanonicalJson(JsonElement.Parse(schemaJson)));
    }
}
