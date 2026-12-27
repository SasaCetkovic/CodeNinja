using System.Text.Json;
using System.Text.Json.Nodes;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Mcp;
using CodeNinja.Session;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Tests.Session;

/// <summary>
/// <see cref="SessionLogProvider"/> in a logger factory, as the container builds it: a <see cref="DiagnosticEvents"/> event
/// logged in a <see cref="SessionLogContext"/> scope becomes one line of that context's log, whose kind is the event name
/// and whose fields are the template's, in order; the innermost scope wins, so a child's events and parallel children
/// stay apart; a record is written by itself and its formatted message leaves it out; an entry with no kind name, or
/// logged outside every session scope, writes nothing while another provider still receives it; values map to JSON by
/// type; and a failing write never reaches the caller.
/// </summary>
public sealed class SessionLogProviderTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("cn-session-log-").FullName;
    private readonly RecordingLoggerProvider _recorder = new();
    private readonly ILoggerFactory _factory;

    public SessionLogProviderTests()
    {
        _factory = LoggerFactory.Create(builder => builder.SetMinimumLevel(LogLevel.Trace).AddProvider(new SessionLogProvider()).AddProvider(_recorder));
    }

    public void Dispose()
    {
        _factory.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    private ILogger Logger => _factory.CreateLogger("test");

    private string LogPath(string sessionId) => Path.Combine(_folder, sessionId + ".log.jsonl");

    private JsonElement[] Lines(string sessionId) => File.Exists(LogPath(sessionId))
        ? LockedFile.ReadAllLines(LogPath(sessionId)).Select(l => JsonDocument.Parse(l).RootElement).ToArray()
        : [];

    private JsonElement Single(string sessionId) => Assert.Single(Lines(sessionId));

    /// <summary>Logs <paramref name="log"/> in the scope of a context bound to <paramref name="sessionId"/>.</summary>
    private void InSession(string sessionId, Action<ILogger> log)
    {
        using var context = SessionLogContext.Bound(_folder, sessionId);
        using var scope = Logger.BeginScope(context);
        log(Logger);
    }

    [Fact]
    public void TypedFields_FollowTheEnvelope_InTemplateOrder_WithNumbersAsNumbers()
    {
        InSession("s1", logger => logger.LoopStopped("Bash", 3, 3, "glm"));

        var root = Single("s1");
        Assert.Equal(["ts", "session", "kind", "tool", "count", "limit", "profile"], root.EnumerateObject().Select(p => p.Name));
        Assert.Equal("s1", root.GetProperty("session").GetString());
        Assert.EndsWith(""","kind":"loop","tool":"Bash","count":3,"limit":3,"profile":"glm"}""", File.ReadAllText(LogPath("s1")).TrimEnd());
    }

    [Fact]
    public void ANullTypedField_IsWrittenAsNull()
    {
        InSession("s1", logger => logger.LoopStopped("Bash", 3, 3, null));

        Assert.Equal(JsonValueKind.Null, Single("s1").GetProperty("profile").ValueKind);
    }

    [Fact]
    public void ARecordEvent_WritesTheRecordsOwnFields_AndItsMessageLeavesTheRecordOut()
    {
        var record = new ProviderCallRecordStub("secret model text");

        InSession("s1", logger => logger.ProviderCall(record));

        Assert.EndsWith(""","kind":"provider","text":"secret model text"}""", File.ReadAllText(LogPath("s1")).TrimEnd());
        var entry = Assert.Single(_recorder.Entries, e => e.EventId.Name == "provider");
        Assert.Same(record, Assert.Single(entry.Pairs, p => p.Key == "record").Value);
        Assert.Equal("provider call", entry.Message);
    }

    [Fact]
    public void EveryRecordEvent_HasAMessageWithoutItsRecord()
    {
        var record = new ProviderCallRecordStub("secret");

        InSession("s1", logger =>
        {
            logger.Decision(record);
            logger.HookRan(record);
            logger.AttemptDiscarded(record);
            logger.ProviderCall(record);
            logger.McpServerStderr(new McpStderrDiagnostic("srv"));
        });

        Assert.Equal(5, Lines("s1").Length);
        Assert.All(_recorder.Entries, entry =>
        {
            Assert.DoesNotContain("secret", entry.Message);
            Assert.DoesNotContain("ProviderCallRecordStub", entry.Message);
            Assert.DoesNotContain("srv", entry.Message);
        });
    }

    [Fact]
    public void AnMcpStderrRecord_IsWrittenOncePerServer()
    {
        InSession("s1", logger =>
        {
            logger.McpServerStderr(new McpStderrDiagnostic("srv"));
            logger.McpServerStderr(new McpStderrDiagnostic("srv"));
            logger.McpServerStderr(new McpStderrDiagnostic("other"));
        });

        Assert.Equal(["srv", "other"], Lines("s1").Select(l => l.GetProperty("server").GetString()));
    }

    [Fact]
    public void AJsonObjectState_WritesItsPropertiesTopLevel_InOrder_KeepingNulls()
    {
        var fields = new JsonObject { ["zeta"] = 1, ["alpha"] = "a", ["none"] = null };

        InSession("s1", logger => logger.Log(LogLevel.Information, new EventId(0, "cache"), Pairs(("fields", fields)), null, (_, _) => ""));

        var root = Single("s1");
        Assert.Equal(["ts", "session", "kind", "zeta", "alpha", "none"], root.EnumerateObject().Select(p => p.Name));
        Assert.Equal(JsonValueKind.Null, root.GetProperty("none").ValueKind);
    }

    [Fact]
    public void TheEnvelopeNames_AndTheOriginalFormat_AreNeverFields()
    {
        InSession("s1", logger => logger.Log(LogLevel.Warning, new EventId(0, "cache"),
            Pairs(("ts", "earlier"), ("session", "other"), ("kind", "other"), ("value", 1), ("{OriginalFormat}", "{ts} {session} {kind} {value}")),
            null, (_, _) => ""));

        var root = Single("s1");
        Assert.Equal(["ts", "session", "kind", "value"], root.EnumerateObject().Select(p => p.Name));
        Assert.Equal("s1", root.GetProperty("session").GetString());
        Assert.Equal("cache", root.GetProperty("kind").GetString());
        Assert.NotEqual("earlier", root.GetProperty("ts").GetString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("tool-call-finished")]
    [InlineData("Loop")]
    public void AnEntryWithoutAKindName_WritesNoLine_ButReachesAnotherProvider(string? name)
    {
        InSession("s1", logger => logger.Log(LogLevel.Information, new EventId(7, name), Pairs(("value", 1)), null, (_, _) => "x"));

        Assert.Empty(Lines("s1"));
        Assert.Equal(name, Assert.Single(_recorder.Entries).EventId.Name);
    }

    [Fact]
    public void InTheContainer_TheSessionLogTakesInformationAndAbove_SoWithoutALogFileDebugIsOff()
    {
        using var services = new ServiceCollection().AddLogging(builder => builder.AddCodeNinjaLogging()).BuildServiceProvider();
        var logger = services.GetRequiredService<ILogger<SessionLogProviderTests>>();
        services.GetRequiredService<FileLogOptions>().Configure(null);
        using var context = SessionLogContext.Bound(_folder, "s1");

        using (logger.BeginScope(context))
        {
            logger.Log(LogLevel.Debug, new EventId(0, "cache"), Pairs(("value", 1)), null, (_, _) => "");
            logger.Log(LogLevel.Information, new EventId(0, "cache"), Pairs(("value", 2)), null, (_, _) => "");
        }

        Assert.Equal(2, Single("s1").GetProperty("value").GetInt32());
        Assert.False(logger.IsEnabled(LogLevel.Debug));
        Assert.True(logger.IsEnabled(LogLevel.Information));
    }

    [Fact]
    public void AnEventOutsideEverySessionScope_WritesNoLine_ButReachesAnotherProvider()
    {
        using var context = SessionLogContext.Bound(_folder, "s1");

        Logger.LoopStopped("Bash", 3, 3, "glm");

        Assert.Empty(Lines("s1"));
        Assert.Equal("loop", Assert.Single(_recorder.Entries).EventId.Name);
    }

    [Fact]
    public void TheInnermostScope_GetsTheLine_AndTheOuterOneAgainOnceItEnds()
    {
        using var parent = SessionLogContext.Bound(_folder, "p");
        using var child = SessionLogContext.Bound(_folder, "p.1");
        using (Logger.BeginScope(parent))
        {
            Logger.AgentRouterFault("router-fault", "boom");
            using (Logger.BeginScope("an unrelated scope"))
            using (Logger.BeginScope(child))
            using (Logger.BeginScope("another one"))
            {
                Logger.LoopStopped("Bash", 3, 3, "glm");
            }

            Logger.StartupNote("after");
        }

        Assert.Equal(["agent-route", "startup-note"], Lines("p").Select(l => l.GetProperty("kind").GetString()));
        Assert.Equal("loop", Single("p.1").GetProperty("kind").GetString());
    }

    [Fact]
    public async Task ParallelChildren_EachWriteOnlyTheirOwnLines()
    {
        using var first = SessionLogContext.Bound(_folder, "p.1");
        using var second = SessionLogContext.Bound(_folder, "p.2");

        async Task RunChild(SessionLogContext context, string tool)
        {
            using var scope = Logger.BeginScope(context);
            for (var i = 0; i < 50; i++)
            {
                await Task.Yield();
                Logger.LoopStopped(tool, i, 50, null);
            }
        }

        await Task.WhenAll(Task.Run(() => RunChild(first, "first")), Task.Run(() => RunChild(second, "second")));

        Assert.All(Lines("p.1"), l => Assert.Equal("first", l.GetProperty("tool").GetString()));
        Assert.All(Lines("p.2"), l => Assert.Equal("second", l.GetProperty("tool").GetString()));
        Assert.Equal(50, Lines("p.1").Length);
        Assert.Equal(50, Lines("p.2").Length);
    }

    [Fact]
    public void Values_MapToJson_ByType()
    {
        InSession("s1", logger => logger.Log(LogLevel.Information, new EventId(0, "cache"), Pairs(
            ("none", null),
            ("flag", true),
            ("text", "t"),
            ("int", 1),
            ("long", 2L),
            ("byte", (byte)3),
            ("ulong", ulong.MaxValue),
            ("double", 1.5),
            ("float", 2.5f),
            ("decimal", 3.25m),
            ("notANumber", double.NaN),
            ("node", new JsonArray("a", 1)),
            ("enum", LogLevel.Warning),
            ("date", new DateTime(2026, 10, 18, 1, 2, 3, DateTimeKind.Utc)),
            ("offset", new DateTimeOffset(2026, 10, 18, 1, 2, 3, TimeSpan.FromHours(2))),
            ("other", new Uri("https://example.com/a"))), null, (_, _) => ""));

        Assert.EndsWith(
            ""","kind":"cache","none":null,"flag":true,"text":"t","int":1,"long":2,"byte":3,"ulong":18446744073709551615,"double":1.5,"float":2.5,"decimal":3.25,"notANumber":"NaN","node":["a",1],"enum":"Warning","date":"2026-10-18T01:02:03.0000000Z","offset":"2026-10-18T01:02:03.0000000\u002B02:00","other":"https://example.com/a"}""",
            File.ReadAllText(LogPath("s1")).TrimEnd());
    }

    [Fact]
    public void ACallersJsonNode_IsCopied_SoItCanBeLoggedAgain()
    {
        var changed = new JsonArray("tools");

        InSession("s1", logger =>
        {
            logger.CacheMiss("prefix changed", changed);
            logger.CacheMiss("prefix changed", changed);
        });

        Assert.Null(changed.Parent);
        Assert.Equal(2, Lines("s1").Length);
    }

    [Fact]
    public void AFailingWrite_NeverReachesTheCaller()
    {
        // The session folder is a file, so the log cannot be created.
        var blocked = Path.Combine(_folder, "blocked");
        File.WriteAllText(blocked, "");
        using var context = SessionLogContext.Bound(blocked, "s1");
        using var scope = Logger.BeginScope(context);

        Logger.LoopStopped("Bash", 3, 3, "glm");
        Logger.ProviderCall(new ThrowingRecord());
    }

    private static List<KeyValuePair<string, object?>> Pairs(params (string Key, object? Value)[] pairs) =>
        pairs.Select(p => new KeyValuePair<string, object?>(p.Key, p.Value)).ToList();

    private sealed record ProviderCallRecordStub(string Text) : IDiagnosticFields
    {
        public JsonObject ToJsonObject() => new() { ["text"] = Text };
    }

    private sealed record ThrowingRecord : IDiagnosticFields
    {
        public JsonObject ToJsonObject() => throw new InvalidOperationException("record");
    }
}
