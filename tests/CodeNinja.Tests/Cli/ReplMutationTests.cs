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

        Assert.Single(VerifyFunctions(parent.Requests[0]));
        Assert.Contains(_verifyGuidance, Prefix(parent.Requests[0]));
        Assert.Equal(admitted, VerifyFunctions(child.Requests[0]).Any());
        Assert.Equal(admitted, Prefix(child.Requests[0]).Contains(_verifyGuidance, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("fresh", "Read, Bash, Verify", false, false, true)]
    [InlineData("fork", "Read, Bash, Verify", true, false, true)]
    [InlineData("fresh", "Read, Bash, Verify", true, true, true)]
    [InlineData("fork", "Read, Bash, Verify", true, true, true)]
    [InlineData("fresh", "Read, Verify", true, true, false)]
    [InlineData("fork", "Read, Bash", true, true, false)]
    public async Task SnapshotRecipeChildInheritsOnlyExposedCapabilities(
        string context,
        string grants,
        bool testConfigured,
        bool filtersConfigured,
        bool admitted)
    {
        const string executable = "cn-verifier-sentinel";
        const string argument = "verify-argument-sentinel";
        WriteAgentType("check", $"mode: edit\ncontext: {context}\ntools: [{grants}]\n");
        var defaults = Settings();
        var settings = defaults with
        {
            Tools = defaults.Tools! with
            {
                Verify = new(VerifyToolSettings.Snapshot, Recipe: new()
                {
                    Inputs = ["FrozenMap.py"], Outputs = ["build"], Build = [executable, argument],
                    Test = testConfigured ? [executable, "test", argument] : null,
                    FilterArgs = filtersConfigured ? ["--filter-sentinel", "{filter}"] : null
                })
            }
        };
        var parent = new Handler(Agent(new { description = "delegate", prompt = "check", subagent_type = "check" }), Text("done"));
        var child = new Handler(Text("done"));
        await using var repl = await CreateAsync(parent, [child], AgentMode.Edit, settings);

        Assert.Equal(0, await repl.RunOneShotAsync("inspect tool access"));

        var rootFunction = Assert.Single(VerifyFunctions(parent.Requests[0]));
        var properties = rootFunction.GetProperty("parameters").GetProperty("properties");
        string[] names = filtersConfigured ? ["action", "filters"] : ["action"];
        Assert.Equal(names, properties.EnumerateObject().Select(property => property.Name));
        string?[] actions = testConfigured ? ["build", "test"] : ["build"];
        Assert.Equal(actions, properties.GetProperty("action").GetProperty("enum").EnumerateArray().Select(value => value.GetString()));
        Assert.Contains("private snapshot", rootFunction.GetProperty("description").GetString());
        Assert.Contains(_verifyGuidance, Prefix(parent.Requests[0]));
        Assert.Equal(admitted, Prefix(child.Requests[0]).Contains(_verifyGuidance, StringComparison.Ordinal));
        if (admitted)
            Assert.Equal(rootFunction.GetRawText(), Assert.Single(VerifyFunctions(child.Requests[0])).GetRawText());
        else
            Assert.Empty(VerifyFunctions(child.Requests[0]));
        Assert.All(new[] { parent.Requests[0], child.Requests[0] }, request =>
        {
            Assert.DoesNotContain(executable, request.GetRawText());
            Assert.DoesNotContain(argument, request.GetRawText());
            Assert.DoesNotContain("--filter-sentinel", request.GetRawText());
            Assert.DoesNotContain("follow_edits", request.GetRawText());
            Assert.DoesNotContain("FullyQualifiedName", request.GetRawText());
        });
    }

    private const string _verifyGuidance = "use `Verify` for the configured checks it supports";

    private static IEnumerable<JsonElement> VerifyFunctions(JsonElement request) => request.GetProperty("tools").EnumerateArray()
        .Select(tool => tool.GetProperty("function"))
        .Where(function => function.GetProperty("name").GetString() == VerifyToolSettings.ToolName);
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
