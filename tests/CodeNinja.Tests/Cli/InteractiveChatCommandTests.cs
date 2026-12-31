using CodeNinja.Cli;
using CodeNinja.Session;

namespace CodeNinja.Tests.Cli;

public sealed class InteractiveChatCommandTests : IDisposable
{
    private readonly ChatRoom _room;

    public InteractiveChatCommandTests()
    {
        var folder = Directory.CreateTempSubdirectory("cn-interactive-chat-").FullName;
        var chat = new SessionChat(folder, "root", new SessionChatLimits(100, 50, 10));
        chat.AddMember("agent-1", "interactive child");
        chat.AddMember("agent-2", "another child");
        _room = new ChatRoom(chat, maxWakeRuns: 0, CancellationToken.None);
    }

    public void Dispose()
    {
        _room.Chat.Dispose();
        Directory.Delete(_room.Chat.Folder, recursive: true);
    }

    private string Run(string arguments, string agent = "agent-1") =>
        InteractiveChatCommand.Run(_room, agent, "codeninja-chat " + arguments);

    [Theory]
    [InlineData("--resolves 1")]
    [InlineData("--resolves=1")]
    public void AChildCanResolveItsOwnRequestButNotAnotherChilds(string resolves)
    {
        Assert.StartsWith("posted", Run("post --mention @agent-2 --request -- 'please check this'"));
        var request = Assert.Single(_room.Chat.OpenRequests());
        Assert.Equal(("agent-1", "please check this"), (request.Sender, request.Text));
        Assert.Contains("main", request.Mentions);
        Assert.Contains("agent-2", request.Mentions);

        Assert.StartsWith("error:", Run($"post {resolves} done", "agent-2"));
        Assert.Single(_room.Chat.OpenRequests());
        Assert.StartsWith("posted", Run($"post {resolves} --mention=main 'no longer needed'"));
        var resolution = _room.Chat.Messages[^1];
        Assert.Equal(1L, resolution.Resolves);
        Assert.Equal(("agent-1", "no longer needed"), (resolution.Sender, resolution.Text));
        Assert.Empty(_room.Chat.OpenRequests());
    }

    [Fact]
    public void RequestsOnlyFiltersAndPagesWithoutConsumingUnreadMessages()
    {
        Run("post --request first");
        Run("post ordinary");
        Run("post --request second");
        Run("post --request third");

        var page = Run("read --after 1 --requests-only --limit 1", "agent-2");
        Assert.Contains("\"text\":\"second\"", page);
        Assert.DoesNotContain("\"text\":\"first\"", page);
        Assert.DoesNotContain("\"text\":\"ordinary\"", page);
        Assert.DoesNotContain("\"text\":\"third\"", page);
        Assert.Equal(4, _room.Chat.TakeUnread("agent-2")!.Messages.Count);
    }

    [Fact]
    public void ClaimsOnlyPagesIgnoreAfterAndLeaveMessagesUnread()
    {
        Run("claim b.cs");
        Run("claim a.cs");
        Run("post --request review");

        var first = Run("read --claims-offset 0 --limit 1", "agent-2");
        Assert.Contains("\"a.cs\":\"agent-1\"", first);
        Assert.DoesNotContain("b.cs", first);
        Assert.DoesNotContain("review", first);
        Assert.DoesNotContain("Agents:", first);
        var second = Run("read --after 42 --limit 1 --claims-offset 1", "agent-2");
        Assert.Contains("\"b.cs\":\"agent-1\"", second);
        Assert.DoesNotContain("a.cs", second);
        Assert.Equal("review", Assert.Single(_room.Chat.TakeUnread("agent-2")!.Messages).Text);
    }

    [Fact]
    public void ClaimsOffsetTakesANonnegativeIntAndTheUsualReadLimit()
    {
        Assert.Equal(new InteractiveChatRead(0, 50, ClaimsOffset: 0), InteractiveChatCommand.Parse("codeninja-chat read --claims-offset 0"));
        Assert.Equal(new InteractiveChatRead(0, 200, ClaimsOffset: int.MaxValue),
            InteractiveChatCommand.Parse("codeninja-chat read --limit 999 --claims-offset 2147483647"));
    }

    [Fact]
    public void AfterTheSeparatorOptionNamesAreJustMessageText()
    {
        Run("post -- --request --resolves 1 --integration passed");
        var message = Assert.Single(_room.Chat.Messages);
        Assert.Equal("--request --resolves 1 --integration passed", message.Text);
        Assert.False(message.Request);
        Assert.Null(message.Resolves);
        Assert.DoesNotContain(SessionFiles.Lines(_room.Chat.FilePath), line => line.GetProperty("t").GetString() == "integration");
    }

    [Fact]
    public void ClaimsUseTheBoundAgentAndRespectQuotedPathsAndOwnership()
    {
        Assert.StartsWith("claimed", Run("claim 'src/a b.cs'"));
        Assert.Contains("\"src/a b.cs\":\"agent-1\"", Run("read", "agent-2"));
        Assert.StartsWith("error:", Run("release 'src/a b.cs'", "agent-2"));
        Assert.StartsWith("transferred", Run("transfer 'src/a b.cs' @agent-2"));
        Assert.StartsWith("error:", Run("release 'src/a b.cs'"));
        Assert.StartsWith("released", Run("release 'src/a b.cs'", "agent-2"));
        Assert.Empty(_room.Claims.Summary());
        Assert.Empty(_room.Chat.Messages);
    }

