using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Session;
using CodeNinja.Tools;

namespace CodeNinja.Tests.Cli;

public sealed partial class ReplSubagentTests
{
    [Fact]
    public async Task RootAndNativeChildShareMutationsAndRootCanRefreshItsRead()
    {
        Directory.CreateDirectory(Project);
        var path = Path.Combine(Project, "shared.txt");
        File.WriteAllText(path, "original");
        var parent = new Handler(
            Call("Read", new { file_path = path }, "root-read"),
            Agent(),
            Call("Write", new { file_path = path, content = "stale overwrite" }, "root-stale"),
            Call("Read", new { file_path = path }, "root-refresh"),
            Call("Write", new { file_path = path, content = "refreshed overwrite" }, "root-write"),
            Text("done"));
        var child = new Handler(Call("Write", new { file_path = path, content = "child revision" }, "child-write"), Text("done"));
        await using var repl = await CreateAsync(parent, [child], AgentMode.Edit);

        Assert.Equal(0, await repl.RunOneShotAsync("coordinate"));

        Assert.Contains("this file changed or was deleted", Result(parent.Requests[3]));
        Assert.Contains("child revision", Result(parent.Requests[4]));
        Assert.Equal("refreshed overwrite", File.ReadAllText(path));
        var task = Assert.Single(Messages(child.Requests[0], "user")).GetProperty("content").GetString()!;
        Assert.Contains("You are agent-1. The session chat holds 0 earlier messages.", task);
    }

    [Theory]
    [InlineData("fresh", "Read, Verify", false)]
    [InlineData("fork", "Read, Verify", false)]
    [InlineData("fresh", "Read, Bash, Verify", true)]
    [InlineData("fork", "Read, Bash, Verify", true)]
    public async Task ChildVerifySchemaAndHintRequireBothVerifyAndShell(string context, string grants, bool admitted)
    {
        WriteAgentType("check", $"mode: edit\ncontext: {context}\ntools: [{grants}]\n");
        var defaults = Settings();
        var settings = defaults with
        {
            Tools = defaults.Tools! with { Verify = new(VerifyToolSettings.Live, "Sample.slnx") }
        };
        File.WriteAllText(Path.Combine(Project, "Sample.slnx"), "<Solution />");
        var parent = new Handler(Agent(new { description = "delegate", prompt = "check", subagent_type = "check" }), Text("done"));
        var child = new Handler(Text("done"));
        await using var repl = await CreateAsync(parent, [child], AgentMode.Edit, settings);

        Assert.Equal(0, await repl.RunOneShotAsync("inspect tool access"));

        const string guidance = "use `Verify` for configured builds and tests";
        static bool HasVerify(JsonElement request) => request.GetProperty("tools").EnumerateArray()
            .Any(tool => tool.GetProperty("function").GetProperty("name").GetString() == VerifyToolSettings.ToolName);
        Assert.True(HasVerify(parent.Requests[0]));
        Assert.Contains(guidance, Prefix(parent.Requests[0]));
        Assert.Equal(admitted, HasVerify(child.Requests[0]));
        Assert.Equal(admitted, Prefix(child.Requests[0]).Contains(guidance, StringComparison.Ordinal));
    }
}

public sealed partial class ReplUndoTests
{
    [Fact]
    public async Task UndoReportsBusyAndCanRetryWhenAnotherRoomFinishesItsNativeWrite()
    {
        Setup();
        Write("a.txt", "changed");
        Answer();
        using var otherRoom = MutationRoom.Open(Project);
        var writer = otherRoom.Bind("agent-1");
        NativeFileCall? lease = null;
        try
        {
            var undoAttempts = 0;
            await Run("one\n/undo\nfiles\n/undo\nfiles\n", line =>
            {
                if (line != "/undo") return;
                if (++undoAttempts == 1)
                {
                    Assert.Null(writer.TryBegin(FileAt("b.txt"), WriteTool.Name, "pending", out lease));
                    Assert.NotNull(lease);
                }
                else
                {
                    Assert.Equal("changed", Read("a.txt"));
                    Release();
                }
            });
        }
        finally
        {
            Release();
        }

        Assert.Contains("/undo failed: Workspace busy", Output);
        Assert.Contains("Restored verified files", Output);
        Assert.Equal("dirty\n", Read("a.txt"));

        void Release()
        {
            if (lease is { } pending) pending.FinishMutation!(pending);
            lease = null;
        }
    }
}

public sealed class ReplMutationFeedTests
{
    [Theory]
    [InlineData("open", null, 13)]
    [InlineData("resolve", 7L, 7L)]
    public void ChatPaneUsesTheIssueIdNotTheUpdateId(string action, long? issueId, long displayedId)
    {
        var message = new SessionChatMessage("session", 13, "agent-1", DateTime.UnixEpoch, "details\ncontinued", ["main"])
        {
            Issue = new ChatIssueOperation(action, issueId)
        };

        var lines = Repl.FeedLines(message).ToArray();
        Assert.StartsWith("#13 ", lines[0]);
        Assert.EndsWith(FormattableString.Invariant($"agent-1 → @main [issue #{displayedId} {action}]: details"), lines[0]);
        Assert.Equal("  continued", lines[1]);
    }
}
