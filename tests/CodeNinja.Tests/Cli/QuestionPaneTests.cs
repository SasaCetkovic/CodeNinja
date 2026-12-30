using CodeNinja.Cli;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// The text of a question pane on its own: its golden feed (with and without a default and a record id), its title and
/// stderr line, how a typed line becomes the answer (the story's matrix rows), and the results' and details' wording.
/// </summary>
public sealed class QuestionPaneTests
{
    private static readonly QuestionVerdict WithDefault = QuestionFork.Parse(
        "ASK USER: Which port should the dev server use?\n1. 8080 (the current default in config.json)\n2. 9090\nDEFAULT: 1")!;

    private static readonly QuestionVerdict WithoutDefault = QuestionFork.Parse(
        "ASK USER: Which port should the dev server use?\n1. 8080 (the current default in config.json)\n2. 9090\nDEFAULT: none")!;

    [Fact]
    public void Feed_WithARecordAndADefault_IsTheGoldenText()
    {
        Assert.Equal(
        [
            "Question #3 from agent-1 (inspect repository)",
            "Which port should the dev server use?",
            "  1. 8080 (the current default in config.json)",
            "  2. 9090",
            "Recommended: 1. 8080 (the current default in config.json)",
            "Type an option number or your own answer, then Enter. With no answer within 7 minutes, agent-1 proceeds with the recommended option."
        ], QuestionPane.FeedLines(3, "agent-1", "inspect repository", WithDefault, 7));
    }

    [Fact]
    public void Feed_WithoutADefault_RecommendsNone_AndTheAgentDecidesItself_AndWithoutARecord_HasNoId()
    {
        var lines = QuestionPane.FeedLines(null, "agent-2", "inspect repository", WithoutDefault, 1);

        Assert.Equal("Question from agent-2 (inspect repository)", lines[0]);
        Assert.Equal("Recommended: none", lines[^2]);
        Assert.Equal("Type an option number or your own answer, then Enter. With no answer within 1 minute, agent-2 decides itself.", lines[^1]);
    }

    [Fact]
    public void Feed_ASecondOptionDefault_NamesItsNumber_AndEveryLineIsSafeToShow()
    {
        var verdict = QuestionFork.Parse("ASK USER: Which\u001b[2J port?\nIt matters.\n1. 8080\n2. 9090\nDEFAULT: 2")!;

        var lines = QuestionPane.FeedLines(4, "agent-1", "two\nlines", verdict, 7);

        Assert.Equal("Question #4 from agent-1 (two lines)", lines[0]);
        Assert.Equal(["Which_[2J port?", "It matters.", "  1. 8080", "  2. 9090", "Recommended: 2. 9090"], lines.Skip(1).Take(5));
    }

    [Fact]
    public void Feed_WithFollowUps_SaysMainCanBeAsked_AndOtherwiseIsUnchanged()
    {
        var with = QuestionPane.FeedLines(3, "agent-1", "inspect repository", WithDefault, 7, followUps: true);
        var without = QuestionPane.FeedLines(3, "agent-1", "inspect repository", WithDefault, 7, followUps: false);

        Assert.Equal("Type an option number or your own answer, or ask main about it, then Enter. With no answer within 7 minutes, agent-1 proceeds with the recommended option.",
            with[^1]);
        Assert.Equal("Type an option number or your own answer, then Enter. With no answer within 7 minutes, agent-1 proceeds with the recommended option.",
            without[^1]);
        Assert.Equal(without, QuestionPane.FeedLines(3, "agent-1", "inspect repository", WithDefault, 7));
        Assert.Equal(without.SkipLast(1), with.SkipLast(1));
        Assert.Equal("Type an option number or your own answer, or ask main about it, then Enter. With no answer within 1 minute, agent-2 decides itself.",
            QuestionPane.FeedLines(null, "agent-2", "inspect repository", WithoutDefault, 1, followUps: true)[^1]);
    }

    [Fact]
    public void ReplyFeedLines_NameMain_IndentLaterLines_AndAreSafeToShow()
    {
        // The design notes' golden feed after one follow-up.
        Assert.Equal(["main: 9090 is the port the staging proxy expects;", "  8080 is taken by the local API."],
            QuestionPane.ReplyFeedLines("\n9090 is the port the staging proxy expects;\r\n8080 is taken by the local API.  \n"));
        // A blank line stays empty; a later line keeps its own indent after the two spaces; control and format characters show as _.
        Assert.Equal(["main: one", "", "   two__x"], QuestionPane.ReplyFeedLines("one\n\n two\u001b\u200bx"));
        Assert.Equal(["main: 8080"], QuestionPane.ReplyFeedLines("8080"));
        Assert.Equal("main could not reply; type an option number or your own answer.", QuestionPane.NoReplyLine);
    }

