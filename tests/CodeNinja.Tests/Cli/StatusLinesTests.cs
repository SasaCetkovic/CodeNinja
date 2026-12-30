using CodeNinja.Cli;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// The status pane's two lines (<see cref="StatusLines"/>): the clock, every context variant, the separators and a
/// profile name made safe to show.
/// </summary>
public sealed class StatusLinesTests
{
    private static StatusSnapshot Snapshot(ContextFill? context = null, string profile = "gpt-6.1-sol", AgentMode mode = AgentMode.Edit,
        bool working = true, int turns = 12, int agents = 2) =>
        new(profile, "model-id", "high", mode, working, context ?? new ContextFill(43_210, Estimated: false, 128_000), turns, agents);

    [Fact]
    public void Format_IsTwoLines_EachEndingInANewline_WithTheFieldsJoinedByADot()
    {
        string text = StatusLines.Format(Snapshot(), new TimeSpan(0, 24, 18));

        Assert.Equal(
            "Session 00:24:18  ·  Mode edit  ·  Working  ·  Effort high  ·  Profile gpt-6.1-sol (model-id)\n" +
            "Context 43,210 / 128,000 tokens (33%)  ·  Turns 12  ·  Agents 2\n",
            text);
    }

    [Fact]
    public void Format_Idle_AskMode_NoTurnsOrAgents()
    {
        var snapshot = Snapshot(new ContextFill(812, Estimated: true, null), "parent", AgentMode.Ask, working: false, 0, 0) with { Model = null, Effort = null };
        string text = StatusLines.Format(snapshot, TimeSpan.Zero);

        Assert.Equal(
            "Session 00:00:00  ·  Mode ask  ·  Idle  ·  Effort provider default  ·  Profile parent\n" +
            "Context ~812 tokens  ·  Turns 0  ·  Agents 0\n",
            text);
    }

    [Theory]
    [InlineData(0, "00:00:00")]
    [InlineData(59, "00:00:59")]
    [InlineData(59 * 60 + 59, "00:59:59")]
    [InlineData(3600, "01:00:00")]
    [InlineData(123 * 3600 + 4 * 60 + 5, "123:04:05")]
    public void Clock_HasAtLeastTwoDigitsOfHours(int seconds, string clock)
    {
        Assert.Equal(clock, StatusLines.Clock(TimeSpan.FromSeconds(seconds)));
    }

    [Fact]
    public void Clock_CountsWholeSeconds_AndANegativeSpanIsZero()
    {
        Assert.Equal("00:59:00", StatusLines.Clock(TimeSpan.FromMinutes(59) + TimeSpan.FromMilliseconds(999)));
        Assert.Equal("00:00:00", StatusLines.Clock(TimeSpan.FromSeconds(-3)));
    }

    [Theory]
    // The percent is floored, as the meter's: 43,210 of 128,000 is 33.76%.
    [InlineData(43_210, false, 128_000, "43,210 / 128,000 tokens (33%)")]
    [InlineData(43_210, true, 128_000, "~43,210 / 128,000 tokens (~33%)")]
    [InlineData(43_210, false, null, "43,210 tokens")]
    [InlineData(43_210, true, null, "~43,210 tokens")]
    [InlineData(1_234_567, false, 1_000_000, "1,234,567 / 1,000,000 tokens (123%)")]
    [InlineData(999, false, 0, "999 tokens")]
    public void Context_FollowsTheMetersSemantics_WithTheCountsInFull(long tokens, bool estimated, int? window, string expected)
    {
        Assert.Equal(expected, StatusLines.Context(new ContextFill(tokens, estimated, window)));
    }

    [Fact]
    public void Format_GitKeepsTwoLines_SanitizesTheBranch_AndFitsTheCountIndependently()
    {
        var snapshot = Snapshot() with { Git = new GitSummary("topic/\u001b[2J\nname\u202e" + new string('x', 100), 0) };
        var text = StatusLines.Format(snapshot, TimeSpan.Zero);
        Assert.Contains("Changes 0 ·  topic/_[2J name_", text);
        Assert.Equal(2, text.Count(c => c == '\n'));
        Assert.Contains("Changes 0", TmuxStatusCommand.Frame(text, 80, 2));
    }

    [Theory]
    [InlineData("topic/feature")]
    [InlineData("detached@1234567")]
    public void GitFrame_FitsBothFieldsWithALongProfileAndEstimatedContext(string branch)
    {
        var snapshot = Snapshot(new ContextFill(123_456, Estimated: true, 200_000), "Deepseek 4.1 Flash (Fireworks)") with { Git = new GitSummary(branch, 12) };
        var frame = TmuxStatusCommand.Frame(StatusLines.Format(snapshot, TimeSpan.Zero), 80, 2);
        Assert.Contains("edit · Working · Turns 12 · Agents 2 · Effort high · Deepseek", frame);
        Assert.Contains("Context ~123,456 / 200,000 tokens (~61%) · Changes 12 ·  " + branch, frame);
    }

    [Fact]
    public void Format_MakesTheProfileModelAndEffortSafeToShow()
    {
        var snapshot = Snapshot(profile: "evil\u001b[2J\nname\u200B") with { Model = "test\nmodel", Effort = "h\u001bigh" };
        string text = StatusLines.Format(snapshot, TimeSpan.Zero);

        Assert.Contains("Effort h_igh  ·  Profile evil_[2J name_ (test model)", text);
        Assert.Equal(2, text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.DoesNotContain('\u001b', text);
    }
}
