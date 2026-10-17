using System.Text;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;
using CodeNinja.Config;
using CodeNinja.Exceptions;

namespace CodeNinja.Jev;

/// <summary>
///     The fixed, named set of Jev decision points. Adding a point means adding a member here, its name and its settings key.
/// </summary>
public enum JevPoint
{
    SearchRerank,
    SubagentRoute,
    SkillHint,
    HookAskBrake
}

public static class JevPointExtensions
{
    /// <summary>The dotted point name, which is also its settings path under <c>jev.</c>.</summary>
    public static string Name(this JevPoint point)
    {
        return point switch
        {
            JevPoint.SearchRerank => "search.rerank",
            JevPoint.SubagentRoute => "subagent.route",
            JevPoint.SkillHint => "skill.hint",
            JevPoint.HookAskBrake => "hook.askBrake",
            _ => throw new ArgumentOutOfRangeException(nameof(point), point, "Unknown Jev decision point.")
        };
    }

    /// <summary>The configured <c>jev.&lt;point&gt;.threshold</c>, or null when unset.</summary>
    public static double? ConfiguredThreshold(this JevPoint point, JevSettings? settings)
    {
        return point.PointSettings(settings)?.Threshold;
    }

    /// <summary>The configured <c>jev.&lt;point&gt;.enabled</c>, or null when unset (which means enabled).</summary>
    public static bool? ConfiguredEnabled(this JevPoint point, JevSettings? settings)
    {
        return point.PointSettings(settings)?.Enabled;
    }

    /// <summary>The <c>jev.&lt;point&gt;</c> settings object, or null when unset.</summary>
    private static JevDecisionPointSettings? PointSettings(this JevPoint point, JevSettings? settings)
    {
        return point switch
        {
            JevPoint.SearchRerank => settings?.Search?.Rerank,
            JevPoint.SubagentRoute => settings?.Subagent?.Route,
            JevPoint.SkillHint => settings?.Skill?.Hint,
            JevPoint.HookAskBrake => settings?.Hook?.AskBrake,
            _ => throw new ArgumentOutOfRangeException(nameof(point), point, "Unknown Jev decision point.")
        };
    }
}

/// <summary>
///     A point's reading of Jev's answers: the decided value and the confidence compared against the threshold.
///     A noul-only point maps the probability to a confidence itself.
/// </summary>
public sealed record JevInterpretation<TResult>(TResult Value, double Confidence);

/// <summary>
///     One Jev decision point: a deterministic state filter producing one batched request, a threshold
///     (<c>jev.&lt;point&gt;.threshold</c>, default <see cref="DefaultThreshold" />), an interpretation and a typed fallback.
///     Run it through <see cref="JevDecisions.RunAsync{TInput,TResult}" />.
/// </summary>
public abstract class JevDecisionPoint<TInput, TResult>
{
    protected JevDecisionPoint(JevPoint point)
    {
        if (!Enum.IsDefined(point))
        {
            throw new ArgumentOutOfRangeException(nameof(point), point, "Unknown Jev decision point.");
        }

        Point = point;
    }

    public JevPoint Point { get; }

    public string Name => Point.Name();

    /// <summary>Threshold used when <c>jev.&lt;point&gt;.threshold</c> is unset.</summary>
    public virtual double DefaultThreshold => 0.7;

    /// <summary>
    ///     The metadata the <c>jev</c> diagnostics event writes a chosen value with: for a value of the point's own type, its
    ///     component's metadata under <see cref="DiagnosticFields.OptionsWith" />. Null for a BCL value (a string or a
    ///     boolean), which needs none. Abstract, so a new point states which it is.
    /// </summary>
    public abstract JsonTypeInfo<TResult>? ChosenTypeInfo { get; }

    /// <summary>The deterministic state filter: same input, same request.</summary>
    public abstract JevRequest BuildRequest(TInput input);

    /// <summary>The value used whenever Jev is unavailable, fails or is not confident enough.</summary>
    public abstract TResult Fallback(TInput input);

    /// <summary>Maps Jev's answers to a value and confidence; null means fall back.</summary>
    public abstract JevInterpretation<TResult>? Interpret(TInput input, JevResult result);
}

