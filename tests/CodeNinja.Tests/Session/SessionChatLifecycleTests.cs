using CodeNinja.Session;

namespace CodeNinja.Tests.Session;

public sealed class SessionChatLifecycleTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-lifecycle-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void Lifecycle_SilentHandoffSavesOnlyKnownIdentitiesInNumericOrder()
    {
        var limits = new SessionChatLimits(10, 1, 1);
        using var source = new SessionChat(_root, "root", limits);
        foreach (var number in new[] { 10, 4, 2 })
        {
            var spawn = new AgentSpawn($"agent-{number}", $"root.{number}", $"call-{number}", "task", "profile", "fresh", null, null);
            Assert.True(source.TryRecordAgentStart(spawn, null, out var error), error);
            Assert.True(source.TryRecordAgentCompletion(spawn, "completed", out error), error);
        }

        using (var next = SessionChat.ContinueFrom(source, "next", limits))
        {
            next.Save();
            var header = Assert.Single(SessionFiles.Lines(next.FilePath));
            Assert.Equal("header", header.GetProperty("t").GetString());
            Assert.Equal(["agent-2", "agent-4", "agent-10"], header.GetProperty("inheritedAgents").EnumerateArray().Select(id => id.GetString()));
        }

        using var resumed = SessionChat.Open(_root, "next", limits, out var skipped);
        Assert.Equal(0, skipped);
        Assert.Equal(10, resumed.HighestAgentNumber);
        Assert.True(resumed.HasLifecycleAgent("agent-2"));
        Assert.True(resumed.HasLifecycleAgent("agent-4"));
        Assert.True(resumed.HasLifecycleAgent("agent-10"));
        Assert.False(resumed.HasLifecycleAgent("agent-3"));
        Assert.Equal("main", Assert.Single(resumed.Members).Id);
        Assert.Empty(resumed.Messages);
    }

    [Fact]
    public void Lifecycle_ReservesActualIdentitiesButDoesNotPostJoinDeliverOrConsumeCapacity()
    {
        var limits = new SessionChatLimits(10, 1, 1);
        var spawn = new AgentSpawn("agent-7", "root.7", "call", "description\nwith two lines", "profile", "fresh", null, null);
        using (var chat = new SessionChat(_root, "root", limits))
        {
            var added = new List<long>();
            chat.MessageAdded += m => added.Add(m.Id);
            Assert.False(chat.HasLifecycleAgent("agent-7"));
            Assert.False(File.Exists(chat.FilePath));
            Assert.True(chat.TryRecordAgentStart(spawn, null, out var error), error);
            Assert.Empty(chat.Messages);
            Assert.Null(chat.TakeUnread("main"));
            Assert.False(chat.IsMember("agent-7"));
            Assert.Equal(7, chat.HighestAgentNumber);
            Assert.Equal(1, chat.Post("main", "note", null).Message!.Id);
            Assert.True(chat.TryRecordAgentCompletion(spawn, "completed", out error), error);
            Assert.Equal([1L], added);
            chat.Close();
            Assert.False(chat.TryRecordAgentStart(spawn, 1, out _));
        }

        // Neither a bad event nor a mismatch between the chat ID and the transcript can reserve another number.
        File.AppendAllText(SessionChat.PathFor(_root, "root"), """
            {"t":"lifecycle","ts":"2026-01-01T00:00:00Z","sessionId":"root","event":"bogus","agent":"agent-8","childId":"root.8"}
            {"t":"lifecycle","ts":"2026-01-01T00:00:00Z","sessionId":"root","event":"completed","agent":"agent-9","childId":"root.7","outcome":"completed"}
            """ + "\n");
        using var loaded = SessionChat.Open(_root, "root", limits, out var skipped);
        Assert.Equal(2, skipped);
        Assert.Equal(7, loaded.HighestAgentNumber);
        Assert.True(loaded.HasLifecycleAgent("agent-7"));
        Assert.False(loaded.HasLifecycleAgent("agent-6"));
        Assert.False(loaded.IsMember("agent-7"));
        Assert.Equal(1, loaded.LastId);
        Assert.Equal("note", Assert.Single(loaded.Messages).Text);
        using var next = SessionChat.ContinueFrom(loaded, "next", limits);
        Assert.Equal(7, next.HighestAgentNumber);
    }
}
