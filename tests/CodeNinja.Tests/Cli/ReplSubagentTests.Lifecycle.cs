using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Session;

namespace CodeNinja.Tests.Cli;

public sealed partial class ReplSubagentTests
{
    private string ChatPath => SessionChat.PathFor(SessionChat.FolderFor(Project), ParentId);

    private JsonElement[] Lifecycle() => SessionFiles.Lines(ChatPath).Where(l => l.GetProperty("t").GetString() == "lifecycle").ToArray();

    [Fact]
    public async Task Lifecycle_FreshIdentitiesAndExplicitRelationshipsAreTelemetryNotMessages()
    {
        var parent = new Handler(
            Agent(),
            Call("Agent", new { description = "review agent-1", prompt = "replace agent-1", context = "fork" }, "fork"),
            Call("Agent", new { description = "second opinion", prompt = "PRIVATE TASK", review_of = "agent-1", replaces = "agent-2" }, "review"),
            Call("ChatRead", new { }, "read"));
        var reviewer = new Handler(Text("PRIVATE ANSWER"));
        await using (var repl = await CreateAsync(parent, [new Handler(Text("one")), new Handler(Text("two")), reviewer]))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go"));
        }

        var schema = parent.Requests[0].GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("function"))
            .Single(f => f.GetProperty("name").GetString() == "Agent").GetProperty("parameters").GetProperty("properties");
        Assert.Equal("string", schema.GetProperty("review_of").GetProperty("type").GetString());
        Assert.Equal("string", schema.GetProperty("replaces").GetProperty("type").GetString());
        Assert.Equal("PRIVATE ANSWER", Result(parent.Requests[3]));
        Assert.Equal("Agents: main (you, running), agent-1 (idle): inspect repository, agent-2 (idle): review agent-1, agent-3 (idle): second opinion\n" +
            "The session chat has no messages yet.", Result(parent.Requests[4]));
        var task = Assert.Single(Messages(reviewer.Requests[0], "user")).GetProperty("content").GetString()!;
        var chat = Assert.Single(task.Split("<cn-context kind=\"chat\">\n", StringSplitOptions.None).Skip(1));
        Assert.Equal([
            SessionChat.Preamble("agent-3"),
            "Agents: main (running), agent-1 (idle): inspect repository, agent-2 (idle): review agent-1, agent-3 (you, running): second opinion",
            "You are agent-3. The session chat holds 0 earlier messages."
        ], chat.Split("\n</cn-context>", 2)[0].Split('\n'));
        Assert.DoesNotContain("PRIVATE", File.ReadAllText(ChatPath));

        var events = Lifecycle();
        Assert.Equal(["spawn", "completed", "spawn", "completed", "spawn", "completed"], events.Select(e => e.GetProperty("event").GetString()));
        for (int i = 0; i < events.Length; i++)
        {
            var line = events[i];
            Assert.True(line.GetProperty("ts").TryGetDateTime(out _));
            Assert.Equal(ParentId, line.GetProperty("sessionId").GetString());
            Assert.Equal($"agent-{i / 2 + 1}", line.GetProperty("agent").GetString());
            Assert.Equal($"{ParentId}.{i / 2 + 1}", line.GetProperty("childId").GetString());
            Assert.False(line.TryGetProperty("id", out _));
            if (i != 4)
            {
                Assert.False(line.TryGetProperty("review_of", out _));
                Assert.False(line.TryGetProperty("replaces", out _));
            }
        }

        Assert.Equal("fork", events[2].GetProperty("context").GetString());
        Assert.Equal("fresh", events[4].GetProperty("context").GetString());
        Assert.Equal("parent", events[4].GetProperty("profile").GetString());
        Assert.Equal("review", events[4].GetProperty("spawnCallId").GetString());
        Assert.Equal("second opinion", events[4].GetProperty("description").GetString());
        Assert.Equal("agent-1", events[4].GetProperty("review_of").GetString());
        Assert.Equal("agent-2", events[4].GetProperty("replaces").GetString());
    }

    [Fact]
    public async Task Lifecycle_InvalidReferencesAreRejectedBeforeAllocationAndCreateNoChat()
    {
        var parent = new Handler(Batch(
            ("Agent", new { description = "d", prompt = "p", review_of = "agent-1" }, "unknown"),
            ("Agent", new { description = "d", prompt = "p", replaces = "main" }, "main"),
            ("Agent", new { description = "d", prompt = "p", review_of = 1 }, "number"),
            ("Agent", new { description = "d", prompt = "p", replaces = " " }, "blank"),
            ("Agent", new { description = "d", prompt = "p", review_of = new[] { "agent-1" } }, "array"),
            ("Agent", """{"description":"d","prompt":"p","replaces":null}""", "null")));
        await using (var repl = await CreateAsync(parent, []))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go"));
        }

        var results = Messages(parent.Requests[^1], "tool");
        Assert.Equal(6, results.Length);
        Assert.All(results, result => Assert.StartsWith("error:", result.GetProperty("content").GetString()));
        Assert.Contains(results, result => result.GetProperty("content").GetString()!.Contains("Agent review_of", StringComparison.Ordinal));
        Assert.Contains(results, result => result.GetProperty("content").GetString()!.Contains("Agent replaces", StringComparison.Ordinal));
        Assert.Empty(ChildFiles());
        Assert.False(File.Exists(ChatPath));
    }

    [Fact]
    public async Task Lifecycle_AnActualWakeUsesTheOriginalIdentityAndRecordsItsOwnOutcome()
    {
        var parent = new Handler(Agent(), Call("ChatPost", new { text = "try again", mentions = new[] { "agent-1" } }, "wake"));
        var child = new Handler(Text("recovered"))
        {
            OnRequest = (count, _) => { if (count == 1) throw new IOException("scripted failure"); }
        };
        await using (var repl = await CreateAsync(parent, [child]))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go"));
        }

        Assert.StartsWith("error:", Result(parent.Requests[1]));
        Assert.StartsWith("posted message #1 ", Result(parent.Requests[2]));
        var events = Lifecycle();
        Assert.Equal(["spawn", "completed", "resumed", "completed"], events.Select(e => e.GetProperty("event").GetString()));
        Assert.All(events, e => Assert.Equal("agent-1", e.GetProperty("agent").GetString()));
        Assert.All(events, e => Assert.Equal(ParentId + ".1", e.GetProperty("childId").GetString()));
        Assert.Equal("failed", events[1].GetProperty("outcome").GetString());
        Assert.Equal(1, events[2].GetProperty("wokenBy").GetInt64());
        Assert.Equal("completed", events[3].GetProperty("outcome").GetString());
        Assert.Single(SessionFiles.Events(ParentPath, "childSpawned"));
    }

    [Fact]
    public async Task Lifecycle_OneShotRunnersAndHarnessProfilesAreRecordedWithoutJoiningTheChat()
    {
        WriteRunnerType("cl", "claude");
        var parent = new Handler(
            Agent(new { description = "external", prompt = "p", subagent_type = "cl" }),
            Call("Agent", new { description = "review", prompt = "p", model = "agy", review_of = "agent-1" }, "review"),
            Call("ChatRead", new { }, "read"));
        var settings = Settings() with { Profiles = [.. Settings().Profiles!, TestProfiles.Shipped("agy")] };
        await using (var repl = await CreateAsync(parent, [], settings: settings, resolveExecutable: FakeRunners()))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go"));
        }

        Assert.Equal("claude answer", Result(parent.Requests[1]));
        Assert.Equal("agy answer", Result(parent.Requests[2]));
        Assert.Equal("Agents: main (you, running)\nThe session chat has no messages yet.", Result(parent.Requests[3]));
        var events = Lifecycle();
        Assert.Equal(["spawn", "completed", "spawn", "completed"], events.Select(e => e.GetProperty("event").GetString()));
        Assert.Equal("claude", events[0].GetProperty("profile").GetString());
        Assert.Equal("agy", events[2].GetProperty("profile").GetString());
        Assert.Equal("agent-1", events[2].GetProperty("review_of").GetString());
        Assert.Equal("agent-2", events[2].GetProperty("agent").GetString());
    }

    [Fact]
    public async Task Lifecycle_ResumeRecognizesSilentAgentsWithoutRevivingThemOrReusingTheirNumbers()
    {
        await using (var first = await CreateAsync(new Handler(Agent()), [new Handler(Text("done"))]))
        {
            Assert.Equal(0, await first.RunOneShotAsync("first"));
        }

        string id = ParentId;
        File.Delete(ChildPath()); // No child transcript or message to give away the last identity.
        var parent = new Handler(Call("ChatRead", new { }, "read"),
            Call("Agent", new { description = "continue", prompt = "p", replaces = "agent-1" }, "replacement"));
        await using (var resumed = await CreateAsync(new Handler(), [parent, new Handler(Text("done"))], defer: true))
        {
            Assert.True(await resumed.ResumeAsync(id, null));
            Assert.Equal(0, await resumed.RunOneShotAsync("next"));
        }

        Assert.Equal("Agents: main (you, running)\nThe session chat has no messages yet.", Result(parent.Requests[1]));
        var events = Lifecycle();
        Assert.Equal(["spawn", "completed", "spawn", "completed"], events.Select(e => e.GetProperty("event").GetString()));
        Assert.Equal("agent-2", events[2].GetProperty("agent").GetString());
        Assert.Equal("agent-1", events[2].GetProperty("replaces").GetString());
        Assert.DoesNotContain("unreadable lines", _stderr.ToString());
    }

    [Fact]
    public async Task Lifecycle_ResumedSilentHandoffAcceptsMentionReferencesAndRecordsCanonicalIds()
    {
        var first = new Handler(Agent(), Call("Agent", new { description = "second", prompt = "p" }, "second"),
            Text("done"), Text("## Notes\nnothing"));
        using var terminal = new ConsoleTerminal(new StringReader("delegate\n/handoff\ny\n"), _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync(first, [new Handler(Text("one")), new Handler(Text("two")), new Handler()], terminalOverride: terminal))
        {
            Assert.Equal(0, await repl.RunAsync().WaitAsync(TimeSpan.FromSeconds(15)));
        }

        var handoff = Assert.Single(SessionFiles.Events(SessionFiles.Latest(Sessions), "handoff"));
        var id = handoff.GetProperty("to").GetString()!;
        var path = SessionChat.PathFor(SessionChat.FolderFor(Project), id);
        Assert.Equal("header", Assert.Single(SessionFiles.Lines(path)).GetProperty("t").GetString());
        var parent = new Handler(Agent(new { description = "review", prompt = "p", review_of = "@agent-1", replaces = "@agent-2" }));
        await using (var resumed = await CreateAsync(new Handler(), [parent, new Handler(Text("reviewed"))], defer: true))
        {
            Assert.True(await resumed.ResumeAsync(id, null));
            Assert.Equal(0, await resumed.RunOneShotAsync("next"));
        }

        Assert.Equal("reviewed", Result(parent.Requests[1]));
        var lines = SessionFiles.Lines(path);
        Assert.Equal(["header", "lifecycle", "lifecycle"], lines.Select(line => line.GetProperty("t").GetString()));
        var spawn = lines[1];
        Assert.Equal("spawn", spawn.GetProperty("event").GetString());
        Assert.Equal("agent-3", spawn.GetProperty("agent").GetString());
        Assert.Equal("agent-1", spawn.GetProperty("review_of").GetString());
        Assert.Equal("agent-2", spawn.GetProperty("replaces").GetString());
    }

    [Fact]
    public async Task Lifecycle_WriteFailureDoesNotChangeTheDelegationResult()
    {
        Directory.CreateDirectory(Path.Combine(Project, ".codeninja"));
        File.WriteAllText(SessionChat.FolderFor(Project), "not a directory");
        var parent = new Handler(Agent());
        await using (var repl = await CreateAsync(parent, [new Handler(Text("answer"))]))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("first"));
        }

        Assert.Equal("answer", Result(parent.Requests[1]));
        var log = SessionFiles.Lines(Path.ChangeExtension(ParentPath, ".log.jsonl"));
        Assert.Contains(log, l => l.GetProperty("kind").GetString() == "chat" && l.GetProperty("event").GetString() == "lifecycleWriteFailed");
    }
}
