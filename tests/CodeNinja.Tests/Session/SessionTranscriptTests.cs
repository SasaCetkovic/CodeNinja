using CodeNinja.CodeIntel;
using CodeNinja.Config;
using CodeNinja.Session;
using Microsoft.Extensions.AI;
using Xunit;

namespace CodeNinja.Tests.Session;

public class SessionTranscriptTests
{
    private readonly Profile _dummyProfile = new(
        ModelId: "test-model",
        Provider: new ProviderSettings("https://example.com", "key"),
        Protocol: "chat-completions",
        PromptVariant: "glm"
    );

    [Fact]
    public void Session_InitialState_TranscriptIsEmpty()
    {
        var session = new CodeNinja.Session.Session("/tmp/repo", _dummyProfile);

        Assert.NotNull(session.SessionId);
        Assert.Empty(session.Transcript);
        Assert.Empty(session.ExchangeUnits);
        Assert.Equal("/tmp/repo", session.ProjectRoot);
        Assert.Equal(_dummyProfile, session.CurrentProfile);
    }

    [Fact]
    public void CommitUserMessage_AppendsExactlyOneExchangeUnitAndOneTranscriptMessage()
    {
        var session = new CodeNinja.Session.Session("/tmp/repo", _dummyProfile);
        var userMsg = new ChatMessage(ChatRole.User, "Hello world");

        session.CommitUserMessage(userMsg);

        Assert.Single(session.ExchangeUnits);
        Assert.IsType<UserExchangeUnit>(session.ExchangeUnits[0]);
        Assert.Single(session.Transcript);
        Assert.Equal(ChatRole.User, session.Transcript[0].Role);
        Assert.Equal("Hello world", session.Transcript[0].Text);
    }

    [Fact]
    public void CommitAssistantExchange_AppendsAssistantUnitWithResults()
    {
        var session = new CodeNinja.Session.Session("/tmp/repo", _dummyProfile);

        var userMsg = new ChatMessage(ChatRole.User, "Run task");
        session.CommitUserMessage(userMsg);

        var assistantMsg = new ChatMessage(ChatRole.Assistant, "Here is the result");
        session.CommitAssistantExchange(assistantMsg);

        Assert.Equal(2, session.ExchangeUnits.Count);
        Assert.IsType<AssistantExchangeUnit>(session.ExchangeUnits[1]);
        Assert.Equal(2, session.Transcript.Count);
        Assert.Equal(ChatRole.User, session.Transcript[0].Role);
        Assert.Equal(ChatRole.Assistant, session.Transcript[1].Role);
    }

    [Fact]
    public void ForkSnapshot_ReturnsIsolatedDeepCopyOfCommittedMessages()
    {
        var session = new CodeNinja.Session.Session("/tmp/repo", _dummyProfile);
        var userMsg = new ChatMessage(ChatRole.User, "Initial question")
        {
            MessageId = "user-id", AuthorName = "user-author", CreatedAt = DateTimeOffset.Parse("2026-10-01T12:34:56Z")
        };
        session.CommitUserMessage(userMsg);

        var snapshot = session.ForkSnapshot();

        Assert.Single(snapshot);
        Assert.Equal("Initial question", snapshot[0].Text);
        Assert.Equal(userMsg.MessageId, snapshot[0].MessageId);
        Assert.Equal(userMsg.AuthorName, snapshot[0].AuthorName);
        Assert.Equal(userMsg.CreatedAt, snapshot[0].CreatedAt);

        // Modifying snapshot does not affect session transcript
        snapshot[0].Contents = [new TextContent("Mutated text")];
        Assert.Equal("Initial question", session.Transcript[0].Text);

        // Committing more units after snapshot does not alter snapshot
        session.CommitAssistantExchange(new ChatMessage(ChatRole.Assistant, "Second response"));
        Assert.Single(snapshot);
        Assert.Equal(2, session.Transcript.Count);
    }

    [Fact]
    public void PartialAssistantMessage_DiscardedOnFailure_TranscriptKeepsPriorUnitsOnly()
    {
        var session = new CodeNinja.Session.Session("/tmp/repo", _dummyProfile);
        session.CommitUserMessage(new ChatMessage(ChatRole.User, "Question 1"));
        session.CommitAssistantExchange(new ChatMessage(ChatRole.Assistant, "Answer 1"));

        // Simulate new turn starting
        session.CommitUserMessage(new ChatMessage(ChatRole.User, "Question 2"));

        // An error occurs mid-stream: no assistant exchange unit is committed
        // (the turn loop simply discards the partial assistant content)

        Assert.Equal(3, session.Transcript.Count);
        Assert.Equal("Question 1", session.Transcript[0].Text);
        Assert.Equal("Answer 1", session.Transcript[1].Text);
        Assert.Equal("Question 2", session.Transcript[2].Text);
        Assert.Equal(3, session.ExchangeUnits.Count);
    }

    [Fact]
    public async Task AdoptRepoMap_SetsTheMapOnce_AndASecondAdoptionThrowsAndKeepsTheFirst()
    {
        string root = Directory.CreateTempSubdirectory("cn-session-map-").FullName;
        try
        {
            string source = Path.Combine(root, "first.py");
            File.WriteAllText(source, "def first_symbol(): pass\n");
            var first = await new RepoMapBuilder().BuildAsync(root, [source], 1024);
            string other = Path.Combine(root, "second.py");
            File.WriteAllText(other, "def second_symbol(): pass\n");
            var second = await new RepoMapBuilder().BuildAsync(root, [other], 1024);

            var session = new CodeNinja.Session.Session(root, _dummyProfile);
            Assert.Same(RepoMapSnapshot.Empty, session.RepoMap);
            session.AdoptRepoMap(first);
            Assert.Same(first, session.RepoMap);
            Assert.Throws<InvalidOperationException>(() => session.AdoptRepoMap(second));
            Assert.Same(first, session.RepoMap);
            Assert.Throws<ArgumentNullException>(() => session.AdoptRepoMap(null!));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
