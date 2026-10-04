using System.Text.Json;
using CodeNinja.Session;
using CodeNinja.Tests.Cli;
using Microsoft.Extensions.AI;
using Xunit;

namespace CodeNinja.Tests.Session;

public sealed class SessionStoreTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "cn-store-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }

    private static readonly PrefixHashes Hashes = PrefixHashes.Compute([], "variant", "instructions");

    private SessionStore NewStore(string? id = null, string profile = "p")
    {
        string sessionId = id ?? Guid.CreateVersion7().ToString();
        return SessionStore.Create(_folder, sessionId, () => new SessionHeader(sessionId, "/repo", profile, Hashes));
    }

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

    [Fact]
    public void Create_IsLazy_AndWritesHeaderThenOneMsgLinePerMessage()
    {
        using var store = NewStore();
        Assert.False(File.Exists(store.FilePath));
        Assert.False(store.IsCreated);

        store.AppendUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, "hi")));
        store.AppendUnit(new AssistantExchangeUnit(ReasoningAssistant("call_1"), [ToolResult("call_1")]));

        Assert.True(store.IsCreated);
        Assert.Equal(Path.Combine(_folder, store.SessionId + ".jsonl"), store.FilePath);

        string[] lines = ReadShared(store.FilePath).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(4, lines.Length);

        using var header = JsonDocument.Parse(lines[0]);
        var h = header.RootElement;
        Assert.Equal("header", h.GetProperty("t").GetString());
        Assert.True(DateTime.TryParse(h.GetProperty("ts").GetString(), out _));
        Assert.Equal("codeninja.session", h.GetProperty("schema").GetString());
        Assert.Equal(1, h.GetProperty("version").GetInt32());
        Assert.Equal(store.SessionId, h.GetProperty("sessionId").GetString());
        Assert.Equal("/repo", h.GetProperty("cwd").GetString());
        Assert.Equal("p", h.GetProperty("profile").GetString());
        Assert.False(h.TryGetProperty("parentId", out _));
        Assert.False(h.TryGetProperty("spawnCallId", out _));
        var prefix = h.GetProperty("prefix");
        Assert.Equal(
            ["tools", "variant", "projectRoot", "typePrompt", "instructions", "catalog", "repoMap"],
            prefix.EnumerateObject().Select(p => p.Name));
        Assert.Equal(PrefixHashes.Hash(""), prefix.GetProperty("repoMap").GetString());

        foreach (var line in lines.Skip(1))
        {
            using var doc = JsonDocument.Parse(line);
            Assert.Equal("msg", doc.RootElement.GetProperty("t").GetString());
            Assert.Equal(JsonValueKind.Object, doc.RootElement.GetProperty("msg").ValueKind);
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
            store.AppendUnit(new UserExchangeUnit(user));
            store.AppendUnit(new AssistantExchangeUnit(assistant, [tool]));
            store.AppendUnit(new AssistantExchangeUnit(final));
            path = store.FilePath;
        }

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
    public void Open_TornPartialLine_IsDroppedAndFileTruncated()
    {
        string path;
        using (var store = NewStore())
        {
            store.AppendUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, "hi")));
            path = store.FilePath;
        }
        long goodLength = new FileInfo(path).Length;
        File.AppendAllText(path, "{\"t\":\"msg\",\"ts\":\"2026-");

        var (opened, loaded) = SessionStore.Open(path);
        opened.Dispose();

        Assert.Single(loaded.Units);
        Assert.Equal(goodLength, new FileInfo(path).Length);
    }

    [Fact]
    public void Open_AssistantWithoutAllResultsAtEof_IsDroppedAndFileTruncated()
    {
        string path;
        using (var store = NewStore())
        {
            store.AppendUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, "hi")));
            path = store.FilePath;
        }
        long goodLength = new FileInfo(path).Length;

        var twoCalls = new ChatMessage(ChatRole.Assistant,
        [
            new FunctionCallContent("c1", "Read"),
            new FunctionCallContent("c2", "Read")
        ]);
        string Envelope(ChatMessage m) => "{\"t\":\"msg\",\"ts\":\"2026-09-29T00:00:00Z\",\"msg\":" +
            JsonSerializer.Serialize(m, new JsonSerializerOptions(AIJsonUtilities.DefaultOptions) { WriteIndented = false }) + "}\n";
        File.AppendAllText(path, Envelope(twoCalls) + Envelope(ToolResult("c1")));

        var (opened, loaded) = SessionStore.Open(path);
        using (opened)
        {
            Assert.Single(loaded.Units);
            Assert.Equal(goodLength, new FileInfo(path).Length);

            // Appending after the truncation continues cleanly.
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
        Assert.Contains(path, ex.Message);
        Assert.Contains("line 2", ex.Message);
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
    public void Events_LatestProfileAndPrefixWin()
    {
        string path;
        var newer = Hashes with { Instructions = PrefixHashes.Hash("changed") };
        using (var store = NewStore())
        {
            store.AppendUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, "hi")));
            store.AppendProfileEvent("q");
            store.AppendPrefixEvent(newer);
            store.AppendProfileEvent("r");
            path = store.FilePath;
        }

        var lines = File.ReadAllLines(path);
        using (var doc = JsonDocument.Parse(lines[2]))
        {
            Assert.Equal("event", doc.RootElement.GetProperty("t").GetString());
            Assert.Equal("profile", doc.RootElement.GetProperty("kind").GetString());
            Assert.Equal("q", doc.RootElement.GetProperty("name").GetString());
        }

        var (opened, loaded) = SessionStore.Open(path);
        opened.Dispose();
        Assert.Equal("p", loaded.Header.Profile);
        Assert.Equal("r", loaded.ProfileName);
        Assert.Equal(newer, loaded.Prefix);
    }

    [Fact]
    public void ModeEvents_LatestWins_NullWhenNone_AndFirstEventCreatesFileAfterHeader()
    {
        string path;
        using (var store = NewStore())
        {
            store.AppendModeEvent("plan");
            store.AppendUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, "hi")));
            store.AppendModeEvent("edit");
            path = store.FilePath;
        }

        var lines = File.ReadAllLines(path);
        using (var header = JsonDocument.Parse(lines[0]))
        using (var ev = JsonDocument.Parse(lines[1]))
        {
            Assert.Equal("header", header.RootElement.GetProperty("t").GetString());
            Assert.Equal("event", ev.RootElement.GetProperty("t").GetString());
            Assert.Equal("mode", ev.RootElement.GetProperty("kind").GetString());
            Assert.Equal("plan", ev.RootElement.GetProperty("mode").GetString());
            Assert.True(string.CompareOrdinal(header.RootElement.GetProperty("ts").GetString(), ev.RootElement.GetProperty("ts").GetString()) <= 0);
        }

        var (opened, loaded) = SessionStore.Open(path);
        opened.Dispose();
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
    }

    [Fact]
    public void ModeEvent_UnknownName_KeepsEarlierRecordedMode()
    {
        string path;
        using (var store = NewStore())
        {
            store.AppendModeEvent("plan");
            store.AppendModeEvent("foo");
            path = store.FilePath;
        }

        var (opened, loaded) = SessionStore.Open(path);
        opened.Dispose();
        Assert.Equal("plan", loaded.Mode);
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
    public void Session_CommitUnit_WritesThrough_RestoreDoesNot()
    {
        using var store = NewStore();
        var session = new CodeNinja.Session.Session("/repo", new CodeNinja.Config.Profile(ModelId: "m"), store: store);
        Assert.Equal(store.SessionId, session.SessionId);

        session.Restore([new UserExchangeUnit(new ChatMessage(ChatRole.User, "restored"))]);
        Assert.False(File.Exists(store.FilePath));

        session.CommitUserMessage(new ChatMessage(ChatRole.User, "new"));
        Assert.Equal(["restored", "new"], session.Transcript.Select(m => m.Text));
        string content = ReadShared(store.FilePath);
        Assert.Contains("new", content);
        Assert.DoesNotContain("restored", content);
    }

    [Fact]
    public void PrefixHashes_EmptyHashAndChangedPartsOrder()
    {
        Assert.Equal("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", PrefixHashes.EmptyHash);
        var a = PrefixHashes.Compute([], "v", "i");
        Assert.Equal(PrefixHashes.EmptyHash, a.TypePrompt);
        Assert.Equal(PrefixHashes.EmptyHash, a.Catalog);
        Assert.Equal(PrefixHashes.EmptyHash, a.RepoMap);

        var b = a with { RepoMap = "x", Tools = "y", Instructions = "z" };
        Assert.Equal(["tools", "instructions", "repoMap"], a.ChangedParts(b));
        Assert.Empty(a.ChangedParts(a with { }));

        // Different variant text changes only the variant hash.
        Assert.Equal(["variant"], a.ChangedParts(PrefixHashes.Compute([], "v2", "i")));

        // A different tool set or schema changes only the tools hash.
        AITool one = AIFunctionFactory.Create((string path) => path, "Read");
        AITool two = AIFunctionFactory.Create((string pattern) => pattern, "Grep");
        AITool otherSchema = AIFunctionFactory.Create((int count) => count, "Read");
        var single = PrefixHashes.Compute([one], "v", "i");
        Assert.Equal(["tools"], single.ChangedParts(PrefixHashes.Compute([one, two], "v", "i")));
        Assert.Equal(["tools"], single.ChangedParts(PrefixHashes.Compute([otherSchema], "v", "i")));
        Assert.Empty(PrefixHashes.Compute([two, one], "v", "i").ChangedParts(PrefixHashes.Compute([one, two], "v", "i")));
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

    private static string ReadShared(string path) => LockedFile.Read(path);

    [Fact]
    public void PlanAcceptedEvent_LineShape_CreatesFile_IgnoredOnOpen()
    {
        string path;
        using (var store = NewStore())
        {
            store.AppendPlanAcceptedEvent(".agents/plans/x.md");
            store.AppendUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, "hi")));
            path = store.FilePath;
        }

        var lines = File.ReadAllLines(path);
        using (var ev = JsonDocument.Parse(lines[1]))
        {
            var root = ev.RootElement;
            Assert.Equal("event", root.GetProperty("t").GetString());
            Assert.Equal("planAccepted", root.GetProperty("kind").GetString());
            Assert.Equal(".agents/plans/x.md", root.GetProperty("path").GetString());
        }

        var (opened, loaded) = SessionStore.Open(path);
        opened.Dispose();
        Assert.Single(loaded.Units);
        Assert.Null(loaded.Mode);
    }

    [Fact]
    public void TransitionEvents_WriteProfileThenPrefixInOneAppend_LatestWinOnOpen()
    {
        string path;
        var newer = Hashes with { Instructions = PrefixHashes.Hash("changed") };
        using (var store = NewStore())
        {
            store.AppendUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, "hi")));
            long before = new FileInfo(store.FilePath).Length;

            // One append: the first (and only) write recorded carries both the profile and the prefix line.
            string? written = null;
            SessionStoreFaults.FailWrites(store, text => { written ??= text; return false; }, () => new IOException("unused"));
            store.AppendTransitionEvents("q", newer);
            path = store.FilePath;

            Assert.NotNull(written);
            var appended = written!.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(2, appended.Length);
            Assert.Contains("\"kind\":\"profile\"", appended[0]);
            Assert.Contains("\"kind\":\"prefix\"", appended[1]);
            Assert.True(new FileInfo(store.FilePath).Length > before);
        }

        var (opened, loaded) = SessionStore.Open(path);
        opened.Dispose();
        Assert.Equal("q", loaded.ProfileName);
        Assert.Equal(newer, loaded.Prefix);
    }

    [Fact]
    public void TransitionEvents_EachPartOptional_NoOpWhenBothNull()
    {
        var newer = Hashes with { Variant = PrefixHashes.Hash("v2") };
        using var store = NewStore();
        store.AppendTransitionEvents(null, null);
        Assert.False(store.IsCreated);

        store.AppendTransitionEvents(null, newer);
        store.AppendTransitionEvents("q", null);
        var lines = ReadShared(store.FilePath).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, lines.Length);
        Assert.Contains("\"kind\":\"prefix\"", lines[1]);
        Assert.Contains("\"kind\":\"profile\"", lines[2]);
    }

    [Fact]
    public void TransitionEvents_FailedAppend_LeavesNeitherLine()
    {
        string path;
        using (var store = NewStore())
        {
            store.AppendUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, "hi")));
            path = store.FilePath;
            SessionStoreFaults.FailWrites(store, text => text.Contains("\"kind\":\"prefix\""), () => new IOException("disk full"));

            var ex = Assert.Throws<IOException>(() => store.AppendTransitionEvents("q", Hashes with { Instructions = PrefixHashes.Hash("x") }));
            Assert.Equal("disk full", ex.Message);
        }

        Assert.DoesNotContain(File.ReadAllLines(path), l => l.Contains("\"t\":\"event\""));
        var (opened, loaded) = SessionStore.Open(path);
        opened.Dispose();
        Assert.Equal("p", loaded.ProfileName);
        Assert.Equal(Hashes, loaded.Prefix);
        Assert.Single(loaded.Units);
    }

    [Fact]
    public void Baseline_IsWrittenRightAfterTheHeaderInTheWriteThatCreatesTheFile()
    {
        string path;
        using (var store = NewStoreWithBaseline(Tree))
        {
            Assert.Equal(Tree, store.BaselineTree);
            Assert.False(File.Exists(store.FilePath));

            // The first write of the file holds both the header and the baseline line.
            store.AppendModeEvent("edit");
            string[] created = ReadShared(store.FilePath).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            using (var header = JsonDocument.Parse(created[0]))
            using (var baseline = JsonDocument.Parse(created[1]))
            {
                Assert.Equal("header", header.RootElement.GetProperty("t").GetString());
                var root = baseline.RootElement;
                Assert.Equal(["t", "ts", "kind", "tree"], root.EnumerateObject().Select(p => p.Name));
                Assert.Equal("event", root.GetProperty("t").GetString());
                Assert.True(DateTime.TryParse(root.GetProperty("ts").GetString(), out _));
                Assert.Equal("baseline", root.GetProperty("kind").GetString());
                Assert.Equal(Tree, root.GetProperty("tree").GetString());
            }
            Assert.Contains("\"kind\":\"mode\"", created[2]);

            // It is never written again.
            store.AppendUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, "hi")));
            store.AppendModeEvent("ask");
            path = store.FilePath;
        }

        Assert.Single(File.ReadAllLines(path), line => line.Contains("\"kind\":\"baseline\""));
        var (opened, loaded) = SessionStore.Open(path);
        using (opened)
        {
            Assert.Equal(Tree, loaded.BaselineTree);
            Assert.Equal(Tree, opened.BaselineTree);
            Assert.Single(loaded.Units);
            Assert.Equal("ask", loaded.Mode);

            // An opened store keeps the loaded baseline and writes none.
            opened.AppendUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, "again")));
        }
        Assert.Single(File.ReadAllLines(path), line => line.Contains("\"kind\":\"baseline\""));
    }

    [Fact]
    public void Baseline_HeaderAndBaselineAreOneWrite()
    {
        using var store = NewStoreWithBaseline(Tree);
        store.Initialize();
        string[] lines = ReadShared(store.FilePath).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        Assert.Contains("\"t\":\"header\"", lines[0]);
        Assert.Contains("\"kind\":\"baseline\"", lines[1]);
    }

    [Fact]
    public void Baseline_NoneGiven_WritesNoBaselineAndLoadsNull()
    {
        string path;
        using (var store = NewStoreWithBaseline(null))
        {
            Assert.Null(store.BaselineTree);
            store.AppendUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, "hi")));
            path = store.FilePath;
        }

        Assert.DoesNotContain(File.ReadAllLines(path), line => line.Contains("baseline"));
        var (opened, loaded) = SessionStore.Open(path);
        using (opened)
        {
            Assert.Null(loaded.BaselineTree);
            Assert.Null(opened.BaselineTree);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("gggggggggggggggggggggggggggggggggggggggg")]
    public void Baseline_CreateRejectsAnythingButATreeId(string tree)
    {
        Assert.Throws<ArgumentException>(() => NewStoreWithBaseline(tree));
    }

    [Fact]
    public void Baseline_Load_FirstValidTreeWins_OtherValuesAreIgnored()
    {
        string sha256 = new('b', 64);
        string path;
        using (var store = NewStore())
        {
            store.AppendUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, "hi")));
            path = store.FilePath;
        }
        string Event(string tree) => "{\"t\":\"event\",\"ts\":\"2026-10-04T00:00:00Z\",\"kind\":\"baseline\",\"tree\":" + tree + "}\n";
        File.AppendAllText(path, Event("\"" + new string('A', 40) + "\"") + Event("\"abc\"") + Event("null") + Event("42")
            + Event("\"" + sha256 + "\"") + Event("\"" + Tree + "\""));

        var (opened, loaded) = SessionStore.Open(path);
        using (opened)
        {
            Assert.Equal(sha256, loaded.BaselineTree);
            Assert.Equal(sha256, opened.BaselineTree);
            Assert.Single(loaded.Units);
        }
    }

    [Fact]
    public void Baseline_Load_EventWithoutTreeIsCorrupt()
    {
        string path;
        using (var store = NewStore())
        {
            store.AppendUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, "hi")));
            path = store.FilePath;
        }
        File.AppendAllText(path, "{\"t\":\"event\",\"ts\":\"2026-10-04T00:00:00Z\",\"kind\":\"baseline\"}\n"
            + "{\"t\":\"event\",\"ts\":\"2026-10-04T00:00:00Z\",\"kind\":\"mode\",\"mode\":\"edit\"}\n");

        var ex = Assert.Throws<SessionCorruptException>(() => SessionStore.Open(path));
        Assert.Equal(3, ex.LineNumber);
        Assert.Contains("invalid event", ex.Message);
    }

    [Fact]
    public void SetBaselineTree_BeforeTheFirstAppend_IsWrittenAsTheBaselineEvent()
    {
        using var store = NewStore();
        Assert.Null(store.BaselineTree);
        store.SetBaselineTree(Tree);
        Assert.Equal(Tree, store.BaselineTree);
        Assert.False(File.Exists(store.FilePath));

        store.AppendModeEvent("edit");
        string[] created = ReadShared(store.FilePath).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        using var baseline = JsonDocument.Parse(created[1]);
        Assert.Equal("baseline", baseline.RootElement.GetProperty("kind").GetString());
        Assert.Equal(Tree, baseline.RootElement.GetProperty("tree").GetString());

        // null clears a baseline not yet written; nothing else is a tree id.
        using var cleared = NewStoreWithBaseline(Tree);
        cleared.SetBaselineTree(null);
        Assert.Null(cleared.BaselineTree);
        Assert.Throws<ArgumentException>(() => cleared.SetBaselineTree("not-a-tree"));
        Assert.Throws<ArgumentException>(() => cleared.SetBaselineTree(new string('A', 40)));
        Assert.Null(cleared.BaselineTree);
    }

    [Fact]
    public void SetBaselineTree_AfterTheFileExistsOrOnAnOpenedStore_ThrowsAndKeepsTheBaseline()
    {
        string path;
        using (var store = NewStoreWithBaseline(Tree))
        {
            store.AppendModeEvent("edit");
            Assert.Throws<InvalidOperationException>(() => store.SetBaselineTree(new string('b', 40)));
            Assert.Throws<InvalidOperationException>(() => store.SetBaselineTree(null));
            Assert.Equal(Tree, store.BaselineTree);
            path = store.FilePath;
        }

        var (opened, loaded) = SessionStore.Open(path);
        using (opened)
        {
            Assert.Throws<InvalidOperationException>(() => opened.SetBaselineTree(new string('b', 40)));
            Assert.Equal(Tree, opened.BaselineTree);
            Assert.Equal(Tree, loaded.BaselineTree);
        }
        Assert.Single(File.ReadAllLines(path), line => line.Contains("\"kind\":\"baseline\""));
        Assert.Contains(Tree, File.ReadAllText(path));
    }
}
