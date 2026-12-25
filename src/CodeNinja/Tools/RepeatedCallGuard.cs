using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tools;

/// <summary>
///     FICC runs a message's calls concurrently. Count the whole batch in model order using the original
///     arguments so scheduling and hook rewrites don't affect loop detection.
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

    public void Reset()
    {
        lock (_lock)
        {
            _lastName = null;
            _lastArguments = null;
            _run = 0;
        }
    }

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
        // Unserializable values can have identical text without being equal. Don't count them as repeats.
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

    private static string? CanonicalJson(IDictionary<string, object?>? arguments)
    {
        try
        {
            return JsonValues.ToCanonicalJson(MeaiJson.ArgumentsToElement(arguments));
        }
        catch
        {
            return null;
        }
    }

    internal sealed record Decision(bool Stopped, int Count, int Limit, string? Profile);
}