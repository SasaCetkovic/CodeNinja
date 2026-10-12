using CodeNinja.Config;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Session;

/// <summary>A11: transcript and unit reads are immutable snapshots that a commit replaces; reading copies nothing.</summary>
public sealed class SessionSnapshotTests
{
    private static CodeNinja.Session.Session NewSession() =>
        new("/repo", new Profile(ModelId: "m", Provider: new ProviderSettings("https://x.example.com", "k")));

    [Fact]
    public void Snapshot_TakenBeforeACommit_NeverChanges()
    {
        var session = NewSession();
        session.CommitUserMessage(new ChatMessage(ChatRole.User, "one"));
        var before = session.Transcript;
        var unitsBefore = session.ExchangeUnits;

        for (var i = 0; i < 40; i++) session.CommitUserMessage(new ChatMessage(ChatRole.User, "more " + i));

        Assert.Equal(["one"], before.Select(m => m.Text));
        Assert.Single(unitsBefore);
        Assert.Equal(41, session.Transcript.Count);
        Assert.Equal("more 39", session.Transcript[^1].Text);
        Assert.Equal(41, session.ExchangeUnits.Count);
    }

    [Fact]
    public void Reads_WithoutACommit_ReturnTheSameSnapshot_ThatCannotBeChanged()
    {
        var session = NewSession();
        session.CommitAssistantExchange(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c", "Read")]),
            [new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c", "r")])]);

        Assert.Same(session.Transcript, session.Transcript);
        Assert.Equal(2, session.Transcript.Count);
        var list = Assert.IsAssignableFrom<IList<ChatMessage>>(session.Transcript);
        Assert.True(list.IsReadOnly);
        Assert.Throws<NotSupportedException>(() => list[0] = new ChatMessage(ChatRole.User, "x"));
    }

    [Fact]
    public async Task ConcurrentReaders_SeeOnlyWholeCommittedPrefixes()
    {
        var session = NewSession();
        using var stop = new CancellationTokenSource();
        var reader = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                var snapshot = session.Transcript;
                for (var i = 0; i < snapshot.Count; i++) Assert.Equal("m" + i, snapshot[i].Text);
            }
        });

        for (var i = 0; i < 2000; i++) session.CommitUserMessage(new ChatMessage(ChatRole.User, "m" + i));
        stop.Cancel();
        await reader;

        Assert.Equal(2000, session.Transcript.Count);
    }

    [Fact]
    public void UserUnitMessages_AreBuiltOnce_AndEqualityStaysTheMessages()
    {
        var message = new ChatMessage(ChatRole.User, "hi");
        var unit = new CodeNinja.Session.UserExchangeUnit(message);

        Assert.Same(unit.Messages, unit.Messages);
        Assert.Same(message, Assert.Single(unit.Messages));
        Assert.Equal(unit, new CodeNinja.Session.UserExchangeUnit(message));
        Assert.Equal(unit.GetHashCode(), new CodeNinja.Session.UserExchangeUnit(message).GetHashCode());
        Assert.NotEqual(unit, new CodeNinja.Session.UserExchangeUnit(new ChatMessage(ChatRole.User, "hi")));
    }
}
