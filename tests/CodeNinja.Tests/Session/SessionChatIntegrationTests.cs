using System.Text.Json;
using CodeNinja.Session;

namespace CodeNinja.Tests.Session;

public sealed class SessionChatIntegrationTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-integration-").FullName;
    private readonly SessionChatLimits _limits = new(4000, 10, 10);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData("passed", "Build and tests passed.\nAll 230 tests ran.")]
    [InlineData("failed", "The build failed in Parser.cs.")]
    [InlineData("partial", "Unit tests passed; e2e still pending.")]
    [InlineData("not_run", "The SDK is unavailable.")]
    public void Integration_OnlyAnExplicitReportAddsAnEvent_AndOnlyThePostIsDelivered(string result, string details)
    {
        using (var chat = new SessionChat(_root, "root", _limits))
        {
            chat.AddMember("agent-1", "review");
            var added = new List<long>();
            chat.MessageAdded += m => added.Add(m.Id);
            Assert.Null(chat.Post("main", "All tests passed", null).Error);
            var post = chat.Post("main", details, null, integration: result);

            Assert.Null(post.Error);
            Assert.Equal([1L, 2L], added);
            Assert.Equal([1L, 2L], chat.TakeUnread("agent-1")!.Messages.Select(m => m.Id));
            Assert.Null(chat.TakeUnread("agent-1"));
            var lines = LockedFile.ReadAllLines(chat.FilePath).Select(line => JsonElement.Parse(line)).ToArray();
            Assert.Equal(["header", "msg", "msg", "integration"], lines.Select(l => l.GetProperty("t").GetString()));
            var report = lines[^1];
            Assert.Equal("root", report.GetProperty("sessionId").GetString());
            Assert.Equal(post.Message!.Id, report.GetProperty("id").GetInt64());
            Assert.Equal(lines[^2].GetProperty("ts").GetString(), report.GetProperty("ts").GetString());
            Assert.Equal(result, report.GetProperty("result").GetString());
            Assert.Equal(details, report.GetProperty("summary").GetString());
        }

        using var loaded = SessionChat.Open(_root, "root", _limits, out var skipped);
        Assert.Equal(0, skipped);
        Assert.Equal([1L, 2L], loaded.Messages.Select(m => m.Id));
        Assert.Null(loaded.TakeUnread("main"));
        Assert.Equal(3, loaded.Post("main", "next", null).Message!.Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Integration_ClosedHandoffPreservesReportsWithoutNewPostsOrDelivery(bool noticeLast)
    {
        File.WriteAllLines(SessionChat.PathFor(_root, "root"), ["""{"t":"header","schema":"codeninja.chat","version":1,"sessionId":"root"}"""]);
        using var source = SessionChat.Open(_root, "root", _limits, out var skipped);
        Assert.Equal(0, skipped);
        Assert.Null(source.Post("main", "Passed in prose", null).Error);
        Assert.Null(source.Post("main", "Build failed", null, integration: "failed").Error);
        Assert.Null(source.Post("verify", "Build recovered", null).Error);
        Assert.Null(source.Post("main", "Tests pending", null, integration: "partial").Error);
        if (noticeLast) Assert.Null(source.Post("verify", "Another build", null).Error);
        source.Close();

        using var restored = SessionChat.Open(_root, "root", _limits, out skipped);
        Assert.Equal(0, skipped);
        restored.Close();
        using var next = SessionChat.ContinueFrom(restored, "next", _limits);
        var added = new List<long>();
        next.MessageAdded += m => added.Add(m.Id);
        next.Save();
        Assert.Empty(added);
        Assert.Null(next.TakeUnread("main"));
        var lines = SessionFiles.Lines(next.FilePath);
        foreach (var index in new[] { 3, 6 })
        {
            var message = lines[index - 1];
            var report = lines[index];
            Assert.Equal("msg", message.GetProperty("t").GetString());
            Assert.Equal("integration", report.GetProperty("t").GetString());
            Assert.Equal("next", report.GetProperty("sessionId").GetString());
            Assert.Equal(message.GetProperty("id").GetInt64(), report.GetProperty("id").GetInt64());
            Assert.Equal(message.GetProperty("text").GetString(), report.GetProperty("summary").GetString());
        }
        next.Close();
        using var loaded = SessionChat.Open(_root, "next", _limits, out skipped);
        Assert.Equal(0, skipped);
        foreach (var chat in new[] { source, restored, next, loaded })
        {
            var review = chat.ReadReview();
            Assert.Equal([4L, 2L], review.VerificationReports.Rows.Select(r => r.Message.Id));
            Assert.Equal(noticeLast ? new[] { 5L, 3L } : [3L], review.BuildNotices.Rows.Select(r => r.Message.Id));
            Assert.All(review.VerificationReports.Rows, r => Assert.Equal(chat.SessionId, r.Message.SessionId));
            Assert.Equal(noticeLast ? "build notice" : "partial", review.LatestVerification!.Value.Status);
        }
        Assert.Null(loaded.TakeUnread("main"));
        Assert.Equal(source.LastId + 1, loaded.Post("main", "next", null).Message!.Id);
    }

    [Fact]
    public void Integration_RejectsInvalidReportsWithoutPosting()
    {
        using var chat = new SessionChat(_root, "root", _limits);
        chat.AddMember("agent-1", "review");
        Assert.Contains("only main", chat.Post("agent-1", "done", null, integration: "passed").Error);
        Assert.Contains("only main", chat.Post("operator", "done", null, integration: "passed").Error);
        Assert.Contains("integration", chat.Post("main", "done", null, integration: "PASSED").Error);
        Assert.Contains("integration", chat.Post("main", "done", null, integration: "").Error);
        Assert.StartsWith("error:", chat.Post("main", " \n", null, integration: "partial").Error);
        Assert.Empty(chat.Messages);
        Assert.False(File.Exists(chat.FilePath));
    }

    [Fact]
    public void Integration_FailedAppendDoesNotPublishOrCarryOverAReport()
    {
        var folder = Path.Combine(_root, "chats");
        File.WriteAllText(folder, "not a directory");
        using var chat = new SessionChat(folder, "root", _limits);
        Assert.True(chat.Post("main", "all tests passed", null, integration: "passed").WriteFailed);
        Assert.Empty(chat.Messages);
        Assert.Null(chat.LatestVerification);
        Assert.Empty(chat.ReadReview().VerificationReports.Rows);

        File.Delete(folder);
        Assert.Equal(1, chat.Post("main", "ordinary post", null).Message!.Id);
        Assert.DoesNotContain("integration", LockedFile.Read(chat.FilePath));
    }

    [Fact]
    public void Integration_OpenSkipsUnlinkedMismatchedAndDuplicateReports()
    {
        var path = SessionChat.PathFor(_root, "root");
        const string report = """{"t":"integration","sessionId":"root","id":1,"ts":"2026-01-01T00:00:00Z","result":"passed","summary":"done"}""";
        string[] lines =
        [
            report,
            """{"t":"msg","id":1,"sessionId":"root","ts":"2026-01-01T00:00:00Z","sender":"main","text":"done"}""",
            report.Replace("root", "other"),
            report.Replace("done", "different"),
            report.Replace("passed", "unknown"),
            report.Replace("2026", "2025"),
            report.Replace("\"id\":1", "\"id\":2"),
            """{"t":"msg","id":2,"sessionId":"root","ts":"2026-01-01T00:00:00Z","sender":"agent-1","text":"done"}""",
            report.Replace("\"id\":1", "\"id\":2"),
            """{"t":"msg","id":3,"sessionId":"root","ts":"2026-01-01T00:00:00Z","sender":"main","text":"done","agentReply":true}""",
            report.Replace("\"id\":1", "\"id\":3"),
            """{"t":"msg","id":4,"sessionId":"root","ts":"2026-01-01T00:00:00Z","sender":"main","text":"done"}""",
            report.Replace("\"id\":1", "\"id\":4"),
            report.Replace("\"id\":1", "\"id\":4").Replace("passed", "failed")
        ];
        File.WriteAllLines(path, lines);

        using var loaded = SessionChat.Open(_root, "root", _limits, out var skipped);
        Assert.Equal(9, skipped);
        Assert.Equal([1L, 2L, 3L, 4L], loaded.Messages.Select(m => m.Id));
        var entry = Assert.Single(loaded.ReadReview().VerificationReports.Rows);
        Assert.Equal(4, entry.Message.Id);
        Assert.Equal("passed", entry.Status);
    }
}
