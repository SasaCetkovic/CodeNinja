using System.Globalization;
using System.Text.Json;
using CodeNinja.Hooks;

namespace CodeNinja.Cli;

internal sealed record GoalVerdict(GoalVerdictKind Kind, string Reason)
{
    public string Wire => Kind switch
    {
        GoalVerdictKind.Met => "met",
        GoalVerdictKind.NotMet => "notMet",
        _ => "impossible"
    };
}

internal static class GoalCheck
{
    public const int MaxConditionLength = 4000;

    private static readonly string[] _clearWords = ["clear", "stop", "off", "reset", "none", "cancel"];

    private static readonly JsonDocumentOptions _verdictOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip
    };

    public static bool IsClearWord(string argument)
    {
        ArgumentNullException.ThrowIfNull(argument);
        var word = argument.Trim();

        return _clearWords.Any(clear => string.Equals(word, clear, StringComparison.OrdinalIgnoreCase));
    }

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

    // A goal may impose a time or turn limit, so the judge needs both elapsed time and the check number.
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

    public static string ContinuationPrompt(string reason)
    {
        ArgumentNullException.ThrowIfNull(reason);

        return string.IsNullOrWhiteSpace(reason)
            ? "The goal is not met yet."
            : "The goal is not met yet: " + HookModels.EscapeContextTags(reason.Trim());
    }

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

    public static string Turns(int count)
    {
        return count == 1 ? "1 turn" : string.Create(CultureInfo.InvariantCulture, $"{count} turns");
    }
}
