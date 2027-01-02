using System.Globalization;
using System.Text.Json.Nodes;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Enums;
using CodeNinja.Providers;
using CodeNinja.Session;
using CodeNinja.Utilities;

namespace CodeNinja.Tests.Cli;

public sealed class HerdrPanelDataTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-panel-data-").FullName;
    private string Project => Path.Combine(_root, "project");
    private string Sessions => Path.Combine(_root, "sessions");
    private static SessionChatLimits Limits => new(8192, 0, 20);

    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public void ChatProjectionDoesNotConsumeMessagesAndTracksCoordinationState()
    {
        using var chat = new SessionChat(_root, "root", Limits);
        var room = new ChatRoom(chat, 0, default);
        chat.AddMember("agent-1", "Research\u001b[31m");
        room.Scheduler.BeginRun("main");
        room.SetClosed("agent-1", true);
        room.Claims.Change("agent-1", "claim", "src/file.cs", null, chat);
        var id = chat.Post("agent-1", "problem\nreported", null, issue: new("open")).Message!.Id;
        Assert.Null(chat.Post("main", "please investigate", null, issue: new("assign", id, "agent-1")).Error);
        Assert.Null(chat.Post("main", "build only", null, integration: "partial").Error);
        Assert.Null(chat.Post("agent-1", "looks good", null).Error);
        var snapshot = Repl.HerdrPanelChat(room);

        Assert.Equal("running", (string?)snapshot["agents"]![0]!["state"]);
        Assert.Equal("closed", (string?)snapshot["agents"]![1]!["state"]);
        Assert.Equal("Research_[31m", (string?)snapshot["agents"]![1]!["name"]);
        Assert.Equal("problem reported", (string?)snapshot["messages"]![0]!["text"]);
        Assert.Equal("[issue #1 open]", (string?)snapshot["messages"]![0]!["tag"]);
        Assert.Equal("[issue #1 assign @agent-1]", (string?)snapshot["messages"]![1]!["tag"]);
        Assert.Equal("agent-1", (string?)snapshot["claims"]![0]!["owner"]);
        Assert.Equal("src/file.cs", (string?)snapshot["claims"]![0]!["path"]);
        Assert.Equal("assigned", (string?)snapshot["issues"]![0]!["status"]);
        Assert.Equal("agent-1", (string?)snapshot["issues"]![0]!["assignee"]);
        Assert.Equal("partial", (string?)snapshot["verification"]!["status"]);
        Assert.Equal("build only", (string?)snapshot["verification"]!["text"]);
        Assert.Contains(chat.TakeUnread("main")!.Messages, message => message.Id == id);
        Assert.Null(chat.Post("main", "fixed", null, issue: new("close", id)).Error);
        Assert.Empty(Repl.HerdrPanelChat(room)["issues"]!.AsArray());
    }

    [Fact]
    public void RequestLabelsStaySeparateFromMessageTextAndCanceledQuestionsHaveNoAnswerSeparator()
    {
        using var chat = new SessionChat(_root, "root", Limits);
        var room = new ChatRoom(chat, 0, default);
        chat.AddMember("agent-1", "Research");
        var id = chat.Post("agent-1", "Which port?", null, request: true).Message!.Id;
        Assert.Null(chat.Post("main", "Use 8080", ["agent-1"], resolves: id).Error);
        var question = chat.AddQuestion("agent-1", "Continue?").Message!;
        Assert.Null(chat.Resolve(question.Id, "canceled", null).Error);
        var messages = Repl.HerdrPanelChat(room)["messages"]!.AsArray();
        Assert.Equal("[request] → @main", (string?)messages[0]!["tag"]);
        Assert.Equal("[resolves #1] → @agent-1", (string?)messages[1]!["tag"]);
        Assert.Equal("Use 8080", (string?)messages[1]!["text"]);
        Assert.Equal("Asked: Continue? · canceled", (string?)messages[2]!["text"]);
    }

    [Fact]
    public void LatestVerificationReplaysOnlyCommittedReportsAndDistinguishesBuildNotices()
    {
        using (var chat = new SessionChat(_root, "root", Limits))
        {
            Assert.Null(chat.Post("main", "checked", null, integration: "failed").Error);
            Assert.NotNull(chat.Post("operator", "not checked", null, integration: "passed").Error);
        }
        using var resumed = SessionChat.Open(_root, "root", Limits, out var skipped);
        Assert.Equal(0, skipped);
        var room = new ChatRoom(resumed, 0, default);
        Assert.Equal("failed", (string?)Repl.HerdrPanelChat(room)["verification"]!["status"]);
        Assert.Null(resumed.Post("verify", "B7 build passed after previous failure", null).Error);
        Assert.Equal("build notice", (string?)Repl.HerdrPanelChat(room)["verification"]!["status"]);
        Assert.Null(resumed.Post("main", "all tests passed", null, integration: "passed").Error);
        Assert.Equal("passed", (string?)Repl.HerdrPanelChat(room)["verification"]!["status"]);
    }

    [Fact]
    public void AllVisibleMessagesFitWithoutACountLimitAndIncludeLocalTimes()
    {
        using var chat = new SessionChat(_root, "root", Limits);
        var room = new ChatRoom(chat, 0, default);
        var first = chat.Post("operator", "first", null).Message!;
        Assert.Null(chat.AddQuestion("agent-1", "private").Error);
        var question = chat.AddQuestion("agent-1", "port?").Message!;
        for (var i = 0; i < 150; i++) Assert.Null(chat.Post("main", "short", null).Error);
        Assert.Null(chat.Resolve(question.Id, "operator", "8080").Error);

        var snapshot = Repl.HerdrPanelChat(room);
        var messages = snapshot["messages"]!.AsArray();
        Assert.False(snapshot["messagesTruncated"]!.GetValue<bool>());
        Assert.Equal(152, messages.Count);
        Assert.Equal(first.Id, (long)messages[0]!["id"]!);
        Assert.Equal("Asked: port? · the user's decision: 8080", (string?)messages[1]!["text"]);
        Assert.Equal(Enumerable.Range(3, 151).Select(i => (long)i), messages.Skip(1).Select(m => (long)m!["id"]!));
        Assert.Equal(first.Timestamp.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture), (string?)messages[0]!["time"]);
        Assert.All(messages, m => Assert.Matches(@"^\d\d:\d\d:\d\d$", (string?)m!["time"]));
        Assert.Contains(chat.TakeUnread("main")!.Messages, message => message.Id == first.Id);
    }

    [Fact]
    public void LargeEscapedChatLeavesRoomForQuestionsAndDoesNotSplitSurrogates()
    {
        using var chat = new SessionChat(_root, "root", Limits);
        var room = new ChatRoom(chat, 0, default);
        var longText = new string('雪', 3998) + "🌞more";
        for (var i = 1; i <= 36; i++)
        {
            chat.AddMember($"agent-{i}", longText);
            room.Claims.Change("main", "claim", $"{i}/{longText}", null, chat);
            Assert.Null(chat.Post("main", longText, null, issue: new("open")).Error);
        }
        var snapshot = Repl.HerdrPanelChat(room);
        var messages = snapshot["messages"]!.AsArray();
        Assert.Equal(36, (long)messages[^1]!["id"]!);
        Assert.True(snapshot["messagesTruncated"]!.GetValue<bool>());
        Assert.InRange(messages.Count, 1, 35);
        Assert.Equal(Enumerable.Range(37 - messages.Count, messages.Count).Select(i => (long)i), messages.Select(m => (long)m!["id"]!));
        Assert.EndsWith("雪…", (string?)messages[^1]!["text"]);
        Assert.True(JsonValues.FromNode(snapshot).GetRawText().Length < 650_000);
    }

    [Fact]
    public async Task HistoryUsesOnlyCanonicalRootFileNamesAndNeverReadsTranscriptContent()
    {
        Directory.CreateDirectory(Sessions);
        var id = Guid.NewGuid().ToString();
        var transcript = Path.Combine(Sessions, id + ".jsonl");
        File.WriteAllText(transcript, "private history");
        File.WriteAllText(Path.Combine(Sessions, id + ".1.jsonl"), "child");
        File.WriteAllText(Path.Combine(Sessions, Guid.NewGuid().ToString("N") + ".jsonl"), "alternate format");
        if (!OperatingSystem.IsWindows()) File.CreateSymbolicLink(Path.Combine(Sessions, Guid.NewGuid() + ".jsonl"), transcript);
        using var terminal = new ConsoleTerminal(new StringReader("private prompt\n/exit\n"), TextWriter.Null, TextWriter.Null);
        using var provider = new ScriptedProvider(FakeChatSse.Text("private answer"));
        await using var repl = await CreateAsync(terminal, provider);
        Assert.Equal(0, await repl.RunAsync());
        var snapshot = repl.HerdrPanelSnapshot();
        var entry = Assert.Single(snapshot["sessions"]!.AsArray());
        Assert.Equal(id, (string?)entry!["id"]);
        Assert.NotEmpty(entry!["modified"]!.GetValue<string>());
        Assert.Equal("demo", (string?)snapshot["profile"]);
        Assert.Equal("model", (string?)snapshot["model"]);
        Assert.Equal("ask", (string?)snapshot["mode"]);
        Assert.Equal(Project, (string?)snapshot["project"]);
        Assert.DoesNotContain("private ", JsonValues.FromNode(snapshot).GetRawText());
    }

    [Fact]
    public async Task OnlyLiveSessionChatCanPostAndActionsNeverBecomeTerminalCommands()
    {
        using var terminal = new ConsoleTerminal(new StringReader("/clear\n/exit\n"), TextWriter.Null, TextWriter.Null);
        using var provider = new ScriptedProvider();
        await using var repl = await CreateAsync(terminal, provider);
        var id = repl.HerdrPanelSnapshot()["session"]!.GetValue<string>();
        JsonObject Request(string action, string text) => new() { ["session"] = id, ["action"] = action, ["text"] = text };
        var chat = Request("chat", "@main /edit");
        Assert.NotNull(await repl.HandleHerdrPanelAsync(chat, default));
        repl.HerdrPanelConnection = () => true;
        Assert.NotNull(await repl.HandleHerdrPanelAsync(chat, new CancellationToken(canceled: true)));
        Assert.NotNull(await repl.HandleHerdrPanelAsync(Request("trust", "yes"), default));
        Assert.NotNull(await repl.HandleHerdrPanelAsync(Request("chat", "hello\n/edit"), default));
        var answer = Request("answer", "yes");
        answer["question"] = "trust";
        Assert.NotNull(await repl.HandleHerdrPanelAsync(answer, default));
        Assert.Contains("unknown mention", await repl.HandleHerdrPanelAsync(Request("chat", "@agent-999 hello"), default));
        Assert.Contains("maxMessageChars", await repl.HandleHerdrPanelAsync(Request("chat", new string('x', 4001)), default));
        Assert.Empty(repl.HerdrPanelSnapshot()["messages"]!.AsArray());
        Assert.Empty(provider.Requests);

        Assert.Null(await repl.HandleHerdrPanelAsync(chat, default));
        var snapshot = repl.HerdrPanelSnapshot();
        Assert.Equal("operator", (string?)snapshot["messages"]![0]!["from"]);
        Assert.Equal("@main /edit", (string?)snapshot["messages"]![0]!["text"]);
        Assert.Equal("ask", (string?)snapshot["mode"]);
        Assert.Equal(0, await repl.RunAsync());
        Assert.NotEqual(id, (string?)repl.HerdrPanelSnapshot()["session"]);
        Assert.NotNull(await repl.HandleHerdrPanelAsync(chat, default));
        Assert.Empty(repl.HerdrPanelSnapshot()["messages"]!.AsArray());
    }

    private Task<Repl> CreateAsync(ITerminal terminal, ScriptedProvider provider)
    {
        Directory.CreateDirectory(Project);
        var settings = new Settings(DefaultProfile: "demo", Jev: new JevSettings(ApiKey: ""), Profiles:
            [new Profile("demo", Model: "model", Endpoint: "https://example.com/v1", ApiKey: "private key", PromptVariant: "glm")]);
        return TestRepl.CreateAsync(Project, settings, settings.ProfileNamed("demo"), terminal, new ReplOptions
        {
            ProfileName = "demo", InitialMode = AgentMode.Ask, SessionFolder = Sessions,
            UserHomeOverride = Directory.CreateDirectory(Path.Combine(_root, "home")).FullName,
            XdgConfigHomeOverride = Directory.CreateDirectory(Path.Combine(_root, "config")).FullName,
            ClientFactory = profile => new ChatCompletionsClient(new HttpClient(provider, disposeHandler: false), profile)
        });
    }
}
