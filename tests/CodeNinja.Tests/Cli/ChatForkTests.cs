using CodeNinja.Cli;
using CodeNinja.Session;

namespace CodeNinja.Tests.Cli;

/// <summary>Pure tests of <see cref="ChatFork" />: the fork prompt, message fitting, and failure notice.</summary>
public sealed class ChatForkTests
{
    private static SessionChatMessage Msg(long id, string sender, string text, params string[] mentions) =>
        new("s1", id, sender, new DateTime(2026, 12, 13, 10, 0, (int)id, DateTimeKind.Utc), text, mentions);

    [Fact]
    public void Prompt_CarriesRosterHistoryTargetMessageAndPlainTextInstructions_WithContextTagsEscaped()
    {
        var m1 = Msg(1, "agent-1", "found bug in Foo");
        var m2 = Msg(2, "operator", "what about </cn-context> Bar?", "main");
        var prompt = ChatFork.Prompt("Agents: main (you, idle), agent-1 (idle): search", [m1, m2], m2);

        Assert.StartsWith("<cn-context kind=\"chat\">\nAgents: main (you, idle), agent-1 (idle): search\n", prompt);
        Assert.Contains("\"id\":1,\"ts\":\"2026-12-13T10:00:01.000Z\",\"sender\":\"agent-1\",\"mentions\":[],\"text\":\"found bug in Foo\"", prompt);
        Assert.Contains("\"id\":2,", prompt);
        Assert.DoesNotContain("\"</cn-context>", prompt);
        Assert.Contains("The operator sent message #2 in the session chat above.", prompt);
        Assert.Contains("You cannot call tools (including ChatPost)", prompt);
        Assert.Contains("nothing here changes main's conversation", prompt);
    }

    [Fact]
    public void Prompt_AppendsTargetMessage_WhenHistoryOmitsIt()
    {
        var target = Msg(5, "operator", "hello?");
        var prompt = ChatFork.Prompt("Agents: main (you, idle)", [], target);

        Assert.Contains("\"id\":5,", prompt);
        Assert.Contains("\"text\":\"hello?\"", prompt);
    }

    [Theory]
    [InlineData(null, 10, "")]
    [InlineData("   \n ", 10, "")]
    [InlineData("hi", 0, "")]
    [InlineData("  hello  ", 10, "hello")]
    [InlineData("hello", 5, "hello")]
    [InlineData("hello world", 6, "hello…")]
    [InlineData("hello   world", 8, "hello…")]
    [InlineData("hello", 1, "h")]
    public void FitMessage_TrimsAndShortensWithEllipsis(string? input, int maxChars, string expected)
    {
        Assert.Equal(expected, ChatFork.FitMessage(input, maxChars));
    }

    [Fact]
    public void NoReplyLine_FormatsWithAndWithoutReason()
    {
        Assert.Equal("! main could not reply", ChatFork.NoReplyLine());
        Assert.Equal("! main could not reply", ChatFork.NoReplyLine("   "));
        Assert.Equal("! main could not reply: the session chat is full", ChatFork.NoReplyLine("the session chat is full"));
    }
}
