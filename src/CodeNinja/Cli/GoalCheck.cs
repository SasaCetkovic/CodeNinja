using System.Globalization;
using System.Text.Json;
using CodeNinja.Hooks;

namespace CodeNinja.Cli;

/// <summary>What a goal check judged: the condition holds, does not hold yet, or cannot be met.</summary>
internal enum GoalVerdictKind
{
    Met,
    NotMet,
    Impossible
}

/// <summary>A goal check's verdict and its reason (empty when the model gave none).</summary>
internal sealed record GoalVerdict(GoalVerdictKind Kind, string Reason)
{
    /// <summary>The verdict as the jsonl <c>goal</c> event names it: <c>met</c>, <c>notMet</c> or <c>impossible</c>.</summary>
    public string Wire => Kind switch
    {
        GoalVerdictKind.Met => "met",
        GoalVerdictKind.NotMet => "notMet",
        _ => "impossible"
    };
}

/// <summary>
///     The text of <c>/goal</c>: the condition limit, the clear words, the <c>goal</c> context block that the directive and
///     every goal continuation carry, the check prompt, the continuation prompt, the verdict parser and the elapsed time
///     format. Pure, so it is tested on its own.
/// </summary>
internal static class GoalCheck
{
    /// <summary>The longest condition, in UTF-16 code units of the trimmed argument.</summary>
    public const int MaxConditionLength = 4000;

    private static readonly string[] _clearWords = ["clear", "stop", "off", "reset", "none", "cancel"];

    private static readonly JsonDocumentOptions _verdictOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip
    };

    /// <summary>Whether <paramref name="argument" />, as the whole argument of <c>/goal</c>, clears the goal (any case).</summary>
    public static bool IsClearWord(string argument)
    {
        ArgumentNullException.ThrowIfNull(argument);
        var word = argument.Trim();

        return _clearWords.Any(clear => string.Equals(word, clear, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    ///     The <c>&lt;cn-context kind="goal"&gt;</c> block: the condition (its context tags escaped), that a separate check
    ///     judges it from the conversation alone after each turn, and the request to show the evidence.
    /// </summary>
    public static string ContextBlock(string condition)
    {
        ArgumentNullException.ThrowIfNull(condition);

        return "<cn-context kind=\"goal\">\n" +
               "The user set this goal for the session:\n" +
               HookModels.EscapeContextTags(condition) + "\n" +
               "After each turn, a separate check judges from this conversation alone whether the goal holds, and the " +
               "session keeps working until it does. Work toward it, and show your evidence in the conversation (the " +
               "commands you ran and their output, the files you checked), since the check sees nothing else.\n" +
               "</cn-context>";
    }

    /// <summary>
    ///     The goal check's user message: the condition, which check of the goal this is (<paramref name="check" />, this
    ///     one included) and how long the goal has run, so a bound in the condition can be judged, and the verdict format.
    ///     It is never persisted.
    /// </summary>
    public static string CheckPrompt(string condition, int check, TimeSpan elapsed)
    {
        ArgumentNullException.ThrowIfNull(condition);

        return "Judge whether this goal condition holds, using only the conversation above. Do not call tools.\n\n" +
               "Condition:\n" +
               condition + "\n\n" +
               string.Create(CultureInfo.InvariantCulture, $"This is check {check} of this goal; it has been running for {FormatElapsed(elapsed)}.\n\n") +
               "Answer with exactly one JSON object and nothing else:\n" +
               "{\"verdict\": \"met\" | \"not_met\" | \"impossible\", \"reason\": \"<one or two sentences>\"}\n" +
               "Use \"met\" only when the conversation shows evidence that the condition holds. Use \"impossible\" only " +
               "when it shows the condition cannot be met. Otherwise use \"not_met\" and say what is still missing.";
    }

    /// <summary>
    ///     The prompt of a goal continuation turn: <c>The goal is not met yet: &lt;reason&gt;</c> with the reason's context
    ///     tags escaped, or <c>The goal is not met yet.</c> when the check gave no reason.
    /// </summary>
    public static string ContinuationPrompt(string reason)
    {
        ArgumentNullException.ThrowIfNull(reason);

        return string.IsNullOrWhiteSpace(reason)
            ? "The goal is not met yet."
            : "The goal is not met yet: " + HookModels.EscapeContextTags(reason.Trim());
    }

    /// <summary>
    ///     The verdict in a check's answer: the JSON object from its first <c>{</c> to its last <c>}</c>, whose
    ///     <c>verdict</c> is <c>met</c>, <c>impossible</c> or one of <c>not_met</c>, <c>not met</c>, <c>not-met</c>,
    ///     <c>notmet</c> (any case), with its <c>reason</c> (trimmed; empty when missing or not a string). Null for anything
    ///     else.
    /// </summary>
    public static GoalVerdict? ParseVerdict(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');

        if (start < 0 || end < start)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(text.AsMemory(start, end - start + 1), _verdictOptions);

            return ReadVerdict(document.RootElement);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            // InvalidOperationException: a string that is not valid UTF-16, such as a lone surrogate escape.
            return null;
        }
    }

    /// <summary>The verdict of the answer's JSON object; null without a known string <c>verdict</c>.</summary>
    private static GoalVerdict? ReadVerdict(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("verdict", out var verdict) || verdict.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        GoalVerdictKind? kind = verdict.GetString()!.Trim().ToLowerInvariant() switch
        {
            "met" => GoalVerdictKind.Met,
            "not_met" or "not met" or "not-met" or "notmet" => GoalVerdictKind.NotMet,
            "impossible" => GoalVerdictKind.Impossible,
            _ => null
        };

        if (kind is not { } known)
        {
            return null;
        }

        var reason = root.TryGetProperty("reason", out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()!.Trim()
            : string.Empty;

        return new GoalVerdict(known, reason);
    }

    /// <summary>Elapsed time as <c>&lt;s&gt;s</c>, <c>&lt;m&gt;m &lt;ss&gt;s</c> or <c>&lt;h&gt;h &lt;mm&gt;m</c>, rounded down.</summary>
    public static string FormatElapsed(TimeSpan elapsed)
    {
        var seconds = Math.Max(0L, (long)elapsed.TotalSeconds);

        return seconds switch
        {
            < 60 => string.Create(CultureInfo.InvariantCulture, $"{seconds}s"),
            < 3600 => string.Create(CultureInfo.InvariantCulture, $"{seconds / 60}m {seconds % 60:00}s"),
            _ => string.Create(CultureInfo.InvariantCulture, $"{seconds / 3600}h {seconds / 60 % 60:00}m")
        };
    }

    /// <summary><c>1 turn</c>, otherwise <c>&lt;n&gt; turns</c>.</summary>
    public static string Turns(int count)
    {
        return count == 1 ? "1 turn" : string.Create(CultureInfo.InvariantCulture, $"{count} turns");
    }
}
