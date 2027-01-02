using System.Globalization;

namespace CodeNinja.Cli;

internal static class QuestionPane
{
    public static string Title(long? recordId, string agent)
    {
        return Question(recordId) + ": " + agent;
    }

    public static string StatusLine(long? recordId, string agent, bool panel = false)
    {
        var where = panel ? "the CodeNinja panel in Herdr" : "its pane";
        return $"{Question(recordId)} ({agent}): answer in {where}";
    }

    public const string NoReplyLine = "main could not reply; type an option number or your own answer.";

    public const string EscalateDetail = "input.escalate kept the default";

    public static IReadOnlyList<string> FeedLines(long? recordId, string agent, string description, QuestionVerdict verdict, int timeoutMinutes,
        bool followUps = false)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(description);
        ArgumentNullException.ThrowIfNull(verdict);

        List<string> lines = [DisplayText.Safe($"{Question(recordId)} from {agent} ({DisplayText.OneLine(description)})")];
        lines.AddRange(verdict.Text.ReplaceLineEndings("\n").Split('\n').Select(DisplayText.Safe));
        lines.AddRange(verdict.Options.Select((option, index) => DisplayText.Safe(string.Create(CultureInfo.InvariantCulture, $"  {index + 1}. {option}"))));

        var recommended = verdict.Default is { } option
            ? string.Create(CultureInfo.InvariantCulture, $"{DefaultNumber(verdict)}. {option}")
            : "none";
        lines.Add(DisplayText.Safe("Recommended: " + recommended));
        var then = verdict.Default is null ? "decides itself" : "proceeds with the recommended option";
        var how = followUps ? "Type an option number or your own answer, or ask main about it, then Enter." : "Type an option number or your own answer, then Enter.";
        lines.Add($"{how} With no answer within {Minutes(timeoutMinutes)}, {agent} {then}.");

        return lines;
    }

    public static IReadOnlyList<string> ReplyFeedLines(string reply)
    {
        ArgumentNullException.ThrowIfNull(reply);

        var lines = reply.Trim().ReplaceLineEndings("\n").Split('\n');

        var later = lines[1..].Select(line => line.Trim().Length == 0 ? string.Empty : DisplayText.Safe("  " + line.TrimEnd()));

        return [DisplayText.Safe("main: " + lines[0].TrimEnd()), .. later];
    }

    public static string? Answer(string line, IReadOnlyList<string> options)
    {
        ArgumentNullException.ThrowIfNull(line);
        ArgumentNullException.ThrowIfNull(options);
        var trimmed = line.Trim();

        return trimmed.Length == 0 ? null : Option(trimmed, options) ?? trimmed;
    }

    public static string? Option(string line, IReadOnlyList<string> options)
    {
        ArgumentNullException.ThrowIfNull(line);
        ArgumentNullException.ThrowIfNull(options);
        var trimmed = line.Trim();

        return trimmed.Length > 0 && trimmed.All(char.IsAsciiDigit) &&
               int.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out var number) &&
               number >= 1 && number <= options.Count
            ? options[number - 1]
            : null;
    }

    public static string OperatorResult(string answer)
    {
        ArgumentNullException.ThrowIfNull(answer);

        return "The user answered: " + answer;
    }

    public static string KeptDefaultResult(string option)
    {
        ArgumentNullException.ThrowIfNull(option);

        return "The user was not asked; proceed with the default: " + option;
    }

    public static string TimeoutDefaultResult(string option, int timeoutMinutes)
    {
        ArgumentNullException.ThrowIfNull(option);

        return $"No answer within {Minutes(timeoutMinutes)}; proceed with the default: {option}";
    }

    public static string TimeoutDecideYourselfResult(int timeoutMinutes)
    {
        return $"No answer within {Minutes(timeoutMinutes)}; decide yourself and state the assumption in your final answer.";
    }

    public static string TimeoutDetail(int timeoutMinutes)
    {
        return "no answer within " + Minutes(timeoutMinutes);
    }

    public static string BudgetDetail(int maxPerWindow)
    {
        return string.Create(CultureInfo.InvariantCulture, $"agents.questions.maxPerWindow ({maxPerWindow}) used up in this window");
    }

    public const string PaneFailedDetail = "the question pane did not open";

    public static string NoPaneReason(bool interactive)
    {
        return interactive ? "no question pane is available" : "this is a one-shot run";
    }

    public static string NoPaneDetail(bool interactive)
    {
        return "the user cannot be asked: " + NoPaneReason(interactive);
    }

    public static string NoPaneNote(bool interactive)
    {
        return $"a sub-agent question needs the user, but {NoPaneReason(interactive)}, so the fork's recommended default stands, or the sub-agent decides itself";
    }

    public static string Minutes(int minutes)
    {
        return minutes == 1 ? "1 minute" : string.Create(CultureInfo.InvariantCulture, $"{minutes} minutes");
    }

    private static string Question(long? recordId)
    {
        return recordId is { } id ? string.Create(CultureInfo.InvariantCulture, $"Question #{id}") : "Question";
    }

    // The parser stores the default's text, so duplicate options are indistinguishable.
    internal static int DefaultNumber(QuestionVerdict verdict)
    {
        for (var i = 0; i < verdict.Options.Count; i++)
        {
            if (string.Equals(verdict.Options[i], verdict.Default, StringComparison.Ordinal))
            {
                return i + 1;
            }
        }

        return 0;
    }
}