    [Fact]
    public void TitleAndStatusLine_NameTheRecordAndTheAgent()
    {
        Assert.Equal("Question #3: agent-1", QuestionPane.Title(3, "agent-1"));
        Assert.Equal("Question: agent-1", QuestionPane.Title(null, "agent-1"));
        Assert.Equal("Question #3 (agent-1): answer in its pane", QuestionPane.StatusLine(3, "agent-1"));
        Assert.Equal("Question (agent-1): answer in its pane", QuestionPane.StatusLine(null, "agent-1"));
    }

    [Theory]
    [InlineData("1", "8080")]
    [InlineData(" 2 ", "9090")]
    [InlineData("02", "9090")]
    [InlineData("7", "7")]
    [InlineData("0", "0")]
    [InlineData("-1", "-1")]
    [InlineData("1.", "1.")]
    [InlineData("  use 7000 ", "use 7000")]
    [InlineData("", null)]
    [InlineData("   \t", null)]
    public void ATypedLine_IsTheOptionItNumbers_ElseItsTrimmedText_AndABlankLineIsNoAnswer(string line, string? answer)
    {
        Assert.Equal(answer, QuestionPane.Answer(line, ["8080", "9090"]));
    }

    [Theory]
    [InlineData("1", "8080")]
    [InlineData(" 02 ", "9090")]
    [InlineData("3", null)]
    [InlineData("0", null)]
    [InlineData("use 1", null)]
    [InlineData("", null)]
    public void AnOption_IsOnlyALineOfDigitsNamingOne(string line, string? option)
    {
        Assert.Equal(option, QuestionPane.Option(line, ["8080", "9090"]));
    }

    [Fact]
    public void ANumber_WithNoOptions_IsTheAnswerAsTyped()
    {
        Assert.Equal("1", QuestionPane.Answer("1", []));
    }

    [Fact]
    public void Results_StateTheSource_InMinutesOrOneMinute()
    {
        Assert.Equal("The user answered: 8080", QuestionPane.OperatorResult("8080"));
        Assert.Equal("No answer within 7 minutes; proceed with the default: 9090", QuestionPane.TimeoutDefaultResult("9090", 7));
        Assert.Equal("No answer within 1 minute; proceed with the default: 9090", QuestionPane.TimeoutDefaultResult("9090", 1));
        Assert.Equal("No answer within 7 minutes; decide yourself and state the assumption in your final answer.", QuestionPane.TimeoutDecideYourselfResult(7));
        Assert.Equal("No answer within 1 minute; decide yourself and state the assumption in your final answer.", QuestionPane.TimeoutDecideYourselfResult(1));
        Assert.Equal("The user was not asked; proceed with the default: 9090", QuestionPane.KeptDefaultResult("9090"));
    }

    [Fact]
    public void Details_AndTheNote_SayWhyTheUserWasNotAsked()
    {
        Assert.Equal("no answer within 7 minutes", QuestionPane.TimeoutDetail(7));
        Assert.Equal("no answer within 1 minute", QuestionPane.TimeoutDetail(1));
        Assert.Equal("agents.questions.maxPerWindow (3) used up in this window", QuestionPane.BudgetDetail(3));
        Assert.Equal("the question pane did not open", QuestionPane.PaneFailedDetail);
        Assert.Equal("input.escalate kept the default", QuestionPane.EscalateDetail);
        Assert.Equal("the user cannot be asked: this is a one-shot run", QuestionPane.NoPaneDetail(interactive: false));
        Assert.Equal("the user cannot be asked: no question pane is available", QuestionPane.NoPaneDetail(interactive: true));
        Assert.Equal("a sub-agent question needs the user, but this is a one-shot run, so the fork's recommended default stands, or the sub-agent decides itself",
            QuestionPane.NoPaneNote(interactive: false));
        Assert.Equal("a sub-agent question needs the user, but no question pane is available, so the fork's recommended default stands, or the sub-agent decides itself",
            QuestionPane.NoPaneNote(interactive: true));
    }
}
