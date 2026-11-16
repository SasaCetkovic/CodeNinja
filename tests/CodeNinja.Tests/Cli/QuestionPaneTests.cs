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
    }

    [Fact]
    public void Details_AndTheNote_SayWhyTheUserWasNotAsked()
    {
        Assert.Equal("no answer within 7 minutes", QuestionPane.TimeoutDetail(7));
        Assert.Equal("no answer within 1 minute", QuestionPane.TimeoutDetail(1));
        Assert.Equal("agents.questions.maxPerWindow (3) used up in this window", QuestionPane.BudgetDetail(3));
        Assert.Equal("the question pane did not open", QuestionPane.PaneFailedDetail);
        Assert.Equal("the user cannot be asked: this is a one-shot run", QuestionPane.NoPaneDetail(interactive: false));
        Assert.Equal("the user cannot be asked: tmux panes are off", QuestionPane.NoPaneDetail(interactive: true));
        Assert.Equal("a sub-agent question needs the user, but this is a one-shot run, so the fork's recommended default stands, or the sub-agent decides itself",
            QuestionPane.NoPaneNote(interactive: false));
        Assert.Equal("a sub-agent question needs the user, but tmux panes are off, so the fork's recommended default stands, or the sub-agent decides itself",
            QuestionPane.NoPaneNote(interactive: true));
    }
}
