using System.Text.Json;
using System.Text.Json.Nodes;
using CodeNinja.Config;
using CodeNinja.Mcp;
using CodeNinja.Session;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Tests.Session;

/// <summary>
/// <see cref="SessionLogContext"/> driven directly: unbound it buffers lines in order and the first bind drains them into
/// that session's log; a rebind (a resume, a handoff) switches the file; binding the same file again changes nothing; an
/// MCP server's stderr is recorded once per server and log file, across the buffer and every rebind, while other records
/// pass through; a record the full buffer drops keeps its key; and after <c>Dispose</c> a bind leaves no file open and a
/// captured scope still writes, one reopen per line.
/// </summary>
public sealed class SessionLogContextTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("cn-log-context-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string[] Lines(string sessionId)
    {
        var path = Path.Combine(_folder, sessionId + ".log.jsonl");

        return File.Exists(path)
            ? LockedFile.ReadAllLines(path).Select(line => line[line.IndexOf(",\"session\"", StringComparison.Ordinal)..]).ToArray()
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

    [Fact]
    public void AStderrRecordTheFullBufferDrops_DoesNotUseUpItsKey()
    {
        using var context = new SessionLogContext();
        for (var i = 0; i < SessionLogContext.MaxBuffered; i++) context.Write("loop", new JsonObject { ["n"] = i });

        // Dropped: the buffer is full. Its key must stay free for the line after the bind.
        context.Write("mcp", new McpStderrDiagnostic("srv"));
        Assert.Equal(1, context.OncePerLogRecordsSeen);

        context.Bind(_folder, "s1");
        context.Write("mcp", new McpStderrDiagnostic("srv"));
        context.Write("mcp", new McpStderrDiagnostic("srv"));

        var lines = Lines("s1");
        Assert.Equal(SessionLogContext.MaxBuffered + 1, lines.Length);
        Assert.Equal(Stderr("s1", "srv"), lines[^1]);
        Assert.Equal(3, context.OncePerLogRecordsSeen);
    }

    [Fact]
    public void BindingAfterDispose_DrainsTheBuffer_LeavesNoFileOpen_AndLaterLinesStillReachIt()
    {
        // The probe sees a bound, undisposed context's file as open.
        var live = SessionLogContext.Bound(_folder, "live");
        live.Write("loop", new JsonObject { ["n"] = 0 });
        Assert.True(IsHeldOpen(LogPath("live")));
        live.Dispose();
        Assert.False(IsHeldOpen(LogPath("live")));

        var context = new SessionLogContext();
        context.Write("loop", new JsonObject { ["n"] = 1 });
        context.Dispose();

        // A deferred bind that lost the race with the REPL's shutdown.
        context.Bind(_folder, "late");
        Assert.True(context.IsDisposed);
        Assert.Equal("late", context.SessionId);
        Assert.False(IsHeldOpen(LogPath("late")));

        context.Write("loop", new JsonObject { ["n"] = 2 });
        Assert.False(IsHeldOpen(LogPath("late")));
        Assert.Equal([""","session":"late","kind":"loop","n":1}""", ""","session":"late","kind":"loop","n":2}"""], Lines("late"));
    }

    /// <summary>
    /// Work started inside the session (an MCP stderr reader, a late hook) keeps the context through the log scope it
    /// captured, and each line it logs after the owner disposed the context reopens, appends and closes the file.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    [InlineData(101)]
    public void ACapturedScope_StillWritesAfterDispose_OneReopenPerLine(int count)
    {
        using var factory = LoggerFactory.Create(builder => builder.SetMinimumLevel(LogLevel.Trace).AddProvider(new SessionLogProvider()));
        var logger = factory.CreateLogger("test");
        var context = SessionLogContext.Bound(_folder, "s1");
        using var captured = logger.BeginScope(context);
        context.Dispose();

        for (var i = 0; i < count; i++) logger.LoopStopped("Bash", i, count, "p");

        Assert.True(context.IsDisposed);
        Assert.False(IsHeldOpen(LogPath("s1")));
        var lines = Lines("s1");
        Assert.Equal(count, lines.Length);
        for (var i = 0; i < count; i++)
        {
            Assert.Equal($$""","session":"s1","kind":"loop","tool":"Bash","count":{{i}},"limit":{{count}},"profile":"p"}""", lines[i]);
        }
    }

    private string LogPath(string sessionId) => Path.Combine(_folder, sessionId + ".log.jsonl");

    /// <summary>
    /// Whether some stream holds <paramref name="path"/> open: an exclusive open then fails, by a sharing violation on
    /// Windows and by the shared lock .NET takes for a <see cref="FileShare"/> on Unix.
    /// </summary>
    private static bool IsHeldOpen(string path)
    {
        try
        {
            using var probe = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

            return false;
        }
        catch (IOException)
        {
            return true;
        }
    }
}
