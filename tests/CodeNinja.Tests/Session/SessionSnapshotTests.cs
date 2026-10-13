using CodeNinja.Config;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Session;

/// <summary>A11: transcript reads are immutable snapshots that a commit replaces, so a concurrent reader never sees a torn list.</summary>
public sealed class SessionSnapshotTests
{
    [Fact]
    public async Task ConcurrentReaders_SeeOnlyWholeCommittedPrefixes()
    {
        var session = new CodeNinja.Session.Session("/repo",
            new Profile(ModelId: "m", Provider: new ProviderSettings("https://x.example.com", "k")));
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
}
