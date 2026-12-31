using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace CodeNinja.Decisions;

public static partial class DecisionLimits
{
    public const int MaxChoiceOptions = 255;
    private const int _MinScoreLevels = 2;
    private const int _MaxScoreLevels = 10;

    // Conservative UTF-8 budgets for Jev's default context windows, not the HTTP body size.
    public const int MaxStateAndQuestionBytes = 32_000;
    public const int MaxRequestContextBytes = 64_000;

    public const int MaxStateDepth = 32;

    public const string TruncationMarker = "…[truncated]";

    [GeneratedRegex(@"\b(how\s+many|count|calculate|compute|sum|total|average)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CountOrComputeGuard();

    public static DecisionRequest Enforce(DecisionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.Questions == null || request.Questions.Count == 0)
        {
            throw new DecisionRequestException("A decision request needs at least one question.");
        }

        var ids = new HashSet<string>(StringComparer.Ordinal);
        var longestQuestionBytes = 0;
        // Two braces and one comma between each pair of question members.
        var allQuestionBytes = 2L + request.Questions.Count - 1;
        foreach (var question in request.Questions)
        {
            Validate(question, ids);
            var bytes = QuestionBytes(question);
            longestQuestionBytes = Math.Max(longestQuestionBytes, bytes);
            allQuestionBytes += bytes;
        }

        var remaining = Math.Min(MaxStateAndQuestionBytes - longestQuestionBytes, MaxRequestContextBytes - allQuestionBytes);
        if (remaining < 0)
        {
            throw new DecisionRequestException("Decision questions exceed the available context.");
        }

        var stateBudget = (int)remaining;

        if (request.State.Value is JsonObject obj)
        {
            var fitsDepth = !ExceedsMaxStateDepth(obj);
            if (fitsDepth && DecisionJson.Utf8ByteCount(obj) <= stateBudget)
            {
                return request;
            }

            var text = DecisionJson.SerializeObject(obj);
            return request with { State = Truncate(text, stateBudget) };
        }

        var state = request.State.Value as string ?? string.Empty;
        var truncated = Truncate(state, stateBudget);

        return ReferenceEquals(truncated, state) && request.State.Value is string ? request : request with { State = truncated };
    }

    private static void Validate(DecisionQuestion question, HashSet<string> ids)
    {
        if (question == null)
        {
            throw new DecisionRequestException("A decision question is null.");
        }

        if (string.IsNullOrEmpty(question.Id))
        {
            throw new DecisionRequestException("A decision question id is empty.");
        }

        if (!ids.Add(question.Id))
        {
            throw new DecisionRequestException($"Duplicate decision question id '{question.Id}'.");
        }

        if (question.Instructions == null)
        {
            throw new DecisionRequestException($"Decision question '{question.Id}' has no instructions.");
        }

        if (CountOrComputeGuard().IsMatch(question.Instructions))
        {
            throw new DecisionRequestException(
                $"Decision question '{question.Id}' asks the engine to count or compute, which it does unreliably.");
        }

        ValidateAnswerRange(question);
    }

    private static void ValidateAnswerRange(DecisionQuestion question)
    {
        switch (question)
        {
            case ChoiceQuestion choice:
                var options = choice.Options?.Count ?? 0;

                if (options < 1 || options > MaxChoiceOptions)
                {
                    throw new DecisionRequestException(
                        $"Decision choice '{question.Id}' has {options} options; expected 1–{MaxChoiceOptions}.");
                }

                break;
            case ScoreQuestion score:
                var levels = score.Levels?.Count ?? 0;

                if (levels < _MinScoreLevels || levels > _MaxScoreLevels)
                {
                    throw new DecisionRequestException(
                        $"Decision score '{question.Id}' has {levels} levels; expected {_MinScoreLevels}–{_MaxScoreLevels}.");
                }

                break;
        }
    }

    public static int QuestionBytes(DecisionQuestion question)
    {
        return DecisionJson.QuestionMemberBytes(question);
    }

    internal static DecisionState ApplyStateDepthBoundary(DecisionState state)
    {
        if (state.Value is JsonObject obj && ExceedsMaxStateDepth(obj))
        {
            return new DecisionState(DecisionJson.SerializeObject(obj));
        }

        return state;
    }

    internal static bool ExceedsMaxStateDepth(JsonObject obj)
    {
        return ExceedsDepth(obj, 0, MaxStateDepth);
    }

    private static bool ExceedsDepth(JsonNode? node, int currentDepth, int maxDepth)
    {
        switch (node)
        {
            case JsonObject obj:
            {
                var next = currentDepth + 1;
                if (next > maxDepth)
                {
                    return true;
                }

                foreach (var (_, value) in obj)
                {
                    if (ExceedsDepth(value, next, maxDepth))
                    {
                        return true;
                    }
                }

                return false;
            }
            case JsonArray arr:
            {
                var next = currentDepth + 1;
                if (next > maxDepth)
                {
                    return true;
                }

                foreach (var item in arr)
                {
                    if (ExceedsDepth(item, next, maxDepth))
                    {
                        return true;
                    }
                }

                return false;
            }
            case JsonValue jv when jv.GetValueKind() is JsonValueKind.Object or JsonValueKind.Array && jv.TryGetValue<JsonElement>(out var element):
                return ExceedsElementDepth(element, currentDepth, maxDepth);
            default:
                return false;
        }
    }

    private static bool ExceedsElementDepth(JsonElement element, int currentDepth, int maxDepth)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var next = currentDepth + 1;
                if (next > maxDepth)
                {
                    return true;
                }

                foreach (var property in element.EnumerateObject())
                {
                    if (ExceedsElementDepth(property.Value, next, maxDepth))
                    {
                        return true;
                    }
                }

                return false;
            }
            case JsonValueKind.Array:
            {
                var next = currentDepth + 1;
                if (next > maxDepth)
                {
                    return true;
                }

                foreach (var item in element.EnumerateArray())
                {
                    if (ExceedsElementDepth(item, next, maxDepth))
                    {
                        return true;
                    }
                }

                return false;
            }
            default:
                return false;
        }
    }

    private static string Truncate(string state, int budget)
    {
        if (Encoding.UTF8.GetByteCount(state) <= budget)
        {
            return state;
        }

        var markerBytes = Encoding.UTF8.GetByteCount(TruncationMarker);
        if (budget < markerBytes)
        {
            throw new DecisionRequestException("Decision questions leave too little context to truncate the state.");
        }

        return string.Concat(DecisionText.CutUtf8(state, budget - markerBytes), TruncationMarker);
    }
}