    [Fact]
    public void RelayIssuesUseTheSameProjectionAndBoundIdentity()
    {
        Assert.Contains("Stored issue #1 open", Run("post --issue open -- 'first finding'"));
        Assert.Contains("Stored issue #2 open", Run("post --issue open -- 'second finding'"));
        var firstPage = Run("read --issues open --limit 1", "agent-2");
        Assert.Contains("first finding", firstPage);
        Assert.Contains("codeninja-chat read --issues open --after 1", firstPage);
        Assert.DoesNotContain("second finding", firstPage);
        Assert.Contains("second finding", Run("read --after 1 --issues open", "agent-2"));
        Assert.Contains("no issue #9223372036854775807", Run("read --issue-id 9223372036854775807"));
        Assert.Contains("Stored issue #1 assign", Run("post --issue assign --issue-id 1 --assignee self -- 'taking this'", "agent-2"));
        Assert.Contains("current assignee", Run("post --issue ready --issue-id 1 -- 'not my assignment'"));
        Assert.Contains("Stored issue #1 ready", Run("post --issue ready --issue-id 1 -- 'fixed; builds not run'", "agent-2"));
        Assert.Contains("only main", Run("post --issue close --issue-id 1 -- 'must not close'", "agent-2"));
        Assert.Contains("cannot act as main", Run("post --issue close --issue-id 1 -- 'must not close'", "main"));
        var row = Assert.Single(Run("read --issue-id 1", "agent-2").Split('\n'));
        Assert.Contains("\"assignee\":\"agent-2\"", row);
        Assert.Contains("\"status\":\"ready\"", row);
        Assert.Contains("fixed; builds not run", row);
        Assert.Equal([1L, 2L], _room.Chat.TakeUnread("agent-2")!.Messages.Select(message => message.Id));
        Assert.Equal(4, _room.Chat.LastId);
    }

    [Theory]
    [InlineData("post --issue open -- 'the `parser` drops data'", "backticks")]
    [InlineData("post 'the $(command) output'", "$(")]
    [InlineData("claim '$(whoami)'", "$(")]
    [InlineData("release `whoami`", "backticks")]
    public void SubstitutionSyntaxIsInterceptedAndReceivesAnActionableError(string arguments, string sequence)
    {
        var command = "codeninja-chat " + arguments;
        Assert.True(InteractiveChatCommand.IsChatCommand(command));
        Assert.Null(InteractiveChatCommand.Parse(command));
        var error = InteractiveChatCommand.Run(_room, "agent-1", command, out var operation);
        Assert.Equal("malformed", operation);
        Assert.StartsWith("error:", error);
        Assert.Contains(sequence, error);
        Assert.Contains("Use plain text", error);
        Assert.Empty(_room.Chat.Messages);
        Assert.Empty(_room.Claims.Summary());
    }

    [Theory]
    [InlineData("post --request")]
    [InlineData("post --request --request hi")]
    [InlineData("post --request --resolves 1 hi")]
    [InlineData("post --resolves 1 --request hi")]
    [InlineData("post --resolves 1 --resolves 2 hi")]
    [InlineData("post --resolves 1")]
    [InlineData("post --resolves -1 hi")]
    [InlineData("post --resolves 0 hi")]
    [InlineData("post --resolves abc hi")]
    [InlineData("post --resolves 9223372036854775808 hi")]
    [InlineData("post --resolves=1")]
    [InlineData("post --resolves= hi")]
    [InlineData("post --resolves=-1 hi")]
    [InlineData("post --resolves=0 hi")]
    [InlineData("post --resolves=abc hi")]
    [InlineData("post --resolves=9223372036854775808 hi")]
    [InlineData("post --resolves=1 --resolves 2 hi")]
    [InlineData("post --request --resolves=1 hi")]
    [InlineData("post --integration passed checks")]
    [InlineData("post --integration=passed checks")]
    [InlineData("post --sender main --request hi")]
    [InlineData("read --requests-only true")]
    [InlineData("read --requests-only --requests-only")]
    [InlineData("read --claims-offset")]
    [InlineData("read --claims-offset -1")]
    [InlineData("read --claims-offset 2147483648")]
    [InlineData("read --claims-offset 1.5")]
    [InlineData("read --claims-offset 0 --claims-offset 1")]
    [InlineData("read --claims-offset 0 --requests-only")]
    [InlineData("read --requests-only --claims-offset 0")]
    [InlineData("claim")]
    [InlineData("claim a.cs main")]
    [InlineData("release a.cs main")]
    [InlineData("transfer a.cs")]
    [InlineData("transfer a.cs main agent-2")]
    [InlineData("post --issue open --request finding")]
    [InlineData("post --resolves=1 --issue open finding")]
    [InlineData("post --issue open --issue-id 1 finding")]
    [InlineData("post --issue open --assignee self finding")]
    [InlineData("post --issue assign --issue-id 1 finding")]
    [InlineData("post --issue assign --issue-id 0 --assignee self finding")]
    [InlineData("post --issue ready --issue-id 9223372036854775808 finding")]
    [InlineData("post --issue-id 1 found")]
    [InlineData("read --issues unknown")]
    [InlineData("read --issues open --issues all")]
    [InlineData("read --issues open --claims-offset 0")]
    [InlineData("read --issues all --requests-only")]
    [InlineData("read --issues open --after -1")]
    [InlineData("read --issues open --limit 201")]
    [InlineData("read --issue-id 1 --after 0")]
    [InlineData("read --issue-id 1 --limit 50")]
    [InlineData("read --issue-id 1 --issues open")]
    [InlineData("read --issue-id 1.0")]
    [InlineData("read --issue-id 9223372036854775808")]
    [InlineData("transfer a.cs main; echo x")]
    public void InvalidCommandsHaveNoEffect(string arguments)
    {
        Assert.True(InteractiveChatCommand.IsChatCommand("codeninja-chat " + arguments));
        Assert.Equal(InteractiveChatCommand.Usage, Run(arguments));
        Assert.Empty(_room.Chat.Messages);
        Assert.Empty(_room.Claims.Summary());
    }
}