/// <summary>
///     Deterministic request limits, enforced before anything is sent.
/// </summary>
public static partial class JevLimits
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

    private const string _TruncationMarker = "…[truncated]";

    [GeneratedRegex(@"\b(how\s+many|count|calculate|compute|sum|total|average)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CountOrComputeGuard();

    /// <summary>
    ///     Validates <paramref name="request" /> and returns it with its state truncated to the byte budget.
    ///     Throws <see cref="JevInvalidRequestException" /> when a limit is broken.
    /// </summary>
    public static JevRequest Enforce(JevRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.Questions == null || request.Questions.Count == 0)
        {
            throw new JevInvalidRequestException("A Jev request needs at least one question.");
        }

        var ids = new HashSet<string>(StringComparer.Ordinal);
        var longestQuestionBytes = 0;
        foreach (var question in request.Questions)
        {
            Validate(question, ids);
            longestQuestionBytes = Math.Max(longestQuestionBytes, QuestionBytes(question));
        }

        var stateBudget = MaxStateAndQuestionBytes - longestQuestionBytes;
        var markerBytes = Encoding.UTF8.GetByteCount(_TruncationMarker);

        if (stateBudget < markerBytes)
        {
            throw new JevInvalidRequestException("A Jev question alone exceeds the request byte budget.");
        }

        var state = request.State ?? string.Empty;
        var truncated = Truncate(state, stateBudget, markerBytes);

        return ReferenceEquals(truncated, state) && request.State != null ? request : request with { State = truncated };
    }

    /// <summary>
    ///     Checks one question: present, with a non-empty id not in <paramref name="ids" /> (which it is added to),
    ///     instructions that do not ask Jev to count or compute, and a valid option or level count.
    /// </summary>
    private static void Validate(JevQuestion question, HashSet<string> ids)
    {
        if (question == null)
        {
            throw new JevInvalidRequestException("A Jev question is null.");
        }

        if (string.IsNullOrEmpty(question.Id))
        {
            throw new JevInvalidRequestException("A Jev question id is empty.");
        }

        if (!ids.Add(question.Id))
        {
            throw new JevInvalidRequestException($"Duplicate Jev question id '{question.Id}'.");
        }

        if (question.Instructions == null)
        {
            throw new JevInvalidRequestException($"Jev question '{question.Id}' has no instructions.");
        }

        if (CountOrComputeGuard().IsMatch(question.Instructions))
        {
            throw new JevInvalidRequestException(
                $"Jev question '{question.Id}' asks Jev to count or compute, which it does unreliably.");
        }

        ValidateAnswerRange(question);
    }

    /// <summary>
    ///     A choice needs 1 to <see cref="MaxChoiceOptions" /> options, and a score <see cref="_MinScoreLevels" /> to
    ///     <see cref="_MaxScoreLevels" /> levels.
    /// </summary>
    private static void ValidateAnswerRange(JevQuestion question)
    {
        switch (question)
        {
            case ChoiceQuestion choice:
                var options = choice.Options?.Count ?? 0;

                if (options < 1 || options > MaxChoiceOptions)
                {
                    throw new JevInvalidRequestException(
                        $"Jev choice '{question.Id}' has {options} options; expected 1–{MaxChoiceOptions}.");
                }

                break;
            case ScoreQuestion score:
                var levels = score.Levels?.Count ?? 0;

                if (levels < _MinScoreLevels || levels > _MaxScoreLevels)
                {
                    throw new JevInvalidRequestException(
                        $"Jev score '{question.Id}' has {levels} levels; expected {_MinScoreLevels}–{_MaxScoreLevels}.");
                }

                break;
        }
    }

    /// <summary>UTF-8 size of the question's serialized <c>"id":{...}</c> member as sent on the wire.</summary>
    public static int QuestionBytes(JevQuestion question)
    {
        return Encoding.UTF8.GetByteCount(JevWire.QuestionMember(question));
    }

    private static string Truncate(string state, int budget, int markerBytes)
    {
        if (Encoding.UTF8.GetByteCount(state) <= budget)
        {
            return state;
        }

        return string.Concat(JevText.CutUtf8(state, budget - markerBytes), _TruncationMarker);
    }
}
