using System.Text.Json;
using CodeNinja.Exceptions;
using CodeNinja.Session;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Session;

/// <summary>
/// The session file: lazy creation, round trip, torn-tail repair, corruption, exclusive use, events, the baseline tree,
/// finding the latest session, and the reasoning stripper applied on replay.
/// </summary>
public sealed class SessionStoreTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "cn-store-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }

    private static readonly PrefixHashes Hashes = PrefixHashes.Compute([], new PrefixParts("variant", "instructions"));

    private SessionStore NewStore() => NewStoreWithBaseline(null);

    private static readonly string Tree = new('a', 40);

    private SessionStore NewStoreWithBaseline(string? baselineTree)
    {
        string sessionId = Guid.CreateVersion7().ToString();
        return SessionStore.Create(_folder, sessionId, () => new SessionHeader(sessionId, "/repo", "p", Hashes), baselineTree);
    }

    private static ChatMessage ReasoningAssistant(string callId, string origin = "deepseek|deepseek-flash|chat-completions") =>
        new(ChatRole.Assistant,
        [
            new TextReasoningContent("thinking hard") { ProtectedData = "opaque-blob" },
            new TextContent("let me look"),
            new FunctionCallContent(callId, "Read", new Dictionary<string, object?> { ["file_path"] = "/repo/a.cs" })
        ])
        {
            MessageId = "msg_1",
            AdditionalProperties = new AdditionalPropertiesDictionary { ["cn.origin"] = origin }
        };

    private static ChatMessage ToolResult(string callId, string result = "file contents") =>
        new(ChatRole.Tool, [new FunctionResultContent(callId, result)]);

    private static string Json(ChatMessage message) => JsonSerializer.Serialize(message, AIJsonUtilities.DefaultOptions);

    private static string Kind(string line)
    {
        using var doc = JsonDocument.Parse(line);
        return doc.RootElement.TryGetProperty("kind", out var kind) ? kind.GetString()! : doc.RootElement.GetProperty("t").GetString()!;
    }

    /// <summary>
    /// An interactive claude child's header records its Claude Code session id as <c>claudeSessionId</c>, which a load
    /// reads back; other headers have none.
    /// </summary>
    [Theory]
    [InlineData("0193a0e2-5c7b-4d1e-9f00-000000000001")]
    [InlineData(null)]
    public void Header_RoundTripsTheClaudeSessionId(string? claudeSessionId)
    {
        string id = Guid.CreateVersion7() + ".1";
        string path;
        using (var store = SessionStore.Create(_folder, id, () => new SessionHeader(id, "/repo", "claude", Hashes, "parent", "spawn", claudeSessionId)))
        {
            store.Initialize();
            path = store.FilePath;
        }

        using (var header = JsonDocument.Parse(File.ReadLines(path).First()))
        {
            Assert.Equal(claudeSessionId, header.RootElement.TryGetProperty("claudeSessionId", out var written) ? written.GetString() : null);
        }

        var opened = SessionStore.Open(path);
        using (opened.Store)
        {
            Assert.Equal(claudeSessionId, opened.Session.Header.ClaudeSessionId);
        }
    }

    [Fact]
    public void Open_RoundTripsUnitsWithReasoningCallsResultsAndOrigin()
    {
        var user = new ChatMessage(ChatRole.User, "hi");
        var assistant = ReasoningAssistant("call_1");
        var tool = ToolResult("call_1");
        var final = new ChatMessage(ChatRole.Assistant, [new TextReasoningContent("done thinking"), new TextContent("answer")]);

        string path;
        using (var store = NewStore())
        {
            // Nothing is written before the first commit, and restored units are never written again.
            var session = new CodeNinja.Session.Session("/repo", new CodeNinja.Config.Profile(Model: "m"), store: store);
            session.Restore([new UserExchangeUnit(new ChatMessage(ChatRole.User, "restored"))]);
            Assert.False(File.Exists(store.FilePath));
            Assert.False(store.IsCreated);

            session.CommitUserMessage(user);
            session.CommitAssistantExchange(assistant, [tool]);
            session.CommitAssistantExchange(final);
            Assert.Equal(Path.Combine(_folder, store.SessionId + ".jsonl"), store.FilePath);
            path = store.FilePath;
        }
        Assert.Equal(["header", "msg", "msg", "msg", "msg"], File.ReadAllLines(path).Select(Kind));

        var (opened, loaded) = SessionStore.Open(path);
        using (opened)
        {
            Assert.Equal("p", loaded.ProfileName);
            Assert.Equal(Hashes, loaded.Prefix);
            Assert.Equal(3, loaded.Units.Count);
            var messages = loaded.Units.SelectMany(u => u.Messages).ToList();
            Assert.Equal([Json(user), Json(assistant), Json(tool), Json(final)], messages.Select(Json));

            var reasoning = Assert.IsType<TextReasoningContent>(messages[1].Contents[0]);
            Assert.Equal("thinking hard", reasoning.Text);
            Assert.Equal("opaque-blob", reasoning.ProtectedData);
            Assert.Equal("deepseek|deepseek-flash|chat-completions",
                ((JsonElement)messages[1].AdditionalProperties!["cn.origin"]!).GetString());
        }
    }

    [Fact]
    public void FailedHeaderSerialization_DoesNotLeaveASessionAndCanRetry()
    {
        var id = Guid.CreateVersion7().ToString();
        var fail = true;
        // Force a failure after CreateNew has succeeded, without depending on disk quotas.
        using var store = SessionStore.Create(_folder, id, () => new SessionHeader(id, "/repo", "p", fail ? null! : Hashes));
        Assert.Throws<NullReferenceException>(() => store.Initialize());
        Assert.False(store.IsCreated);
        Assert.False(File.Exists(store.FilePath));
        Assert.Null(SessionStore.FindLatest(_folder, null));

        fail = false;
        store.Initialize();
        Assert.True(store.IsCreated);
        Assert.Equal(store.FilePath, SessionStore.FindLatest(_folder, null));
    }

    [Fact]
    public void AppendUnit_ValueWithoutMetadata_ThrowsNotSupportedException_WithoutCorruptingTheFile()
    {
        var assistant = new ChatMessage(ChatRole.Assistant,
        [
            new FunctionCallContent("call_1", "Read", new Dictionary<string, object?> { ["custom"] = new TestJson.Opaque() })
        ]);

        string path;
        using (var store = NewStore())
        {
            Assert.Throws<NotSupportedException>(() => store.AppendUnit(new AssistantExchangeUnit(assistant, [])));
            Assert.False(store.IsCreated);
            Assert.False(File.Exists(store.FilePath));

            store.AppendUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, "hi")));
            Assert.Throws<NotSupportedException>(() => store.AppendUnit(new AssistantExchangeUnit(assistant, [])));
            store.AppendUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, "next")));
            path = store.FilePath;
        }

        var (opened, loaded) = SessionStore.Open(path);
        using (opened)
        {
            Assert.Equal(2, loaded.Units.Count);
        }
    }

    [Fact]
    public void AppendUnit_AcceptedJsonShapedClrValues_NormalizeForPersistenceAndRoundTrip()
    {
        var guid = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e");
        var timestamp = new DateTime(2026, 10, 17, 9, 30, 15, DateTimeKind.Utc);
        var assistant = new ChatMessage(ChatRole.Assistant,
        [
            new TextContent("checking") { AdditionalProperties = new AdditionalPropertiesDictionary { ["seen"] = guid } },
            new FunctionCallContent("call_1", "Read", new Dictionary<string, object?>
            {
                ["file_path"] = "/repo/a.cs",
                ["id"] = guid,
                ["at"] = timestamp,
                ["nums"] = new[] { 1, 2 },
                ["map"] = new Dictionary<int, string> { [1] = "one" },
                ["node"] = new System.Text.Json.Nodes.JsonObject { ["flag"] = true },
                ["none"] = null
            })
            {
                AdditionalProperties = new AdditionalPropertiesDictionary { ["stamp"] = guid }
            }
        ])
        {
            MessageId = "msg_1",
            AdditionalProperties = new AdditionalPropertiesDictionary { ["cn.origin"] = "o", ["id"] = guid }
        };
        var tool = new ChatMessage(ChatRole.Tool,
        [
            new FunctionResultContent("call_1", new Dictionary<string, object?> { ["id"] = guid, ["count"] = 2 })
        ]);

        string path;
        using (var store = NewStore())
        {
            store.AppendUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, "hi")));
            store.AppendUnit(new AssistantExchangeUnit(assistant, [tool]));
            path = store.FilePath;
        }

        var (opened, loaded) = SessionStore.Open(path);
        using (opened)
        {
            Assert.Equal(2, loaded.Units.Count);
            var loadedAssistant = loaded.Units[1].Messages[0];
            Assert.Equal(guid.ToString(), Assert.IsType<JsonElement>(loadedAssistant.AdditionalProperties!["id"]).GetString());
            var loadedText = Assert.IsType<TextContent>(loadedAssistant.Contents[0]);
            Assert.Equal(guid.ToString(), Assert.IsType<JsonElement>(loadedText.AdditionalProperties!["seen"]).GetString());

            var loadedCall = Assert.IsType<FunctionCallContent>(loadedAssistant.Contents[1]);
            Assert.Equal("call_1", loadedCall.CallId);
            Assert.Equal("/repo/a.cs", Assert.IsType<JsonElement>(loadedCall.Arguments!["file_path"]).GetString());
            Assert.Equal(guid.ToString(), Assert.IsType<JsonElement>(loadedCall.Arguments["id"]).GetString());
            Assert.Equal(timestamp, Assert.IsType<JsonElement>(loadedCall.Arguments["at"]).GetDateTime());
            Assert.Equal([1, 2], Assert.IsType<JsonElement>(loadedCall.Arguments["nums"]).EnumerateArray().Select(e => e.GetInt32()).ToArray());
            Assert.Equal("one", Assert.IsType<JsonElement>(loadedCall.Arguments["map"]).GetProperty("1").GetString());
            Assert.True(Assert.IsType<JsonElement>(loadedCall.Arguments["node"]).GetProperty("flag").GetBoolean());
            Assert.Null(loadedCall.Arguments["none"]);
            Assert.Equal(guid.ToString(), Assert.IsType<JsonElement>(loadedCall.AdditionalProperties!["stamp"]).GetString());

            var loadedResult = Assert.IsType<FunctionResultContent>(loaded.Units[1].Messages[1].Contents[0]);
            var resultElement = Assert.IsType<JsonElement>(loadedResult.Result);
            Assert.Equal(guid.ToString(), resultElement.GetProperty("id").GetString());
            Assert.Equal(2, resultElement.GetProperty("count").GetInt32());
        }
    }

    [Theory]
    [InlineData("partial-line")]
    [InlineData("malformed-before-blanks")]
    [InlineData("unanswered-call")]
    public void Open_TornTail_IsDroppedAndFileTruncated_AndAppendingContinues(string tail)
    {
        string path;
        using (var store = NewStore())
        {
            store.AppendUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, "hi")));
            path = store.FilePath;
        }
        long goodLength = new FileInfo(path).Length;
        string Envelope(ChatMessage m) => "{\"t\":\"msg\",\"ts\":\"2026-09-29T00:00:00Z\",\"msg\":" +
            JsonSerializer.Serialize(m, new JsonSerializerOptions(AIJsonUtilities.DefaultOptions) { WriteIndented = false }) + "}\n";
        File.AppendAllText(path, tail switch
        {
            "partial-line" => "{\"t\":\"msg\",\"ts\":\"2026-",
            "malformed-before-blanks" => "{\"t\":\"msg\",\n \t\r\n\n  ",
            _ => Envelope(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c1", "Read"), new FunctionCallContent("c2", "Read")]))
                 + Envelope(ToolResult("c1"))
        });

        var (opened, loaded) = SessionStore.Open(path);
        using (opened)
        {
            Assert.Single(loaded.Units);
            Assert.Equal(goodLength, new FileInfo(path).Length);
            opened.AppendUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, "again")));
        }

        var (reopened, reloaded) = SessionStore.Open(path);
        reopened.Dispose();
        Assert.Equal(["hi", "again"], reloaded.Units.Select(u => u.Messages[0].Text));
    }

    [Fact]
    public void Open_CorruptMiddleLine_ThrowsNamingFileAndLine()
    {
        string path;
        using (var store = NewStore())
        {
            store.AppendUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, "one")));
            store.AppendUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, "two")));
            path = store.FilePath;
        }
        var lines = File.ReadAllLines(path);
        lines[1] = "{not json";
        File.WriteAllLines(path, lines);

        var ex = Assert.Throws<SessionCorruptException>(() => SessionStore.Open(path));
        Assert.Equal(2, ex.LineNumber);
        Assert.Equal(path, ex.FilePath);
    }

    [Theory]
    [InlineData("duplicate-call", 5)]
    [InlineData("duplicate-result", 6)]
    [InlineData("unknown-result", 6)]
    [InlineData("missing-result", 7)]
    [InlineData("malformed-event", 5)]
    [InlineData("malformed-message", 5)]
    [InlineData("invalid-mode", 5)]
    [InlineData("invalid-baseline", 5)]
    [InlineData("ambiguous-record", 5)]
    [InlineData("torn", null)]
    public void RecoveryPreview_StopsBeforeWholeDamagedUnit_WithoutChangingSource(string damage, int? corruptLine)
    {
        string path;
        using (var store = NewStore())
        {
            path = store.FilePath;
            store.AppendUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, "first")));
            store.AppendUnit(new AssistantExchangeUnit(new ChatMessage(ChatRole.Assistant, "answer")));
            store.AppendUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, "next")));
            if (damage.EndsWith("result") || damage == "duplicate-call")
            {
                var calls = new ChatMessage(ChatRole.Assistant,
                    [new FunctionCallContent("x", "Read"), new FunctionCallContent(damage == "duplicate-call" ? "x" : "y", "Read")]);
                var results = new ChatMessage(ChatRole.Tool, [new FunctionResultContent("x", "done")]);
                if (damage != "missing-result")
                {
                    if (damage != "duplicate-call") results.Contents.Add(new FunctionResultContent("y", "done"));
                    if (damage == "duplicate-result") results.Contents.Add(new FunctionResultContent("x", "again"));
                    if (damage == "unknown-result") results.Contents.Add(new FunctionResultContent("unknown", "extra"));
                }
                store.AppendUnit(new AssistantExchangeUnit(calls, [results]));
            }
        }

        if (damage == "torn") File.AppendAllText(path, "{\"t\":");
        if (damage == "malformed-event") File.AppendAllText(path, "{\"t\":\"event\",\"kind\":\"dirs\",\"dirs\":false}\n");
        if (damage == "malformed-message") File.AppendAllText(path, "{\"t\":\"msg\",\"msg\":{\"role\":\"assistant\",\"contents\":[null]}}\n");
        if (damage == "invalid-mode") File.AppendAllText(path, "{\"t\":\"event\",\"kind\":\"mode\",\"mode\":\"bad\"}\n");
        if (damage == "invalid-baseline") File.AppendAllText(path, "{\"t\":\"event\",\"kind\":\"baseline\",\"tree\":42}\n");
        if (damage == "ambiguous-record") File.AppendAllText(path, "{\"t\":\"invalid\",\"t\":\"event\",\"kind\":\"mode\",\"mode\":\"edit\"}\n");
        if (damage != "torn") File.AppendAllText(path, "{\"t\":\"event\",\"kind\":\"profile\",\"name\":\"later\"}\n");
        var original = File.ReadAllBytes(path);
        var expectedLines = File.ReadAllLines(path);
        using (var source = SessionStore.OpenExclusive(path, FileAccess.Read))
        {
            var preview = SessionStore.PreviewRecovery(source, default);
            Assert.Equal(corruptLine, preview.CorruptLine);
            Assert.Equal(5, preview.FirstOmittedLine);
            Assert.Equal(expectedLines.Length, preview.LastLine);
            Assert.Equal(original.Length - expectedLines.Take(4).Sum(l => l.Length + 1), preview.OmittedBytes);
            Assert.Equal(["first", "answer", "next"], preview.Prefix.Units.Select(u => u.Messages[0].Text));
            Assert.Equal("p", preview.Prefix.ProfileName);
        }
        Assert.Equal(original, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData("missing-payload", 6)]
    [InlineData("unprompted-reply", 4)]
    [InlineData("empty-prompt", 4)]
    public void RecoveryPreview_DoesNotReplayThroughAnInvalidExchange(string fault, int corruptLine)
    {
        string path;
        using (var store = NewStore())
        {
            path = store.FilePath;
            store.AppendUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, "first")));
            store.AppendUnit(new AssistantExchangeUnit(new ChatMessage(ChatRole.Assistant, "answer")));
            if (fault == "missing-payload")
            {
                store.AppendUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, "next")));
                store.AppendUnit(new AssistantExchangeUnit(ReasoningAssistant("x"),
                    [new ChatMessage(ChatRole.Tool, [new FunctionResultContent("x", null)])]));
            }
            else if (fault == "empty-prompt")
            {
                store.AppendUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, "  ")));
            }
            store.AppendUnit(new AssistantExchangeUnit(new ChatMessage(ChatRole.Assistant, "must not survive")));
            store.AppendTransitionEvents("later", null);
        }

        var original = File.ReadAllBytes(path);
        using (var source = SessionStore.OpenExclusive(path, FileAccess.Read))
        {
            var preview = SessionStore.PreviewRecovery(source, default);
            Assert.Equal(corruptLine, preview.CorruptLine);
            Assert.Equal(fault == "missing-payload" ? 5 : 4, preview.FirstOmittedLine);
            Assert.Equal("answer", preview.Prefix.Units.OfType<AssistantExchangeUnit>().Single().AssistantMessage.Text);
            Assert.Equal("p", preview.Prefix.ProfileName);
        }
        Assert.Equal(original, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData("io")]
    [InlineData("collision")]
    [InlineData("cancellation")]
    [InlineData("incomplete")]
    [InlineData("grant")]
    [InlineData("goal")]
    public void PublishCopy_FailuresLeaveOriginalIntactAndNoPartialSession(string failure)
    {
        string path;
        using (var store = NewStore())
        {
            path = store.FilePath;
            store.AppendUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, "original")));
        }

        var original = File.ReadAllBytes(path);
        var id = failure == "collision" ? SessionFiles.IdOf(path) : Guid.CreateVersion7().ToString();
        var header = new SessionHeader(id, "/repo", "p", Hashes);
        using var cts = new CancellationTokenSource();
        var error = Record.Exception(() => SessionStore.PublishCopy(_folder, header, null,
            [new UserExchangeUnit(new ChatMessage(ChatRole.User, "copy")),
             new AssistantExchangeUnit(failure == "incomplete" ? ReasoningAssistant("missing") : new ChatMessage(ChatRole.Assistant, "valid"))],
            staging =>
            {
                staging.AppendModeEvent("ask");
                Assert.Equal(path, Assert.Single(SessionStore.ListRecent(_folder, null, 10)).FilePath);
                if (failure == "io") throw new IOException("simulated full disk");
                if (failure == "cancellation") cts.Cancel();
                if (failure == "grant") staging.AppendDirsEvent(["/other"]);
                if (failure == "goal") staging.AppendGoalEvent("old goal", null);
            }, cts.Token));
        Assert.NotNull(error);
        switch (failure)
        {
            case "cancellation": Assert.IsType<OperationCanceledException>(error); break;
            case "incomplete": Assert.IsType<SessionCorruptException>(error); break;
            case "grant" or "goal": Assert.IsType<InvalidDataException>(error); break;
            default: Assert.IsType<IOException>(error); break;
        }
        Assert.Equal(path, Assert.Single(Directory.GetFiles(_folder)));
        Assert.Equal(original, File.ReadAllBytes(path));
    }

    [Fact]
    public void PublishCopy_HoldsExclusiveLockAndCanContinueAtTheEnd()
    {
        string id = Guid.CreateVersion7().ToString();
        var path = SessionStore.PathFor(_folder, id);
        var (store, session) = SessionStore.PublishCopy(_folder, new SessionHeader(id, "/repo", "p", Hashes), Tree,
            [new UserExchangeUnit(new ChatMessage(ChatRole.User, "first")), new AssistantExchangeUnit(ReasoningAssistant("x"), [ToolResult("x")])],
            s => s.AppendModeEvent("ask"), default);
        using (store)
        {
            Assert.True(session.PendingCopy);
            Assert.Equal(path, session.FilePath);
            Assert.Equal(path, store.FilePath);
            Assert.Equal(Tree, store.BaselineTree);
            Assert.Throws<SessionInUseException>(() => SessionStore.Open(path));
            store.AppendUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, "next")));
        }
        Assert.Equal(path, Assert.Single(Directory.GetFiles(_folder)));
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        var reopened = SessionStore.Open(path);
        using (reopened.Store)
        {
            Assert.False(reopened.Session.PendingCopy);
            Assert.Equal(["first", "let me look", "next"], reopened.Session.Units.Select(u => u.Messages[0].Text));
        }
    }

    [Fact]
    public void OwnedSnapshot_LeavesExclusiveLockAndAppendPositionIntact()
    {
        using var store = NewStore();
        Assert.Throws<InvalidOperationException>(store.ReadOwnedSnapshot);
        Assert.False(File.Exists(store.FilePath));

        byte[] before;
        using (store.BeginTurn())
        {
            store.AppendUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, "first")));
            before = store.ReadOwnedSnapshot();
            Assert.Throws<SessionInUseException>(() => SessionStore.Open(store.FilePath));
            store.AppendUnit(new AssistantExchangeUnit(new ChatMessage(ChatRole.Assistant, "second"), []));
        }
        var after = store.ReadOwnedSnapshot();
        store.Dispose();

        Assert.Throws<ObjectDisposedException>(store.ReadOwnedSnapshot);
        Assert.NotEmpty(before);
        Assert.True(after.Length > before.Length);
        Assert.Equal(before, after[..before.Length]);
        Assert.Equal(after, File.ReadAllBytes(store.FilePath));
        Assert.Equal(["first", "second"], SessionFiles.Transcript(store.FilePath).Select(m => m.Text));
    }

    [Fact]
    public void Open_WhileHeldByAnotherStore_ThrowsInUse()
    {
        using var store = NewStore();
        store.AppendUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, "hi")));

        Assert.Throws<SessionInUseException>(() => SessionStore.Open(store.FilePath));

        store.Dispose();
        var (opened, _) = SessionStore.Open(store.FilePath);
        using (opened)
        {
            Assert.Throws<SessionInUseException>(() => SessionStore.Open(store.FilePath));
        }
    }

    [Fact]
    public void Events_AreAppendedInOrder_AndTheLatestProfilePrefixAndKnownModeWinOnOpen()
    {
        var newer = PrefixHashes.Compute([], new PrefixParts("variant", "changed"));
        string path;
        using (var store = NewStore())
        {
            // The first event creates the file right after the header.
            store.AppendModeEvent("plan");
            store.AppendUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, "hi")));
            store.AppendTransitionEvents(null, null);
            store.AppendTransitionEvents("q", newer);
            store.AppendPlanAcceptedEvent(".agents/plans/x.md");
            store.AppendModeEvent("edit");
            store.AppendModeEvent("foo");
            store.AppendTransitionEvents("r", null);
            path = store.FilePath;
        }

        Assert.Equal(["header", "mode", "msg", "profile", "prefix", "planAccepted", "mode", "mode", "profile"],
            File.ReadAllLines(path).Select(Kind));
        var (opened, loaded) = SessionStore.Open(path);
        opened.Dispose();
        Assert.Equal("p", loaded.Header.Profile);
        Assert.Equal("r", loaded.ProfileName);
        Assert.Equal(newer, loaded.Prefix);
        Assert.Equal("edit", loaded.Mode);
        Assert.Single(loaded.Units);

        string other;
        using (var store = NewStore())
        {
            store.AppendUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, "hi")));
            other = store.FilePath;
        }
        var (opened2, loaded2) = SessionStore.Open(other);
        opened2.Dispose();
        Assert.Null(loaded2.Mode);
        Assert.Equal("p", loaded2.ProfileName);
    }

    [Fact]
    public void GoalEvents_RecordSetAndEnd_AndTheLatestWinsOnOpen()
    {
        string path;
        using (var store = NewStore())
        {
            store.AppendGoalEvent("tests pass", null);
            store.AppendUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, "hi")));
            store.AppendGoalEvent("lint is clean", null);
            path = store.FilePath;
        }

        var lines = File.ReadAllLines(path);
        Assert.Equal(["header", "goal", "msg", "goal"], lines.Select(Kind));
        using (var set = JsonDocument.Parse(lines[1]))
        {
            Assert.Equal("event", set.RootElement.GetProperty("t").GetString());
            Assert.Equal("tests pass", set.RootElement.GetProperty("condition").GetString());
            Assert.False(set.RootElement.TryGetProperty("outcome", out _));
        }

        var (opened, loaded) = SessionStore.Open(path);
        using (opened)
        {
            Assert.Equal("lint is clean", loaded.Goal);
            opened.AppendGoalEvent(null, "achieved");
        }

        using (var end = JsonDocument.Parse(File.ReadAllLines(path)[^1]))
        {
            Assert.Equal(JsonValueKind.Null, end.RootElement.GetProperty("condition").ValueKind);
            Assert.Equal("achieved", end.RootElement.GetProperty("outcome").GetString());
        }

        var (reopened, reloaded) = SessionStore.Open(path);
        reopened.Dispose();
        Assert.Null(reloaded.Goal);

        string none;
        using (var store = NewStore())
        {
            store.AppendUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, "hi")));
            none = store.FilePath;
        }
        var (opened2, loaded2) = SessionStore.Open(none);
        opened2.Dispose();
        Assert.Null(loaded2.Goal);

        using var invalid = NewStore();
        Assert.Throws<ArgumentException>(() => invalid.AppendGoalEvent(" ", null));
        Assert.Throws<ArgumentNullException>(() => invalid.AppendGoalEvent(null, null));
    }

    [Theory]
    [InlineData("{\"t\":\"event\",\"ts\":\"2026-10-15T00:00:00Z\",\"kind\":\"goal\"}")]
    [InlineData("{\"t\":\"event\",\"ts\":\"2026-10-15T00:00:00Z\",\"kind\":\"goal\",\"condition\":42}")]
    [InlineData("{\"t\":\"event\",\"ts\":\"2026-10-15T00:00:00Z\",\"kind\":\"goal\",\"condition\":{\"text\":\"x\"}}")]
    public void AGoalEventWithoutAStringOrNullCondition_IsCorrupt(string line)
    {
        string path;
        using (var store = NewStore())
        {
            store.AppendUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, "hi")));
            path = store.FilePath;
        }
        File.AppendAllText(path, line + "\n");
        File.AppendAllText(path, "{\"t\":\"event\",\"ts\":\"2026-10-15T00:00:00Z\",\"kind\":\"mode\",\"mode\":\"ask\"}\n");

        var ex = Assert.Throws<SessionCorruptException>(() => SessionStore.Open(path));
        Assert.Equal(3, ex.LineNumber);
        Assert.Contains("invalid event", ex.Message);
    }

    [Fact]
    public void Baseline_IsWrittenOnceRightAfterTheHeader_AndTheFirstValidTreeLoads()
    {
        Assert.Throws<ArgumentException>(() => NewStoreWithBaseline("abc"));
        Assert.Throws<ArgumentException>(() => NewStoreWithBaseline(new string('A', 40)));
        string path;
        using (var store = NewStore())
        {
            // Set before the first write (null clears it); only a tree id is accepted.
            store.SetBaselineTree(new string('b', 40));
            store.SetBaselineTree(null);
            Assert.Throws<ArgumentException>(() => store.SetBaselineTree("not-a-tree"));
            store.SetBaselineTree(Tree);
            Assert.False(File.Exists(store.FilePath));

            store.AppendModeEvent("edit");
            string[] created = System.Text.Encoding.UTF8.GetString(store.ReadOwnedSnapshot()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(["header", "baseline", "mode"], created.Select(Kind));
            using (var baseline = JsonDocument.Parse(created[1]))
                Assert.Equal(Tree, baseline.RootElement.GetProperty("tree").GetString());

            // Once written it is fixed and never written again.
            Assert.Throws<InvalidOperationException>(() => store.SetBaselineTree(null));
            store.AppendUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, "hi")));
            path = store.FilePath;
        }

        var (opened, loaded) = SessionStore.Open(path);
        using (opened)
        {
            Assert.Equal(Tree, loaded.BaselineTree);
            Assert.Equal(Tree, opened.BaselineTree);
            Assert.Throws<InvalidOperationException>(() => opened.SetBaselineTree(new string('b', 40)));
            opened.AppendUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, "again")));
        }
        Assert.Single(File.ReadAllLines(path), line => line.Contains("\"kind\":\"baseline\""));

        // Without one none is written; on load the first valid tree id wins, and a baseline without a tree is corrupt.
        string sha256 = new('b', 64);
        string bare;
        using (var store = NewStore())
        {
            store.AppendUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, "hi")));
            bare = store.FilePath;
        }
        Assert.DoesNotContain(File.ReadAllLines(bare), line => line.Contains("baseline"));
        string Event(string tree) => "{\"t\":\"event\",\"ts\":\"2026-10-04T00:00:00Z\",\"kind\":\"baseline\"" + tree + "}\n";
        File.AppendAllText(bare, Event(",\"tree\":\"" + new string('A', 40) + "\"") + Event(",\"tree\":\"abc\"") + Event(",\"tree\":null")
            + Event(",\"tree\":42") + Event(",\"tree\":\"" + sha256 + "\"") + Event(",\"tree\":\"" + Tree + "\""));
        var (reopened, reloaded) = SessionStore.Open(bare);
        reopened.Dispose();
        Assert.Equal(sha256, reloaded.BaselineTree);
        Assert.Single(reloaded.Units);
        File.AppendAllText(bare, Event("") + "{\"t\":\"event\",\"ts\":\"2026-10-04T00:00:00Z\",\"kind\":\"mode\",\"mode\":\"edit\"}\n");
        Assert.Throws<SessionCorruptException>(() => SessionStore.Open(bare));
    }

    [Fact]
    public void FindLatest_PicksNewestWrite_ExcludingLogsChildrenAndCurrent()
    {
        Assert.Null(SessionStore.FindLatest(_folder, null));
        Directory.CreateDirectory(_folder);

        string older = Guid.CreateVersion7().ToString();
        string newer = Guid.CreateVersion7().ToString();
        string current = Guid.CreateVersion7().ToString();
        var t0 = DateTime.UtcNow.AddMinutes(-10);

        void Touch(string name, DateTime time)
        {
            string p = Path.Combine(_folder, name);
            File.WriteAllText(p, "x");
            File.SetLastWriteTimeUtc(p, time);
        }

        // "older" has the lower id but the newer write time: write time wins.
        Touch(newer + ".jsonl", t0);
        Touch(older + ".jsonl", t0.AddMinutes(1));
        Touch(current + ".jsonl", t0.AddMinutes(5));
        Touch(older + ".log.jsonl", t0.AddMinutes(6));
        Touch(older + ".1.jsonl", t0.AddMinutes(7));
        Touch("notes.jsonl", t0.AddMinutes(8));

        Assert.Equal(Path.Combine(_folder, older + ".jsonl"), SessionStore.FindLatest(_folder, current));
        Assert.Equal(Path.Combine(_folder, current + ".jsonl"), SessionStore.FindLatest(_folder, null));

        // Ties are broken by the higher id.
        File.SetLastWriteTimeUtc(Path.Combine(_folder, newer + ".jsonl"), t0.AddMinutes(1));
        string higher = string.CompareOrdinal(newer, older) > 0 ? newer : older;
        Assert.Equal(Path.Combine(_folder, higher + ".jsonl"), SessionStore.FindLatest(_folder, current));
    }

    [Fact]
    public void ReasoningStripper_AppliesAd3Rules()
    {
        var message = ReasoningAssistant("c", origin: "deepseek|deepseek-flash|chat-completions");

        Assert.Same(message, ReasoningStripper.Strip(message, "deepseek|deepseek-flash|chat-completions"));

        // Same (model, protocol), other provider: Text kept, ProtectedData removed.
        var providerOnly = ReasoningStripper.Strip(message, "fireworks|deepseek-flash|chat-completions");
        var r = Assert.IsType<TextReasoningContent>(providerOnly.Contents[0]);
        Assert.Equal("thinking hard", r.Text);
        Assert.Null(r.ProtectedData);

        // Other model: both removed, so the now-empty reasoning item is dropped.
        var otherModel = ReasoningStripper.Strip(message, "deepseek|other|chat-completions");
        Assert.Empty(otherModel.Contents.OfType<TextReasoningContent>());
        Assert.Equal(2, otherModel.Contents.Count);
        Assert.Equal("msg_1", otherModel.MessageId);
        Assert.Equal("deepseek|deepseek-flash|chat-completions", otherModel.AdditionalProperties!["cn.origin"]);

        // The original is untouched.
        Assert.Equal("opaque-blob", ((TextReasoningContent)message.Contents[0]).ProtectedData);
    }

    [Fact]
    public void DirsEvents_RoundTripLatestList_TrackAnnouncement_AndRejectCorruptPayloads()
    {
        string path;
        using (var store = NewStore())
        {
            path = store.FilePath;
            store.AppendDirsEvent(["/tmp/a", "/tmp/b"]);
            store.AppendUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, "hi")));
        }

        var opened = SessionStore.Open(path);
        using (opened.Store)
        {
            Assert.Equal(["/tmp/a", "/tmp/b"], opened.Session.AdditionalDirectories);
            Assert.True(opened.Session.DirsAnnounced);

            // A dirs event with no subsequent user message loads as unannounced.
            opened.Store.AppendDirsEvent(["/tmp/b"]);
        }

        opened = SessionStore.Open(path);
        using (opened.Store)
        {
            Assert.Equal(["/tmp/b"], opened.Session.AdditionalDirectories);
            Assert.False(opened.Session.DirsAnnounced);

            // Clearing all dirs writes an empty array.
            opened.Store.AppendDirsEvent([]);
        }

        opened = SessionStore.Open(path);
        using (opened.Store)
        {
            Assert.Empty(opened.Session.AdditionalDirectories!);
            Assert.False(opened.Session.DirsAnnounced);
        }

        File.AppendAllText(path, """{"t":"event","ts":"2026-01-01T00:00:00Z","kind":"dirs","dirs":"not-an-array"}""" + "\n");
        Assert.Throws<SessionCorruptException>(() => SessionStore.Open(path));
    }
}
