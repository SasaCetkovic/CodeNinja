using System.Text.Json;
using System.Text.Json.Nodes;
using CodeNinja.Mcp;
using CodeNinja.Session;

namespace CodeNinja.Tests.Session;

/// <summary>
/// <see cref="SessionLogContext"/> driven directly: unbound it buffers lines in order and the first bind drains them into
/// that session's log; a rebind (a resume, a handoff) switches the file; binding the same file again changes nothing; an
/// MCP server's stderr is recorded once per server and log file, across the buffer and every rebind, while other records
/// pass through.
/// </summary>
public sealed class SessionLogContextTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("cn-log-context-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string[] Lines(string sessionId)
    {
        var path = Path.Combine(_folder, sessionId + ".log.jsonl");

        return File.Exists(path)
            ? File.ReadAllLines(path).Select(line => line[line.IndexOf(",\"session\"", StringComparison.Ordinal)..]).ToArray()
            : [];
    }

    private static string Stderr(string sessionId, string server) =>
        $$""","session":"{{sessionId}}","kind":"mcp","server":"{{server}}","reason":"server-stderr"}""";

    [Fact]
    public void LinesBeforeTheFirstBind_DrainInOrder_IntoTheFirstSessionLog()
    {
        using var context = new SessionLogContext();
        context.Write("settings-warning", new JsonObject { ["key"] = "jev.enabled" });
        context.Write("startup-note", new JsonObject { ["message"] = "picked" });
        Assert.Null(context.SessionId);
        Assert.Null(context.FilePath);
        Assert.Empty(Directory.GetFiles(_folder));

        context.Bind(_folder, "s1");
        context.Write("loop", new JsonObject { ["tool"] = "Bash" });

        Assert.Equal("s1", context.SessionId);
        Assert.Equal(Path.Combine(_folder, "s1.log.jsonl"), context.FilePath);
        Assert.Equal(
            [""","session":"s1","kind":"settings-warning","key":"jev.enabled"}""", ""","session":"s1","kind":"startup-note","message":"picked"}""",
                ""","session":"s1","kind":"loop","tool":"Bash"}"""],
            Lines("s1"));
    }

    [Fact]
    public void ARebind_SwitchesTheFile_AndTheOldLogKeepsItsLines()
    {
        using var context = SessionLogContext.Bound(_folder, "old");
        context.Write("loop", new JsonObject { ["n"] = 1 });

        context.Bind(_folder, "new");
        context.Write("loop", new JsonObject { ["n"] = 2 });

        Assert.Equal([""","session":"old","kind":"loop","n":1}"""], Lines("old"));
        Assert.Equal([""","session":"new","kind":"loop","n":2}"""], Lines("new"));
    }

    [Fact]
    public void BindingTheBoundFileAgain_ChangesNothing()
    {
        using var context = SessionLogContext.Bound(_folder, "s1");
        context.Write("mcp", new McpStderrDiagnostic("one"));

        context.Bind(_folder, "s1");
        context.Write("mcp", new McpStderrDiagnostic("one"));

        Assert.Equal([Stderr("s1", "one")], Lines("s1"));
    }

    [Fact]
    public void StderrRecords_AreLoggedOncePerServerAndSessionLog_AcrossTheBufferAndRebinds()
    {
        using var context = new SessionLogContext();

        context.Write("mcp", new McpStderrDiagnostic("one"));
        context.Bind(_folder, "s1");
        context.Write("mcp", new McpStderrDiagnostic("one"));
        context.Write("mcp", new McpStderrDiagnostic("one"));
        context.Write("mcp", new McpStderrDiagnostic("two"));
        context.Write("mcp", new JsonObject { ["server"] = "one", ["reason"] = "unknown-key" });

        context.Bind(_folder, "s2");
        context.Write("mcp", new McpStderrDiagnostic("one"));
        context.Write("mcp", new McpStderrDiagnostic("one"));

        context.Bind(_folder, "s1");
        context.Write("mcp", new McpStderrDiagnostic("one"));
        context.Write("mcp", new McpStderrDiagnostic("two"));

        Assert.Equal(
            [Stderr("s1", "one"), Stderr("s1", "two"), ""","session":"s1","kind":"mcp","server":"one","reason":"unknown-key"}"""],
            Lines("s1"));
        Assert.Equal([Stderr("s2", "one")], Lines("s2"));
        Assert.Equal(8, context.OncePerLogRecordsSeen);
    }

    [Fact]
    public void TheBuffer_KeepsAtMostAThousandLines()
    {
        using var context = new SessionLogContext();
        for (var i = 0; i < SessionLogContext.MaxBuffered + 5; i++) context.Write("loop", new JsonObject { ["n"] = i });

        context.Bind(_folder, "s1");
        context.Write("loop", new JsonObject { ["n"] = -1 });

        var lines = Lines("s1");
        Assert.Equal(SessionLogContext.MaxBuffered + 1, lines.Length);
        Assert.EndsWith("\"n\":-1}", lines[^1]);
    }

    [Fact]
    public void Disposing_ClosesTheFile_AndLaterLinesStillReachIt()
    {
        var context = SessionLogContext.Bound(_folder, "s1");
        context.Write("loop", new JsonObject { ["n"] = 1 });

        context.Dispose();
        context.Write("loop", new JsonObject { ["n"] = 2 });

        Assert.Equal(2, Lines("s1").Length);
        Assert.All(File.ReadAllLines(Path.Combine(_folder, "s1.log.jsonl")), line => JsonDocument.Parse(line));
    }
}
