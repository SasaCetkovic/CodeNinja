using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Session;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

public sealed class ChatIssueToolsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-issue-tools-").FullName;
    private readonly SessionChatLimits _limits = new(4000, 0, 20);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task NativeIssueFiltersPageByOpeningIdAndNeverConsumeUnread()
    {
        using var chat = new SessionChat(_root, "root", _limits);
        chat.AddMember("agent-1", "reviewer");
        var room = new ChatRoom(chat, 0, CancellationToken.None);
        var post = ChatTools.Post("agent-1", () => room);
        var read = ChatTools.Read("main", () => room);
        Assert.Equal(ToolAccess.Read, ToolFunction.GetAccess(post));
        Assert.Equal(ToolAccess.Read, ToolFunction.GetAccess(read));
        Assert.False(post.JsonSchema.GetProperty("additionalProperties").GetBoolean());
        Assert.False(read.JsonSchema.GetProperty("additionalProperties").GetBoolean());
        Assert.StartsWith("posted message #1", await Invoke(post, new() { ["text"] = "first finding", ["issue_action"] = "open" }));
        chat.Post("agent-1", "ordinary chat", null);
        await Invoke(post, new() { ["text"] = "second finding", ["issue_action"] = "open" });
        chat.Post("main", "close first", null, issue: new("close", 1));
        await Invoke(post, new() { ["text"] = "third finding", ["issue_action"] = "open" });
        await Invoke(post, new() { ["text"] = "taking second", ["issue_action"] = "assign", ["issue_id"] = JsonElement.Parse("3e0"), ["assignee"] = "self" });
        var first = await Invoke(read, new() { ["issues"] = "open", ["limit"] = 1 });
        Assert.Contains("\"id\":3", first);
        Assert.Contains("\"status\":\"assigned\"", first);
        Assert.Contains("\"latestUpdateId\":6", first);
        Assert.Contains("ChatRead issues=open after_id=3", first);
        Assert.DoesNotContain("third finding", first);
        var second = await Invoke(read, new() { ["issues"] = "open", ["after_id"] = 3 });
        Assert.Contains("third finding", second);
        Assert.DoesNotContain("second finding", second);
        var all = await Invoke(read, new() { ["issues"] = "all" });
        Assert.Contains("\"status\":\"closed\"", all);
        Assert.DoesNotContain("ordinary chat", all);
        Assert.DoesNotContain("Agents:", all);
        Assert.Contains("\"status\":\"closed\"", Assert.Single((await Invoke(read, new() { ["issue_id"] = 1 })).Split('\n')));
        Assert.StartsWith("error:", await Invoke(read, new() { ["issue_id"] = 2 }));
        Assert.Equal([1L, 2L, 3L, 5L, 6L], chat.TakeUnread("main")!.Messages.Select(message => message.Id));
    }

    [Fact]
    public async Task MalformedOrMixedIssueFieldsNeverFallBackToOrdinaryOperations()
    {
        using var chat = new SessionChat(_root, "root", _limits);
        chat.AddMember("agent-1", "reviewer");
        chat.Post("agent-1", "unread", null);
        var room = new ChatRoom(chat, 0, CancellationToken.None);
        var read = ChatTools.Read("main", () => room);
        var post = ChatTools.Post("main", () => room);
        foreach (var (key, value) in new (string, object?)[]
        {
            ("file_action", "claim"), ("path", "file.cs"), ("to", "agent-1"), ("request", false), ("resolves", 1),
            ("integration", "passed"), ("reply_to", 1), ("assignee", null), ("issue_id", 0), ("mentions", "main")
        })
        {
            Assert.StartsWith("error:", await Invoke(post, new() { ["issue_action"] = "open", ["text"] = "finding", [key] = value }));
        }
        Assert.StartsWith("error:", await Invoke(post, new() { ["issue_id"] = 1, ["text"] = "finding" }));
        Assert.StartsWith("error:", await Invoke(post, new() { ["assignee"] = "main", ["text"] = "finding" }));
        Assert.StartsWith("error:", await Invoke(read, new() { ["issues"] = "unknown" }));
        Assert.StartsWith("error:", await Invoke(read, new() { ["issues"] = null }));
        Assert.StartsWith("error:", await Invoke(read, new() { ["issues"] = "open", ["requests_only"] = false }));
        Assert.StartsWith("error:", await Invoke(read, new() { ["issues"] = "open", ["claims_offset"] = 0 }));
        Assert.StartsWith("error:", await Invoke(read, new() { ["issues"] = "open", ["limit"] = 201 }));
        Assert.StartsWith("error:", await Invoke(read, new() { ["issue_id"] = 1, ["issues"] = "all" }));
        Assert.StartsWith("error:", await Invoke(read, new() { ["issue_id"] = 1, ["after_id"] = 0 }));
        Assert.StartsWith("error:", await Invoke(read, new() { ["issue_id"] = 1, ["limit"] = 1 }));
        Assert.Empty(room.Claims.Summary());
        Assert.Equal("unread", Assert.Single(chat.TakeUnread("main")!.Messages).Text);
        Assert.Single(chat.Messages);
    }

    [Theory]
    [InlineData("9223372036854775808")]
    [InlineData("1.001")]
    [InlineData("9223372036854775807.000000000000000000001")]
    [InlineData("-1")]
    [InlineData("null")]
    [InlineData("\"1\"")]
    public async Task NativeIdsRejectOverflowFractionsNegativesAndNonNumbers(string json)
    {
        using var chat = new SessionChat(_root, "root", _limits);
        var room = new ChatRoom(chat, 0, CancellationToken.None);
        var read = ChatTools.Read("main", () => room);
        var post = ChatTools.Post("main", () => room);
        var value = JsonElement.Parse(json);
        Assert.Contains("positive 64-bit integer", await Invoke(read, new() { ["issue_id"] = value }));
        Assert.Contains("non-negative 64-bit integer", await Invoke(read, new() { ["after_id"] = value }));
        Assert.Contains("positive 64-bit integer", await Invoke(post, new() { ["issue_action"] = "close", ["issue_id"] = value, ["text"] = "test" }));
        Assert.Empty(chat.Messages);
    }

    [Fact]
    public async Task NativeIdsDoNotRoundThroughIntOrDouble()
    {
        var path = SessionChat.PathFor(_root, "root");
        File.WriteAllText(path, """
            {"t":"msg","ts":"2026-01-01T00:00:00Z","sessionId":"root","id":9007199254740993,"sender":"main","text":"exact","issue":{"action":"open"}}
            """ + "\n");
        using var chat = SessionChat.Open(_root, "root", _limits, out var skipped);
        Assert.Equal(0, skipped);
        var room = new ChatRoom(chat, 0, CancellationToken.None);
        var read = ChatTools.Read("main", () => room);
        var post = ChatTools.Post("main", () => room);
        var exact = JsonElement.Parse("9.007199254740993e15");
        Assert.Contains("\"id\":9007199254740993", await Invoke(read, new() { ["issue_id"] = exact }));
        Assert.Contains("no issue #9007199254740992", await Invoke(read, new() { ["issue_id"] = 9007199254740992L }));
        Assert.Contains("9223372036854775807", await Invoke(read, new() { ["issue_id"] = long.MaxValue }));
        Assert.Contains("No messages after #9007199254740993", await Invoke(read, new() { ["after_id"] = exact }));
        Assert.Contains("Stored issue #9007199254740993 close", await Invoke(post, new() { ["issue_action"] = "close", ["issue_id"] = exact, ["text"] = "verified" }));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task IssueAssignmentDoesNotWakeWithoutExplicitMentionAndStillRespectsBudget(int budget)
    {
        using var chat = new SessionChat(_root, "root", _limits);
        chat.AddMember("agent-1", "worker");
        var room = new ChatRoom(chat, budget, CancellationToken.None);
        var wakes = new List<long>();
        room.Scheduler.AddChild("agent-1", (id, _) =>
        {
            wakes.Add(id);
            return Task.CompletedTask;
        });
        room.Scheduler.EndRun("agent-1");
        room.Post("main", "finding", null, issue: new("open"));
        room.Post("main", "fix it", null, issue: new("assign", 1, "agent-1"));
        await room.Scheduler.WaitForChildWakesAsync();
        Assert.Empty(wakes);
        room.Post("main", "please take action", ["@agent-1"], issue: new("assign", 1, "agent-1"));
        await room.Scheduler.WaitForChildWakesAsync();
        Assert.Equal(budget == 0 ? Array.Empty<long>() : new[] { 3L }, wakes);
        Assert.Equal(3, chat.TakeUnread("agent-1")!.Messages.Count);
    }

    private static async Task<string> Invoke(ToolFunction tool, AIFunctionArguments arguments) =>
        Assert.IsType<string>(await tool.InvokeAsync(arguments));
}
