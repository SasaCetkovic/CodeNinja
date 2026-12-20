using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace CodeNinja.Decisions;

/// <summary>
///     Deterministic request limits, enforced before anything is sent.
/// </summary>
public static partial class DecisionLimits
{
    public const int MaxChoiceOptions = 255;
    private const int _MinScoreLevels = 2;
    private const int _MaxScoreLevels = 10;

    /// <summary>
    ///     Budget for the state plus the longest serialized question, in UTF-8 bytes. Bytes are a conservative upper bound
    ///     for tokens, so this keeps well inside Jev's 32k-token limit. This hard request limit deliberately counts bytes, a
    ///     stricter bound than <c>TokenEstimator</c>.
    /// </summary>
    public const int MaxStateAndQuestionBytes = 32_000;

    /// <summary>Deepest structured state object sent as an object; a deeper one goes as text.</summary>
    public const int MaxStateDepth = 32;

    /// <summary>The end of a state cut to the byte budget.</summary>
    public const string TruncationMarker = "…[truncated]";

    [GeneratedRegex(@"\b(how\s+many|count|calculate|compute|sum|total|average)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CountOrComputeGuard();

    /// <summary>
    ///     Validates <paramref name="request" /> and returns it with its state truncated to the byte budget.
    ///     Throws <see cref="DecisionRequestException" /> when a limit is broken.
    /// </summary>
    public static DecisionRequest Enforce(DecisionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.Questions == null || request.Questions.Count == 0)
        {
            throw new DecisionRequestException("A decision request needs at least one question.");
        }

        var ids = new HashSet<string>(StringComparer.Ordinal);
        var longestQuestionBytes = 0;
        foreach (var question in request.Questions)
        {
            Validate(question, ids);
            longestQuestionBytes = Math.Max(longestQuestionBytes, QuestionBytes(question));
        }

        var stateBudget = MaxStateAndQuestionBytes - longestQuestionBytes;
        var markerBytes = Encoding.UTF8.GetByteCount(TruncationMarker);

        if (stateBudget < markerBytes)
        {
            throw new DecisionRequestException("A decision question alone exceeds the request byte budget.");
        }

        if (request.State.Value is JsonObject obj)
        {
            var fitsDepth = !ExceedsMaxStateDepth(obj);
            if (fitsDepth && DecisionJson.Utf8ByteCount(obj) <= stateBudget)
            {
                return request;
            }

            var text = DecisionJson.SerializeObject(obj);
            return request with { State = Truncate(text, stateBudget, markerBytes) };
        }

        var state = request.State.Value as string ?? string.Empty;
        var truncated = Truncate(state, stateBudget, markerBytes);

        return ReferenceEquals(truncated, state) && request.State.Value is string ? request : request with { State = truncated };
    }

    /// <summary>
    ///     Checks one question: present, with a non-empty id not in <paramref name="ids" /> (which it is added to),
    ///     instructions that do not ask the engine to count or compute, and a valid option or level count.
    /// </summary>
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

    /// <summary>
    ///     A choice needs 1 to <see cref="MaxChoiceOptions" /> options, and a score <see cref="_MinScoreLevels" /> to
    ///     <see cref="_MaxScoreLevels" /> levels.
    /// </summary>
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

    /// <summary>UTF-8 size of the question's serialized <c>"id":{...}</c> member as sent on the wire.</summary>
    public static int QuestionBytes(DecisionQuestion question)
    {
        return DecisionJson.QuestionMemberBytes(question);
    }

    /// <summary>
    ///     Applies the <see cref="MaxStateDepth" /> structured-state boundary without round-tripping normal objects or
    ///     re-parsing explicit text: a <see cref="JsonObject" /> deeper than <see cref="MaxStateDepth" /> becomes its
    ///     relaxed JSON text, a shallower <see cref="JsonObject" /> stays an object, and an explicit <see cref="string" />
    ///     stays text.
    /// </summary>
    internal static DecisionState ApplyStateDepthBoundary(DecisionState state)
    {
        if (state.Value is JsonObject obj && ExceedsMaxStateDepth(obj))
        {
            return new DecisionState(DecisionJson.SerializeObject(obj));
        }

        return state;
    }

    /// <summary>Whether <paramref name="obj" /> exceeds <see cref="MaxStateDepth" /> container levels (objects/arrays).</summary>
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

    private static string Truncate(string state, int budget, int markerBytes)
    {
        if (Encoding.UTF8.GetByteCount(state) <= budget)
        {
            return state;
        }

        return string.Concat(DecisionText.CutUtf8(state, budget - markerBytes), TruncationMarker);
    }
}