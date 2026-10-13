using CodeNinja.Config;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Session;

/// <summary>A sub-agent's fork of the transcript is a deep copy that neither side's later changes reach.</summary>
public class SessionTranscriptTests
{
    [Fact]
    public void ForkSnapshot_ReturnsIsolatedDeepCopyOfCommittedMessages()
    {
        var session = new CodeNinja.Session.Session("/tmp/repo", new Profile(
            ModelId: "test-model", Provider: new ProviderSettings("https://example.com", "key"), Protocol: "chat-completions"));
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
}
