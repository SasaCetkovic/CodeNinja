using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodeNinja.Utilities;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tools;

/// <summary>
///     Counts a model's identical consecutive calls for one <see cref="ToolInvoker" /> and decides which ones the profile's
///     <c>loopLimit</c> stops. Two calls are identical when the tool name matches (ordinal) and the model's arguments
///     (<see cref="FunctionCallContent.Arguments" />, before any <c>updatedInput</c>) are equal as canonical JSON, with object
///     keys sorted at every depth. Calls are counted in model call order: FICC runs one message's calls concurrently, so a
///     message's whole batch is decided, in index order, when its first call arrives. Every non-informational call of the
///     batch counts, so any different call resets the run, while a stopped call continues it. A call not found in its batch
///     is decided when it arrives.
/// </summary>
internal sealed class RepeatedCallGuard
{
    private static readonly Decision _runs = new(Stopped: false, 0, 0, null);
    private readonly ConditionalWeakTable<FunctionCallContent, Decision> _decisions = new();

    private readonly Lock _lock = new();
    private string? _lastArguments;
    private string? _lastName;
    private int? _limit;
    private string? _profileName;
    private int _run;

    /// <summary>The limit in force; null means no call is stopped.</summary>
    public int? Limit
    {
        get
        {
            lock (_lock)
            {
                return _limit;
            }
        }
    }

    /// <summary>
    ///     The result a stopped call returns, the same every time.
    /// </summary>
    public static string BlockText(int limit)
    {
        return $"tool call blocked: this exact call (same tool, same arguments) already ran {limit.ToString(CultureInfo.InvariantCulture)} times in a row with no change, so it was not run again. Try a different approach.";
    }

    public void SetLimit(int? limit, string? profileName)
    {
        lock (_lock)
        {
            _limit = limit;
            _profileName = profileName;
        }
    }

    /// <summary>
    ///     Forgets the current run, so the next call starts a new one.
    /// </summary>
    public void Reset()
    {
        lock (_lock)
        {
            _lastName = null;
            _lastArguments = null;
            _run = 0;
        }
    }

    /// <summary>
    ///     The decision for the context's call; the first call of a batch to ask decides the whole batch.
    /// </summary>
    public Decision Decide(FunctionInvocationContext context)
    {
        var call = context.CallContent;
        lock (_lock)
        {
            if (call != null && _decisions.TryGetValue(call, out var known))
            {
                return known;
            }

            var batch = WriteSequencer.CurrentBatch(context.Messages);
            var index = WriteSequencer.IndexOf(batch, call, context.FunctionCallIndex);
            if (index < 0)
            {
                var alone = Count(call?.Name ?? context.Function.Name, call?.Arguments ?? context.Arguments);
                if (call != null)
                {
                    _decisions.AddOrUpdate(call, alone);
                }

                return alone;
            }

            Decision? mine = null;
            for (var i = 0; i < batch.Count; i++)
            {
                if (!_decisions.TryGetValue(batch[i], out var decision))
                {
                    decision = Count(batch[i].Name, batch[i].Arguments);
                    _decisions.AddOrUpdate(batch[i], decision);
                }

                if (i == index)
                {
                    mine = decision;
                }
            }

            return mine!;
        }
    }

    private Decision Count(string name, IDictionary<string, object?>? arguments)
    {
        // Arguments that cannot be made canonical never match, so they start a new run.
        var canonical = CanonicalJson(arguments) ?? Guid.NewGuid().ToString();
        if (_run > 0 && string.Equals(name, _lastName, StringComparison.Ordinal) &&
            string.Equals(canonical, _lastArguments, StringComparison.Ordinal))
        {
            _run++;
        }
        else
        {
            _lastName = name;
            _lastArguments = canonical;
            _run = 1;
        }

        return _limit is int limit && _run > limit ? new Decision(Stopped: true, _run, limit, _profileName) : _runs;
    }

    /// <summary>
    ///     The arguments as JSON with every object's keys sorted (ordinal) at every depth and no whitespace; null when they
    ///     cannot be serialized, a value with no JSON form included: two such values with the same text are not the same
    ///     arguments.
    /// </summary>
    private static string? CanonicalJson(IDictionary<string, object?>? arguments)
    {
        try
        {
            var node = JsonFreeForm.ToNode(arguments ?? new Dictionary<string, object?>(), AIJsonUtilities.DefaultOptions);

            return Sorted(node)?.ToJsonString() ?? "null";
        }
        catch
        {
            return null;
        }
    }

    private static JsonNode? Sorted(JsonNode? node)
    {
        return node switch
        {
            JsonObject obj => new JsonObject(obj
                .OrderBy(property => property.Key, StringComparer.Ordinal)
                .Select(property => KeyValuePair.Create(property.Key, Sorted(property.Value)))),
            JsonArray array => new JsonArray(array.Select(Sorted).ToArray()),
            _ => node?.DeepClone()
        };
    }

    /// <summary>A call's decision: stopped when its run (<c>Count</c>, this call included) is over <c>Limit</c>.</summary>
    internal sealed record Decision(bool Stopped, int Count, int Limit, string? Profile);
}