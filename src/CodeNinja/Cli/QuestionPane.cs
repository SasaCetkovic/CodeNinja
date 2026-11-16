using System.Globalization;

namespace CodeNinja.Cli;

/// <summary>
///     The text of a question pane, where the user answers a sub-agent's question the fork of main wanted the user to
///     answer: its title, the stderr line while it is open, its feed (with main's replies to follow-ups), how a typed line
///     becomes the answer, the results the asking child gets and the <c>question</c> diagnostic's details. Pure, so it is
///     tested on its own.
/// </summary>
internal static class QuestionPane
{
    /// <summary>
    ///     The pane's title: <c>Question #&lt;id&gt;: agent-&lt;n&gt;</c>, or <c>Question: agent-&lt;n&gt;</c> when no
    ///     record was stored.
    /// </summary>
    public static string Title(long? recordId, string agent)
    {
        return Question(recordId) + ": " + agent;
    }

    /// <summary>
    ///     The stderr status line while the pane is open: <c>Question #&lt;id&gt; (agent-&lt;n&gt;): answer in its pane</c>,
    ///     or <c>Question (agent-&lt;n&gt;): answer in its pane</c> when no record was stored.
    /// </summary>
    public static string StatusLine(long? recordId, string agent)
    {
        return $"{Question(recordId)} ({agent}): answer in its pane";
    }

    /// <summary>
    ///     The pane's feed line when main could not reply to a follow-up (a failed or empty fork reply).
    /// </summary>
    public const string NoReplyLine = "main could not reply; type an option number or your own answer.";

    /// <summary>The <c>question</c> diagnostic's detail when <c>input.escalate</c> kept the recommended option.</summary>
    public const string EscalateDetail = "input.escalate kept the default";

    /// <summary>
    ///     The pane's feed: <c>Question #&lt;id&gt; from agent-&lt;n&gt; (&lt;description&gt;)</c>, the question line by
    ///     line, each option as <c>  N. text</c>, <c>Recommended: N. text</c> (or <c>none</c>) and how to answer, with
    ///     what happens after <paramref name="timeoutMinutes" /> without an answer; with <paramref name="followUps" />
    ///     (<c>input.reply</c> can ask), how to ask main about it too. Every line is made safe to show.
    /// </summary>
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

    /// <summary>
    ///     The feed lines of main's reply to a follow-up: <c>main: &lt;first line&gt;</c>, each later line indented two
    ///     spaces (a blank one left empty), the reply trimmed and every line made safe to show.
    /// </summary>
    public static IReadOnlyList<string> ReplyFeedLines(string reply)
    {
        ArgumentNullException.ThrowIfNull(reply);

        var lines = reply.Trim().ReplaceLineEndings("\n").Split('\n');

        var later = lines[1..].Select(line => line.Trim().Length == 0 ? string.Empty : DisplayText.Safe("  " + line.TrimEnd()));

        return [DisplayText.Safe("main: " + lines[0].TrimEnd()), .. later];
    }

    /// <summary>
    ///     The answer a line typed in the pane gives: the text of the option a line of only digits names
    ///     (<see cref="Option" />, A8), else the line trimmed; null for a blank line, which answers nothing.
    /// </summary>
    public static string? Answer(string line, IReadOnlyList<string> options)
    {
        ArgumentNullException.ThrowIfNull(line);
        ArgumentNullException.ThrowIfNull(options);
        var trimmed = line.Trim();

        return trimmed.Length == 0 ? null : Option(trimmed, options) ?? trimmed;
    }

    /// <summary>
    ///     The text of the option a typed line of only digits (spaces around it aside) names, 1 to the number of
    ///     <paramref name="options" /> (A8); null for any other line.
    /// </summary>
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

    /// <summary>The result of a question the user answered in its pane: <c>The user answered: &lt;answer&gt;</c>.</summary>
    public static string OperatorResult(string answer)
    {
        ArgumentNullException.ThrowIfNull(answer);

        return "The user answered: " + answer;
    }

    /// <summary>
    ///     The result when <c>input.escalate</c> kept the fork's recommended option instead of asking the user:
    ///     <c>The user was not asked; proceed with the default: &lt;option&gt;</c>.
    /// </summary>
    public static string KeptDefaultResult(string option)
    {
        ArgumentNullException.ThrowIfNull(option);

        return "The user was not asked; proceed with the default: " + option;
    }

    /// <summary>
    ///     The result when the pane got no answer within the timeout and the fork recommended an option:
    ///     <c>No answer within &lt;n&gt; minutes; proceed with the default: &lt;option&gt;</c>.
    /// </summary>
    public static string TimeoutDefaultResult(string option, int timeoutMinutes)
    {
        ArgumentNullException.ThrowIfNull(option);

        return $"No answer within {Minutes(timeoutMinutes)}; proceed with the default: {option}";
    }

    /// <summary>
    ///     The result when the pane got no answer within the timeout and there is no default:
    ///     <c>No answer within &lt;n&gt; minutes; decide yourself and state the assumption in your final answer.</c>
    /// </summary>
    public static string TimeoutDecideYourselfResult(int timeoutMinutes)
    {
        return $"No answer within {Minutes(timeoutMinutes)}; decide yourself and state the assumption in your final answer.";
    }

    /// <summary>The <c>question</c> diagnostic's detail after a timeout: <c>no answer within &lt;n&gt; minutes</c>.</summary>
    public static string TimeoutDetail(int timeoutMinutes)
    {
        return "no answer within " + Minutes(timeoutMinutes);
    }

    /// <summary>
    ///     The <c>question</c> diagnostic's detail when the window's budget is used up:
    ///     <c>agents.questions.maxPerWindow (&lt;max&gt;) used up in this window</c>.
    /// </summary>
    public static string BudgetDetail(int maxPerWindow)
    {
        return string.Create(CultureInfo.InvariantCulture, $"agents.questions.maxPerWindow ({maxPerWindow}) used up in this window");
    }

    /// <summary>The <c>question</c> diagnostic's detail when the pane's split failed.</summary>
    public const string PaneFailedDetail = "the question pane did not open";

    /// <summary>
    ///     Why no pane is possible: <c>this is a one-shot run</c>, or <c>tmux panes are off</c> in the interactive REPL.
    /// </summary>
    public static string NoPaneReason(bool interactive)
    {
        return interactive ? "tmux panes are off" : "this is a one-shot run";
    }

    /// <summary>The <c>question</c> diagnostic's detail when no pane is possible: <c>the user cannot be asked: &lt;reason&gt;</c>.</summary>
    public static string NoPaneDetail(bool interactive)
    {
        return "the user cannot be asked: " + NoPaneReason(interactive);
    }

    /// <summary>The <c>startup-note</c> of the first question that needs the user while no pane is possible.</summary>
    public static string NoPaneNote(bool interactive)
    {
        return $"a sub-agent question needs the user, but {NoPaneReason(interactive)}, so the fork's recommended default stands, or the sub-agent decides itself";
    }

    /// <summary><c>1 minute</c>, or <c>&lt;n&gt; minutes</c>.</summary>
    public static string Minutes(int minutes)
    {
        return minutes == 1 ? "1 minute" : string.Create(CultureInfo.InvariantCulture, $"{minutes} minutes");
    }

    private static string Question(long? recordId)
    {
        return recordId is { } id ? string.Create(CultureInfo.InvariantCulture, $"Question #{id}") : "Question";
    }

    /// <summary>The number of the default option: the first option with its text, as the parser took it from that position.</summary>
    private static int DefaultNumber(QuestionVerdict verdict)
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
