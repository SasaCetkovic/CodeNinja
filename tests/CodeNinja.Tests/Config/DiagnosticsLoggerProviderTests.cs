using System.Text.Json;
using System.Text.Json.Nodes;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Mcp;
using CodeNinja.Session;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Tests.Config;

/// <summary>
/// <see cref="DiagnosticsLoggerProvider"/> and <see cref="DiagnosticsLogging.CreateFactory"/>: a <see cref="DiagnosticEvents"/>
/// event becomes one diagnostics line whose kind is the event name and whose fields are the template's, in order; a
/// record reaches the sink as itself and a <see cref="JsonObject"/> as its fields; the envelope's names and
/// <c>{OriginalFormat}</c> are never fields; an entry without an event name writes nothing but still reaches a forwarded
/// factory; values map to JSON by type; and a failing sink never reaches the caller.
/// </summary>
public sealed class DiagnosticsLoggerProviderTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("cn-diagnostics-logger-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static JsonElement Single(DiagnosticsLog log) => JsonDocument.Parse(Assert.Single(File.ReadAllLines(log.FilePath))).RootElement;

    private static ILogger Logger(IDiagnosticsSink sink, ILoggerFactory? forwardTo = null) =>
        DiagnosticsLogging.CreateFactory(sink, forwardTo).CreateLogger("test");

    [Fact]
    public void TypedFields_FollowTheEnvelope_InTemplateOrder_WithNumbersAsNumbers()
    {
        using var log = new DiagnosticsLog(_folder, "s1");

        Logger(log).LoopStopped("Bash", 3, 3, "glm");

        var root = Single(log);
        Assert.Equal(["ts", "session", "kind", "tool", "count", "limit", "profile"], root.EnumerateObject().Select(p => p.Name));
        Assert.Equal("loop", root.GetProperty("kind").GetString());
        Assert.Equal("s1", root.GetProperty("session").GetString());
        Assert.Equal(JsonValueKind.Number, root.GetProperty("count").ValueKind);
        Assert.EndsWith(""","kind":"loop","tool":"Bash","count":3,"limit":3,"profile":"glm"}""", File.ReadAllText(log.FilePath).TrimEnd());
    }

    [Fact]
    public void ANullTypedField_IsWrittenAsNull()
    {
        using var log = new DiagnosticsLog(_folder, "s1");

        Logger(log).LoopStopped("Bash", 3, 3, null);

        Assert.Equal(JsonValueKind.Null, Single(log).GetProperty("profile").ValueKind);
    }

    [Fact]
    public void ARecordEvent_ReachesTheSinkAsTheSameRecord_AndWritesItsOwnFields()
    {
        var sink = new CapturingSink();
        var record = new McpStderrDiagnostic("srv");

        Logger(sink).McpServerStderr(record);

        var (kind, fields) = Assert.Single(sink.Events);
        Assert.Equal("mcp", kind);
        Assert.Same(record, fields);

        using var log = new DiagnosticsLog(_folder, "s1");
        Logger(log).McpServerStderr(record);
        Assert.EndsWith(""","kind":"mcp","server":"srv","reason":"server-stderr"}""", File.ReadAllText(log.FilePath).TrimEnd());
    }

    [Fact]
    public void RecordsThroughALogger_KeepTheRoutersStderrDeduplication()
    {
        var router = new Repl.McpDiagnosticRouter(new BufferedDiagnostics());
        var logger = Logger(router);
        using var log = new DiagnosticsLog(_folder, "s1");
        router.Bind(log);

        logger.McpServerStderr(new McpStderrDiagnostic("srv"));
        logger.McpServerStderr(new McpStderrDiagnostic("srv"));

        Assert.Single(File.ReadAllLines(log.FilePath));
        Assert.Equal(2, router.StderrRecordsSeen);
    }

    [Fact]
    public void AJsonObjectEvent_WritesItsPropertiesTopLevel_InOrder_KeepingNulls()
    {
        using var log = new DiagnosticsLog(_folder, "s1");
        var fields = new JsonObject { ["zeta"] = 1, ["alpha"] = "a", ["none"] = null };

        Logger(log).Log(LogLevel.Information, new EventId(0, "custom"), Pairs(("fields", fields)), null, (_, _) => "");

        var root = Single(log);
        Assert.Equal(["ts", "session", "kind", "zeta", "alpha", "none"], root.EnumerateObject().Select(p => p.Name));
        Assert.Equal("custom", root.GetProperty("kind").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("none").ValueKind);
    }

    [Fact]
    public void TheEnvelopeNames_AndTheOriginalFormat_AreNeverFields()
    {
        using var log = new DiagnosticsLog(_folder, "s1");

        Logger(log).Log(LogLevel.Warning, new EventId(0, "custom"),
            Pairs(("ts", "earlier"), ("session", "other"), ("kind", "other"), ("value", 1), ("{OriginalFormat}", "{ts} {session} {kind} {value}")),
            null, (_, _) => "");

        var root = Single(log);
        Assert.Equal(["ts", "session", "kind", "value"], root.EnumerateObject().Select(p => p.Name));
        Assert.Equal("s1", root.GetProperty("session").GetString());
        Assert.Equal("custom", root.GetProperty("kind").GetString());
        Assert.NotEqual("earlier", root.GetProperty("ts").GetString());
    }

    [Fact]
    public void AnUnnamedEntry_WritesNoLine_ButReachesTheForwardedFactory()
    {
        var sink = new CapturingSink();
        var forwarded = new RecordingProvider();
        using var container = LoggerFactory.Create(builder => builder.AddProvider(forwarded));

        Logger(sink, container).LogInformation("x");

        Assert.Empty(sink.Events);
        var entry = Assert.Single(forwarded.Entries);
        Assert.Null(entry.EventId.Name);
        Assert.Equal("test", entry.Category);
    }

    [Fact]
    public void ANamedEvent_ReachesTheSinkAndTheForwardedFactory_WithTheSamePairs()
    {
        var sink = new CapturingSink();
        var forwarded = new RecordingProvider();
        using var container = LoggerFactory.Create(builder => builder.AddProvider(forwarded));

        Logger(sink, container).LoopStopped("Bash", 3, 3, "glm");

        Assert.Equal("loop", Assert.Single(sink.Events).Kind);
        var entry = Assert.Single(forwarded.Entries);
        Assert.Equal("loop", entry.EventId.Name);
        Assert.Equal(["tool", "count", "limit", "profile", "{OriginalFormat}"], entry.Pairs.Select(p => p.Key));
        Assert.Equal(["Bash", 3, 3, "glm"], entry.Pairs.Take(4).Select(p => p.Value));
    }

    [Fact]
    public void EveryLevelButNone_IsEnabled()
    {
        var logger = Logger(new CapturingSink());

        Assert.All(Enum.GetValues<LogLevel>().Where(l => l != LogLevel.None), level => Assert.True(logger.IsEnabled(level)));
        Assert.False(logger.IsEnabled(LogLevel.None));
    }

    [Fact]
    public void Values_MapToJson_ByType()
    {
        using var log = new DiagnosticsLog(_folder, "s1");

        Logger(log).Log(LogLevel.Information, new EventId(0, "custom"), Pairs(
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
            ("other", new Uri("https://example.com/a"))), null, (_, _) => "");

        var line = File.ReadAllText(log.FilePath).TrimEnd();
        Assert.EndsWith(
            ""","kind":"custom","none":null,"flag":true,"text":"t","int":1,"long":2,"byte":3,"ulong":18446744073709551615,"double":1.5,"float":2.5,"decimal":3.25,"notANumber":"NaN","node":["a",1],"enum":"Warning","date":"2026-10-18T01:02:03.0000000Z","offset":"2026-10-18T01:02:03.0000000\u002B02:00","other":"https://example.com/a"}""",
            line);
    }

    [Fact]
    public void AFailingSink_NeverReachesTheCaller()
    {
        var logger = Logger(new ThrowingSink());

        logger.LoopStopped("Bash", 3, 3, "glm");
        logger.McpServerStderr(new McpStderrDiagnostic("srv"));
    }

    [Fact]
    public void AFailingForwardedProvider_NeverReachesTheCaller_AndTheLineIsStillWritten()
    {
        using var log = new DiagnosticsLog(_folder, "s1");
        using var container = LoggerFactory.Create(builder => builder.AddProvider(new ThrowingProvider()));

        Logger(log, container).LoopStopped("Bash", 3, 3, "glm");

        Assert.Equal("loop", Single(log).GetProperty("kind").GetString());
    }

    [Fact]
    public void AForwardedFactoryWhoseCreateLoggerThrows_NeverReachesTheCaller_AndTheLineIsStillWritten()
    {
        using var log = new DiagnosticsLog(_folder, "s1");

        Logger(log, new ThrowingFactory()).LoopStopped("Bash", 3, 3, "glm");

        Assert.Equal("loop", Single(log).GetProperty("kind").GetString());
    }

    [Fact]
    public void ACallersJsonNode_IsCopied_SoItCanBeLoggedAgain()
    {
        using var log = new DiagnosticsLog(_folder, "s1");
        var changed = new JsonArray("tools");

        Logger(log).CacheMiss("prefix changed", changed);
        Logger(log).CacheMiss("prefix changed", changed);

        Assert.Null(changed.Parent);
        Assert.Equal(2, File.ReadAllLines(log.FilePath).Length);
    }

    private static List<KeyValuePair<string, object?>> Pairs(params (string Key, object? Value)[] pairs) =>
        pairs.Select(p => new KeyValuePair<string, object?>(p.Key, p.Value)).ToList();

    private sealed class CapturingSink : IDiagnosticsSink
    {
        public List<(string Kind, object Fields)> Events { get; } = [];
        public void Write(string kind, JsonObject fields) => Events.Add((kind, fields));
        public void Write(string kind, IDiagnosticFields fields) => Events.Add((kind, fields));
    }

    private sealed class ThrowingSink : IDiagnosticsSink
    {
        public void Write(string kind, JsonObject fields) => throw new IOException("disk full");
        public void Write(string kind, IDiagnosticFields fields) => throw new IOException("disk full");
    }

    internal sealed record Entry(string Category, EventId EventId, IReadOnlyList<KeyValuePair<string, object?>> Pairs);

    /// <summary>Records every entry its loggers receive, with the state's pairs.</summary>
    internal sealed class RecordingProvider : ILoggerProvider
    {
        private readonly List<Entry> _entries = [];

        public IReadOnlyList<Entry> Entries
        {
            get
            {
                lock (_entries) return _entries.ToList();
            }
        }

        public ILogger CreateLogger(string categoryName) => new RecordingLogger(this, categoryName);
        public void Dispose() { }

        private sealed class RecordingLogger(RecordingProvider owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                var pairs = state as IEnumerable<KeyValuePair<string, object?>> ?? [];
                lock (owner._entries) owner._entries.Add(new Entry(category, eventId, pairs.ToList()));
            }
        }
    }

    private sealed class ThrowingFactory : ILoggerFactory
    {
        public ILogger CreateLogger(string categoryName) => throw new InvalidOperationException("create");
        public void AddProvider(ILoggerProvider provider) { }
        public void Dispose() { }
    }

    private sealed class ThrowingProvider : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new ThrowingLogger();
        public void Dispose() { }

        private sealed class ThrowingLogger : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => throw new InvalidOperationException("scope");
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                throw new InvalidOperationException("log");
        }
    }
}
