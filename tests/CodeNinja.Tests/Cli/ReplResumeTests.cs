using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Prompts;
using CodeNinja.Providers;
using CodeNinja.Session;
using CodeNinja.Tests.Config;
using Microsoft.Extensions.AI;
using Xunit;

namespace CodeNinja.Tests.Cli;

public sealed class ReplResumeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cn-resume-" + Guid.NewGuid().ToString("N"));
    private readonly string _projectRoot;
    private readonly string _sessionFolder;

    public ReplResumeTests()
    {
        _projectRoot = Path.Combine(_root, "project");
        _sessionFolder = Path.Combine(_root, "sessions");
        Directory.CreateDirectory(_projectRoot);
        File.WriteAllText(Path.Combine(_projectRoot, "a.txt"), "alpha\n");
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    /// <summary>
    /// Answers each request with the next scripted SSE response and records every request body.
    /// <see cref="OnRequest"/> runs before a response is produced.
    /// </summary>
    private sealed class ScriptedHandler : HttpMessageHandler
    {
        private readonly Queue<string[]> _responses;
        public ScriptedHandler(params string[][] responses) => _responses = new Queue<string[]>(responses);
        public List<string> Bodies { get; } = new();
        public Action<int>? OnRequest { get; set; }
        public int DisposeCount { get; private set; }

        protected override void Dispose(bool disposing)
        {
            if (disposing) DisposeCount++;
            base.Dispose(disposing);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            OnRequest?.Invoke(Bodies.Count);
            var chunks = _responses.Dequeue();
            var sse = string.Concat(chunks.Select(c => $"data: {c}\n\n")) + "data: [DONE]\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        }
    }

    private static string Reasoning(string text) =>
        JsonSerializer.Serialize(new { choices = new[] { new { delta = new { reasoning_content = text } } } });

    private static string Content(string text) =>
        JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = text } } } });

    private static string ReadCall(string id, string filePath) =>
        JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new
                {
                    delta = new
                    {
                        tool_calls = new[]
                        {
                            new
                            {
                                index = 0,
                                id,
                                type = "function",
                                function = new { name = "Read", arguments = JsonSerializer.Serialize(new { file_path = filePath }) }
                            }
                        }
                    },
                    finish_reason = "tool_calls"
                }
            }
        });

    private static Settings CreateSettings() => new(
        DefaultProfile: "ds",
        Profiles: new Dictionary<string, Profile>(StringComparer.OrdinalIgnoreCase)
        {
            ["ds"] = new Profile(ModelId: "deepseek-flash", Provider: new ProviderSettings("https://api.deepseek.com/v1", "k"), PromptVariant: "deepseek"),
            ["other"] = new Profile(ModelId: "other-model", Provider: new ProviderSettings("https://q.example.com", "k"), PromptVariant: "deepseek")
        },
        Tools: new ToolSettings(MaxIterations: 5));

    private static readonly ConsoleKeyInfo Enter = new('\r', ConsoleKey.Enter, false, false, false);
    private static readonly ConsoleKeyInfo Esc = new('\u001b', ConsoleKey.Escape, false, false, false);

    private async Task<Repl> CreateReplAsync(ScriptedHandler handler, string input, StringWriter? stdout = null, StringWriter? stderr = null, Settings? settings = null, string profile = "ds", string? sessionFolder = null,
        PromptLibrary? prompts = null, ConsoleTerminal? terminal = null)
    {
        settings ??= CreateSettings();
        return await Repl.CreateAsync(_projectRoot, settings, settings.Profiles![profile],
            terminal ?? new ConsoleTerminal(new StringReader(input), stdout ?? new StringWriter(), stderr ?? new StringWriter()),
            new ReplOptions { ClientFactory = p => new ChatCompletionsClient(new HttpClient(handler), p),
            SessionFolder = sessionFolder ?? _sessionFolder,
            ProfileName = profile,
            Prompts = prompts });
    }

    /// <summary>A prompt library over a temporary user folder and this project's prompt folder.</summary>
    private PromptLibrary TempPrompts(out string userFolder)
    {
        userFolder = Path.Combine(_root, "user-prompts");
        Directory.CreateDirectory(userFolder);
        return new PromptLibrary(userFolder, Path.Combine(_projectRoot, ".codeninja", "prompts"));
    }

    private static string SystemMessage(string body)
    {
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("messages").EnumerateArray()
            .Single(m => m.GetProperty("role").GetString() == "system").GetProperty("content").GetString()!;
    }

    /// <summary>
    /// A provider client wrapper that counts its disposals (and disposes the wrapped client).
    /// </summary>
    private sealed class TrackedClient(IChatClient inner) : DelegatingChatClient(inner)
    {
        public int DisposeCount { get; private set; }

        protected override void Dispose(bool disposing)
        {
            if (disposing) DisposeCount++;
            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// A REPL whose session-aware factory wraps each new <see cref="ChatCompletionsClient"/> over <paramref name="handler"/>
    /// in a <see cref="TrackedClient"/> recorded in <paramref name="created"/>. Factory call number
    /// <paramref name="failOnCall"/> (1-based; the constructor's is call 1) throws instead.
    /// </summary>
    private async Task<Repl> CreateTrackedReplAsync(ScriptedHandler handler, string input, List<TrackedClient> created,
        StringWriter? stdout = null, StringWriter? stderr = null, int? failOnCall = null)
    {
        var settings = CreateSettings();
        int calls = 0;
        return await Repl.CreateAsync(_projectRoot, settings, settings.Profiles!["ds"],
            new ConsoleTerminal(new StringReader(input), stdout ?? new StringWriter(), stderr ?? new StringWriter()),
            new ReplOptions { SessionFolder = _sessionFolder,
            ProfileName = "ds",
            SessionClientFactory = (p, ids) =>
            {
                if (++calls == failOnCall) throw new InvalidOperationException("factory boom");
                var client = new TrackedClient(new ChatCompletionsClient(new HttpClient(handler), p, sessionCallIds: ids));
                created.Add(client);
                return client;
            } });
    }

    private static string Model(string body)
    {
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("model").GetString()!;
    }

    private static string Json(ChatMessage m) => JsonSerializer.Serialize(m, AIJsonUtilities.DefaultOptions);

    private static List<JsonElement> Lines(string path) =>
        File.ReadAllLines(path).Where(l => l.Length > 0).Select(l => JsonDocument.Parse(l).RootElement.Clone()).ToList();

    /// <summary>
    /// Runs one prompt with a DeepSeek tool round (reasoning + Read call, then reasoning + answer) and exits.
    /// </summary>
    private async Task<(string Id, string Path, List<string> TranscriptJson)> PersistToolSessionAsync(ScriptedHandler? handler = null)
    {
        handler ??= new ScriptedHandler(
            [Reasoning("I should read a.txt"), ReadCall("call_r1", Path.Combine(_projectRoot, "a.txt"))],
            [Reasoning("Now I know"), Content("It says alpha.")]);
        await using var repl = await CreateReplAsync(handler, "what is in a.txt?\n/exit\n");
        await repl.RunAsync();
        return (repl.Session.SessionId, repl.SessionFilePath, repl.Session.Transcript.Select(Json).ToList());
    }

    [Fact]
    public async Task Persist_WritesHeaderThenOneMsgLinePerMessage_EachUnitBeforeTheNext()
    {
        string? fileAtSecondRequest = null;
        string? path = null;
        var handler = new ScriptedHandler(
            [Reasoning("I should read a.txt"), ReadCall("call_r1", Path.Combine(_projectRoot, "a.txt"))],
            [Reasoning("Now I know"), Content("It says alpha.")]);
        handler.OnRequest = n => { if (n == 2) fileAtSecondRequest = LockedFile.Read(path!); };

        await using (var repl = await CreateReplAsync(handler, "what is in a.txt?\n/exit\n"))
        {
            path = repl.SessionFilePath;
            Assert.True(Guid.TryParse(repl.Session.SessionId, out var id));
            Assert.Equal(7, id.Version);
            Assert.Equal(Path.Combine(_sessionFolder, repl.Session.SessionId + ".jsonl"), path);
            await repl.RunAsync();
        }

        // The tool round's unit (assistant + results) was on disk before the next request started.
        Assert.NotNull(fileAtSecondRequest);
        Assert.Equal(5, fileAtSecondRequest!.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);

        var lines = Lines(path!);
        Assert.Equal(["header", "event", "msg", "msg", "msg", "msg"], lines.Select(l => l.GetProperty("t").GetString()));
        Assert.Equal("mode", lines[1].GetProperty("kind").GetString());
        Assert.Equal("ds", lines[0].GetProperty("profile").GetString());
        Assert.Equal(_projectRoot, lines[0].GetProperty("cwd").GetString());
        Assert.Equal(["user", "assistant", "tool", "assistant"],
            lines.Skip(2).Select(l => l.GetProperty("msg").GetProperty("role").GetString()));
    }

    [Fact]
    public async Task Resume_SameProfile_RestoresTranscriptExactly_AndAppendsToSameFile_ReplayingReasoning()
    {
        var (id, path, persisted) = await PersistToolSessionAsync();
        int linesBefore = Lines(path).Count;

        var handler = new ScriptedHandler([Content("Still alpha.")]);
        var stderr = new StringWriter();
        await using (var repl = await CreateReplAsync(handler, "and now?\n/exit\n", stderr: stderr))
        {
            Assert.True(await repl.ResumeAsync(id, null));
            Assert.Equal(id, repl.Session.SessionId);
            Assert.Equal("ds", repl.CurrentProfileName);
            Assert.Equal(persisted, repl.Session.Transcript.Select(Json));

            var assistant = repl.Session.Transcript[1];
            var reasoning = Assert.IsType<TextReasoningContent>(assistant.Contents[0]);
            Assert.Equal("I should read a.txt", reasoning.Text);
            Assert.Single(assistant.Contents.OfType<FunctionCallContent>());

            await repl.RunAsync();
            Assert.Equal(6, repl.Session.Transcript.Count);
        }

        Assert.DoesNotContain("prefix changed", stderr.ToString());

        var lines = Lines(path);
        Assert.Equal(linesBefore + 2, lines.Count);
        Assert.Single(lines, l => l.GetProperty("t").GetString() == "header");
        Assert.Single(Directory.GetFiles(_sessionFolder, "*.jsonl"), f => !f.EndsWith(".log.jsonl"));

        // The next request replays reasoning_content for the resumed DeepSeek tool-call message.
        using var body = JsonDocument.Parse(Assert.Single(handler.Bodies));
        var messages = body.RootElement.GetProperty("messages").EnumerateArray().ToList();
        var toolCallMessage = messages.Single(m => m.GetProperty("role").GetString() == "assistant" && m.TryGetProperty("tool_calls", out _));
        Assert.Equal("I should read a.txt", toolCallMessage.GetProperty("reasoning_content").GetString());
        var finalAssistant = messages.Last(m => m.GetProperty("role").GetString() == "assistant");
        Assert.Equal("Now I know", finalAssistant.GetProperty("reasoning_content").GetString());

        // A restored string result goes out unquoted.
        var toolMessage = messages.Single(m => m.GetProperty("role").GetString() == "tool");
        Assert.False(toolMessage.GetProperty("content").GetString()!.StartsWith('"'));
        Assert.Contains("alpha", toolMessage.GetProperty("content").GetString());
    }

    [Fact]
    public async Task DeepSeekReplay_FromStoreWrittenTranscript_CarriesReasoningContentOnToolCallMessage()
    {
        string id = Guid.CreateVersion7().ToString();
        var parts = PromptAssembler.BuildPrefixParts(_projectRoot, CreateSettings().Profiles!["ds"]);
        await using (var probe = await CreateReplAsync(new ScriptedHandler(), ""))
        using (var store = SessionStore.Create(_sessionFolder, id,
            () => new SessionHeader(id, _projectRoot, "ds", PrefixHashes.Compute(probe.Tools, parts))))
        {
            store.AppendUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, "look")));
            store.AppendUnit(new AssistantExchangeUnit(
                new ChatMessage(ChatRole.Assistant,
                [
                    new TextReasoningContent("deep thought"),
                    new FunctionCallContent("call_x", "Read", new Dictionary<string, object?> { ["file_path"] = Path.Combine(_projectRoot, "a.txt") })
                ])
                {
                    AdditionalProperties = new AdditionalPropertiesDictionary { ["cn.origin"] = "deepseek|deepseek-flash|chat-completions" }
                },
                [new ChatMessage(ChatRole.Tool, [new FunctionResultContent("call_x", "alpha")])]));
        }

        var handler = new ScriptedHandler([Content("done")]);
        var stderr = new StringWriter();
        await using var repl = await CreateReplAsync(handler, "continue\n/exit\n", stderr: stderr);
        Assert.True(await repl.ResumeAsync(null, null), stderr.ToString());
        await repl.RunAsync();

        using var body = JsonDocument.Parse(Assert.Single(handler.Bodies));
        var messages = body.RootElement.GetProperty("messages").EnumerateArray().ToList();
        var assistant = messages.Single(m => m.GetProperty("role").GetString() == "assistant");
        Assert.Equal("call_x", assistant.GetProperty("tool_calls")[0].GetProperty("id").GetString());
        Assert.Equal("deep thought", assistant.GetProperty("reasoning_content").GetString());
        Assert.Equal("alpha", messages.Single(m => m.GetProperty("role").GetString() == "tool").GetProperty("content").GetString());
    }

    [Fact]
    public async Task NewSession_OnlyHelpAndExit_LeavesNoSessionFile()
    {
        await using (var repl = await CreateReplAsync(new ScriptedHandler(), "/help\n/exit\n"))
        {
            await repl.RunAsync();
            Assert.False(File.Exists(repl.SessionFilePath));
        }

        Assert.True(!Directory.Exists(_sessionFolder) || Directory.GetFiles(_sessionFolder, "*.jsonl").Length == 0);
    }

    [Fact]
    public async Task Resume_NoSessions_FailsWithNoSessionToResume()
    {
        var stderr = new StringWriter();
        await using var repl = await CreateReplAsync(new ScriptedHandler(), "", stderr: stderr);
        Assert.False(await repl.ResumeAsync(null, null));
        Assert.Contains("no session to resume", stderr.ToString());
    }

    [Fact]
    public async Task Resume_UnknownId_FailsWithSessionNotFound()
    {
        string id = Guid.CreateVersion7().ToString();
        var stderr = new StringWriter();
        await using var repl = await CreateReplAsync(new ScriptedHandler(), "", stderr: stderr);
        Assert.False(await repl.ResumeAsync(id, null));
        Assert.Contains($"session not found: {id}", stderr.ToString());
    }

    [Fact]
    public async Task Resume_Latest_ExcludesCurrentlyOpenSession()
    {
        var (id, _, _) = await PersistToolSessionAsync();

        var stderr = new StringWriter();
        await using var first = await CreateReplAsync(new ScriptedHandler(), "/resume\n/exit\n", stderr: stderr);
        Assert.True(await first.ResumeAsync(null, null));
        Assert.Equal(id, first.Session.SessionId);

        // The only session is the one open here, so there is nothing else to resume.
        await first.RunAsync();
        Assert.Contains("no session to resume", stderr.ToString());
        Assert.Equal(id, first.Session.SessionId);
    }

    [Fact]
    public async Task Resume_LockedSession_FailsWithSessionInUse()
    {
        var (id, _, _) = await PersistToolSessionAsync();

        await using var holder = await CreateReplAsync(new ScriptedHandler(), "");
        Assert.True(await holder.ResumeAsync(id, null));

        var stderr = new StringWriter();
        await using var second = await CreateReplAsync(new ScriptedHandler(), "", stderr: stderr);
        string before = second.Session.SessionId;
        Assert.False(await second.ResumeAsync(id, null));
        Assert.Contains("session in use", stderr.ToString());
        Assert.Equal(before, second.Session.SessionId);
    }

    [Fact]
    public async Task Resume_CorruptMiddle_FailsNamingFileAndLine()
    {
        var (id, path, _) = await PersistToolSessionAsync();
        var lines = File.ReadAllLines(path);
        lines[2] = "{broken";
        File.WriteAllLines(path, lines);

        var stderr = new StringWriter();
        await using var repl = await CreateReplAsync(new ScriptedHandler(), "", stderr: stderr);
        Assert.False(await repl.ResumeAsync(id, null));
        Assert.Contains(path, stderr.ToString());
        Assert.Contains("line 3", stderr.ToString());
    }

    [Fact]
    public async Task Resume_TornTail_DropsIncompleteUnit()
    {
        var (id, path, persisted) = await PersistToolSessionAsync();
        File.AppendAllText(path, "{\"t\":\"msg\",\"ts\":\"2026");

        await using var repl = await CreateReplAsync(new ScriptedHandler(), "");
        Assert.True(await repl.ResumeAsync(id, null));
        Assert.Equal(persisted, repl.Session.Transcript.Select(Json));
    }

    [Fact]
    public async Task Resume_RecordedProfileMissing_ListsAvailableProfiles_UnlessOverridden()
    {
        var (id, _, _) = await PersistToolSessionAsync();

        var settings = CreateSettings();
        var withoutDs = settings with
        {
            DefaultProfile = "other",
            Profiles = new Dictionary<string, Profile>(StringComparer.OrdinalIgnoreCase)
            {
                ["other"] = settings.Profiles!["other"],
                ["third"] = new Profile(ModelId: "third", Provider: new ProviderSettings("https://t.example.com", "k"))
            }
        };

        var stderr = new StringWriter();
        await using (var repl = await CreateReplAsync(new ScriptedHandler(), "", stderr: stderr, settings: withoutDs, profile: "other"))
        {
            Assert.False(await repl.ResumeAsync(id, null));
            Assert.Contains("'ds' not found", stderr.ToString());
            Assert.Contains("other", stderr.ToString());
            Assert.Contains("third", stderr.ToString());
        }

        await using (var repl = await CreateReplAsync(new ScriptedHandler(), "", settings: withoutDs, profile: "other"))
        {
            Assert.True(await repl.ResumeAsync(id, "third"));
            Assert.Equal("third", repl.CurrentProfileName);
        }
    }

    [Fact]
    public async Task Resume_OtherOriginProfile_StripsReasoningInMemoryOnly_AndRecordsProfileEvent()
    {
        var (id, path, persisted) = await PersistToolSessionAsync();

        await using (var repl = await CreateReplAsync(new ScriptedHandler(), ""))
        {
            Assert.True(await repl.ResumeAsync(id, "other"));
            Assert.Equal("other", repl.CurrentProfileName);
            Assert.Equal("other-model", repl.CurrentProfile.ModelId);

            var assistants = repl.Session.Transcript.Where(m => m.Role == ChatRole.Assistant).ToList();
            Assert.All(assistants, a => Assert.Empty(a.Contents.OfType<TextReasoningContent>()));
            Assert.Single(assistants[0].Contents.OfType<FunctionCallContent>());
        }

        var lines = Lines(path);
        var profileEvent = Assert.Single(lines, l => l.GetProperty("t").GetString() == "event" && l.GetProperty("kind").GetString() == "profile");
        Assert.Equal("other", profileEvent.GetProperty("name").GetString());

        // The file keeps the original reasoning.
        var msgs = lines.Where(l => l.GetProperty("t").GetString() == "msg").Select(l => l.GetProperty("msg").GetRawText()).ToList();
        Assert.Contains(msgs, m => m.Contains("I should read a.txt"));

        // Resuming again with the recorded (latest) profile keeps "other".
        await using var again = await CreateReplAsync(new ScriptedHandler(), "");
        Assert.True(await again.ResumeAsync(id, null));
        Assert.Equal("other", again.CurrentProfileName);
    }

    [Fact]
    public async Task Resume_ABashSessionWithShellPowerShell_ReportsToolsAndVariant_AndTheNextRequestNamesPowerShell()
    {
        var (id, _, _) = await PersistToolSessionAsync();
        var settings = CreateSettings();
        settings = settings with { Tools = settings.Tools! with { Shell = "powershell" } };
        var handler = new ScriptedHandler([Content("again")]);
        var stderr = new StringWriter();

        await using (var repl = await CreateReplAsync(handler, "more\n/exit\n", stderr: stderr, settings: settings))
        {
            Assert.True(await repl.ResumeAsync(id, null));
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.Contains("prefix changed: tools, variant (first request won't hit the cache)", stderr.ToString());
        string variant = PromptVariants.GetVariant("deepseek").Trim();
        Assert.StartsWith(variant.Replace("`Bash`", "`PowerShell`", StringComparison.Ordinal) + "\n\n", SystemMessage(handler.Bodies[0]));
        using var body = JsonDocument.Parse(handler.Bodies[0]);
        var tools = body.RootElement.GetProperty("tools").EnumerateArray()
            .Select(t => t.GetProperty("function").GetProperty("name").GetString()).ToList();
        Assert.Contains("PowerShell", tools);
        Assert.DoesNotContain("Bash", tools);
    }

    [Fact]
    public async Task Resume_PrefixDrift_AppendsPrefixEvent_ReportsChangedParts_AndLogsCache()
    {
        var (id, path, _) = await PersistToolSessionAsync();
        File.WriteAllText(Path.Combine(_projectRoot, "AGENTS.md"), "Always answer in haiku.");

        var stderr = new StringWriter();
        await using (var repl = await CreateReplAsync(new ScriptedHandler(), "", stderr: stderr))
        {
            Assert.True(await repl.ResumeAsync(id, null));
        }

        Assert.Contains("prefix changed: instructions (first request won't hit the cache)", stderr.ToString());

        var prefixEvent = Assert.Single(Lines(path), l => l.GetProperty("t").GetString() == "event" && l.GetProperty("kind").GetString() == "prefix");
        Assert.Equal(PrefixHashes.Hash(PromptAssembler.BuildPrefixParts(_projectRoot, CreateSettings().Profiles!["ds"]).Instructions),
            prefixEvent.GetProperty("prefix").GetProperty("instructions").GetString());

        string log = File.ReadAllText(Path.Combine(_sessionFolder, id + ".log.jsonl"));
        Assert.Contains("\"kind\":\"cache\"", log);
        Assert.Contains("instructions", log);

        // Resuming again with nothing changed reports nothing.
        var stderr2 = new StringWriter();
        await using var again = await CreateReplAsync(new ScriptedHandler(), "", stderr: stderr2);
        Assert.True(await again.ResumeAsync(id, null));
        Assert.DoesNotContain("prefix changed", stderr2.ToString());
    }

    [Fact]
    public async Task Resume_HeaderWithoutProjectRoot_Succeeds_ReportsProjectRoot_AndAppendsPrefixEvent()
    {
        var (id, path, persisted) = await PersistToolSessionAsync();
        // A session file written before DW-112: its header's prefix has no projectRoot hash.
        var lines = File.ReadAllLines(path);
        var header = System.Text.Json.Nodes.JsonNode.Parse(lines[0])!.AsObject();
        Assert.True(header["prefix"]!.AsObject().Remove("projectRoot"));
        lines[0] = header.ToJsonString();
        File.WriteAllText(path, string.Join("\n", lines) + "\n");

        var stderr = new StringWriter();
        await using (var repl = await CreateReplAsync(new ScriptedHandler(), "", stderr: stderr))
        {
            Assert.True(await repl.ResumeAsync(id, null), stderr.ToString());
            Assert.Equal(persisted, repl.Session.Transcript.Select(Json));
        }

        Assert.Contains("prefix changed: projectRoot (first request won't hit the cache)", stderr.ToString());
        var prefixEvent = Assert.Single(Lines(path), l => l.GetProperty("t").GetString() == "event" && l.GetProperty("kind").GetString() == "prefix");
        Assert.Equal(PrefixHashes.Hash(PromptAssembler.BuildPrefixParts(_projectRoot, CreateSettings().Profiles!["ds"]).ProjectRoot),
            prefixEvent.GetProperty("prefix").GetProperty("projectRoot").GetString());

        // The appended event is now the recorded prefix, so resuming again reports nothing.
        var stderr2 = new StringWriter();
        await using var again = await CreateReplAsync(new ScriptedHandler(), "", stderr: stderr2);
        Assert.True(await again.ResumeAsync(id, null));
        Assert.DoesNotContain("prefix changed", stderr2.ToString());
    }

    [Fact]
    public async Task SlashResume_Failure_KeepsCurrentSession_Success_SwitchesToIt()
    {
        var (id, _, persisted) = await PersistToolSessionAsync();
        string unknown = Guid.CreateVersion7().ToString();

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        await using var repl = await CreateReplAsync(new ScriptedHandler(), $"/resume {unknown}\n/exit\n", stdout, stderr);
        string before = repl.Session.SessionId;
        Assert.Equal(0, await repl.RunAsync());
        Assert.Contains($"session not found: {unknown}", stderr.ToString());
        Assert.Equal(before, repl.Session.SessionId);

        await using var repl2 = await CreateReplAsync(new ScriptedHandler(), $"/resume {id}\n/exit\n", stdout, stderr);
        Assert.Equal(0, await repl2.RunAsync());
        Assert.Equal(id, repl2.Session.SessionId);
        Assert.Equal(persisted, repl2.Session.Transcript.Select(Json));
    }

    [Fact]
    public async Task SlashProfile_AfterFileExists_RecordsProfileEvent()
    {
        var handler = new ScriptedHandler([Content("hi")]);
        string path;
        await using (var repl = await CreateReplAsync(handler, "hello\n/profile other\n/exit\n"))
        {
            await repl.RunAsync();
            path = repl.SessionFilePath;
        }

        var events = Lines(path).Where(l => l.GetProperty("t").GetString() == "event").ToList();
        Assert.Contains(events, e => e.GetProperty("kind").GetString() == "profile" && e.GetProperty("name").GetString() == "other");
    }

    [Theory]
    [InlineData(typeof(IOException))]
    [InlineData(typeof(UnauthorizedAccessException))]
    public async Task SlashProfile_EventWriteFails_RollsBack_ReportsError_ReplKeepsRunning(Type exceptionType)
    {
        var handler = new ScriptedHandler([Content("hi")], [Content("again")]);
        var created = new List<TrackedClient>();
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        string path;
        await using (var repl = await CreateTrackedReplAsync(handler, "hello\n/profile other\nmore\n/exit\n", created, stdout, stderr))
        {
            var clientBefore = repl.Client;

            // By the first request the store holds the file (created by the first turn's mode event).
            handler.OnRequest = n =>
            {
                if (n == 1)
                {
                    SessionStoreFaults.FailWrites(repl.Session.Store!, l => l.Contains("\"kind\":\"profile\""),
                        () => (Exception)Activator.CreateInstance(exceptionType, "disk full")!);
                }
            };

            Assert.Equal(0, await repl.RunAsync());
            path = repl.SessionFilePath;
            Assert.Contains($"cannot record profile switch in {repl.SessionFilePath}: disk full", stderr.ToString());
            Assert.DoesNotContain("Switched to profile", stdout.ToString());

            // Nothing changed: profile, name, client and session stay as they were.
            Assert.Equal("ds", repl.CurrentProfileName);
            Assert.Equal("deepseek-flash", repl.CurrentProfile.ModelId);
            Assert.Equal("deepseek-flash", repl.Session.CurrentProfile.ModelId);
            Assert.Same(clientBefore, repl.Client);

            // The provider built for the failed switch was disposed; the current one is still live.
            Assert.Equal(2, created.Count);
            Assert.Equal(0, created[0].DisposeCount);
            Assert.Equal(1, created[1].DisposeCount);
        }
        Assert.Equal(1, created[0].DisposeCount);
        Assert.Equal(1, created[1].DisposeCount);

        // The following turn ran on the old model and is persisted; no profile event reached the file.
        Assert.Equal(2, handler.Bodies.Count);
        Assert.Equal("deepseek-flash", Model(handler.Bodies[1]));
        var lines = Lines(path);
        Assert.DoesNotContain(lines, l => l.GetProperty("t").GetString() == "event" && l.GetProperty("kind").GetString() == "profile");
        Assert.Contains(lines, l => l.GetProperty("t").GetString() == "msg"
            && l.GetProperty("msg").GetProperty("role").GetString() == "user"
            && l.GetProperty("msg").GetProperty("contents")[0].GetProperty("text").GetString() == "more");

        // Unmatched writes went through unchanged: the file still loads.
        var (store, loaded) = SessionStore.Open(path);
        store.Dispose();
        Assert.Equal(4, loaded.Units.Count);
        Assert.Equal("ds", loaded.ProfileName);
    }

    [Fact]
    public async Task SlashProfile_Success_WritesOneAppend_DisposesPreviousProviderOnce_CurrentOnReplDispose()
    {
        var handler = new ScriptedHandler([Content("hi")], [Content("again")]);
        var created = new List<TrackedClient>();
        var stdout = new StringWriter();
        var profileWrites = new List<string>();
        string path;
        await using (var repl = await CreateTrackedReplAsync(handler, "hello\n/profile other\nmore\n/exit\n", created, stdout))
        {
            handler.OnRequest = n =>
            {
                if (n == 1)
                {
                    SessionStoreFaults.FailWrites(repl.Session.Store!, text =>
                    {
                        if (text.Contains("\"kind\":\"profile\"") || text.Contains("\"kind\":\"prefix\"")) profileWrites.Add(text);
                        return false;
                    }, () => new IOException("unused"));
                }
            };

            Assert.Equal(0, await repl.RunAsync());
            path = repl.SessionFilePath;
            Assert.Contains("Switched to profile 'other'", stdout.ToString());
            Assert.Equal("other", repl.CurrentProfileName);
            Assert.Equal("other-model", Model(handler.Bodies[1]));

            Assert.Equal(2, created.Count);
            Assert.Equal(1, created[0].DisposeCount);
            Assert.Equal(0, created[1].DisposeCount);
            Assert.Same(created[1], repl.Client.GetService<TrackedClient>());
        }
        Assert.Equal(1, created[0].DisposeCount);
        Assert.Equal(1, created[1].DisposeCount);

        var write = Assert.Single(profileWrites);
        Assert.Contains("\"name\":\"other\"", write);
        Assert.Contains(Lines(path), l => l.GetProperty("t").GetString() == "event" && l.GetProperty("kind").GetString() == "profile");
    }

    [Fact]
    public async Task SlashProfile_FactoryThrows_NothingChanges()
    {
        var handler = new ScriptedHandler([Content("hi")], [Content("again")]);
        var created = new List<TrackedClient>();
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        string path;
        await using (var repl = await CreateTrackedReplAsync(handler, "hello\n/profile other\nmore\n/exit\n", created, stdout, stderr, failOnCall: 2))
        {
            var clientBefore = repl.Client;
            Assert.Equal(0, await repl.RunAsync());
            path = repl.SessionFilePath;

            Assert.Contains("Cannot switch to profile 'other': factory boom", stderr.ToString());
            Assert.Contains("Available profiles:", stdout.ToString());
            Assert.DoesNotContain("Switched to profile", stdout.ToString());
            Assert.Equal("ds", repl.CurrentProfileName);
            Assert.Equal("deepseek-flash", repl.CurrentProfile.ModelId);
            Assert.Same(clientBefore, repl.Client);
            Assert.Equal(0, Assert.Single(created).DisposeCount);
        }

        Assert.Equal("deepseek-flash", Model(handler.Bodies[1]));
        Assert.DoesNotContain(Lines(path), l => l.GetProperty("t").GetString() == "event" && l.GetProperty("kind").GetString() == "profile");
    }

    [Fact]
    public async Task DefaultClient_OwnsItsHandler_SwitchAndDisposeReleaseBothHandlers()
    {
        var first = new ScriptedHandler();
        var second = new ScriptedHandler();
        var handlers = new Queue<ScriptedHandler>([first, second]);
        var settings = CreateSettings();
        var stdout = new StringWriter();
        await using (var repl = await Repl.CreateAsync(_projectRoot, settings, settings.Profiles!["ds"],
            new ConsoleTerminal(new StringReader("/profile other\n/exit\n"), stdout, new StringWriter()),
            new ReplOptions { SessionFolder = _sessionFolder, ProfileName = "ds",
            SessionClientFactory = (p, ids) => Repl.CreateDefaultClient(p, ids, handlers.Dequeue()) }))
        {
            Assert.Equal(0, await repl.RunAsync());
            Assert.Contains("Switched to profile 'other'", stdout.ToString());
            Assert.Equal(1, first.DisposeCount);
            Assert.Equal(0, second.DisposeCount);
        }

        Assert.Equal(1, first.DisposeCount);
        Assert.Equal(1, second.DisposeCount);
    }

    [Fact]
    public async Task DefaultFactory_ClientSharesSessionCallIds_AtStartup_AfterProfileSwitch_AndAfterResume()
    {
        var (id, _, _) = await PersistToolSessionAsync();
        var settings = CreateSettings();
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        await using var repl = await Repl.CreateAsync(_projectRoot, settings, settings.Profiles!["ds"],
            new ConsoleTerminal(new StringReader("/profile other\n/exit\n"), stdout, stderr),
            new ReplOptions { SessionFolder = _sessionFolder, ProfileName = "ds" });

        Assert.Same(repl.SessionCallIds, repl.Client.GetService<ChatCompletionsClient>()!.SessionCallIds);

        Assert.Equal(0, await repl.RunAsync());
        Assert.Contains("Switched to profile 'other'", stdout.ToString());
        Assert.Same(repl.SessionCallIds, repl.Client.GetService<ChatCompletionsClient>()!.SessionCallIds);

        Assert.True(await repl.ResumeAsync(id, null), stderr.ToString());
        Assert.Contains("call_r1", repl.SessionCallIds);
        Assert.Same(repl.SessionCallIds, repl.Client.GetService<ChatCompletionsClient>()!.SessionCallIds);
    }

    [Fact]
    public async Task Constructor_BothFactories_Throws()
    {
        var settings = CreateSettings();
        await Assert.ThrowsAsync<ArgumentException>(() => Repl.CreateAsync(_projectRoot, settings, settings.Profiles!["ds"],
            new ConsoleTerminal(new StringReader(""), new StringWriter(), new StringWriter()),
            new ReplOptions { ClientFactory = p => new ChatCompletionsClient(new HttpClient(), p),
            SessionFolder = _sessionFolder,
            SessionClientFactory = (p, ids) => Repl.CreateDefaultClient(p, ids) }));
    }

    [Fact]
    public async Task CallIdReuse_AcrossSlashProfile_IsSynthesized_AndEveryClientSharesTheSessionSet()
    {
        string file = Path.Combine(_projectRoot, "a.txt");
        var handler = new ScriptedHandler(
            [ReadCall("call_r1", file)], [Content("alpha")],
            [ReadCall("call_r1", file)], [Content("still alpha")]);
        var clients = new List<ChatCompletionsClient>();
        var settings = CreateSettings();
        await using var repl = await Repl.CreateAsync(_projectRoot, settings, settings.Profiles!["ds"],
            new ConsoleTerminal(new StringReader("read it\n/profile other\nread again\n/exit\n"), new StringWriter(), new StringWriter()),
            new ReplOptions { SessionFolder = _sessionFolder, ProfileName = "ds",
            SessionClientFactory = (p, ids) =>
            {
                var client = (ChatCompletionsClient)Repl.CreateDefaultClient(p, ids, handler);
                clients.Add(client);
                return client;
            } });

        Assert.Equal(0, await repl.RunAsync());

        var callIds = repl.Session.Transcript.SelectMany(m => m.Contents.OfType<FunctionCallContent>()).Select(c => c.CallId).ToList();
        Assert.Equal(2, callIds.Count);
        Assert.Equal("call_r1", callIds[0]);
        Assert.NotEqual("call_r1", callIds[1]);
        Assert.False(string.IsNullOrEmpty(callIds[1]));

        // Each call's result carries the (synthesized) id of its call.
        var resultIds = repl.Session.Transcript.SelectMany(m => m.Contents.OfType<FunctionResultContent>()).Select(r => r.CallId).ToList();
        Assert.Equal(callIds, resultIds);

        Assert.Equal(2, clients.Count);
        Assert.All(clients, c => Assert.Same(repl.SessionCallIds, c.SessionCallIds));
        Assert.Same(repl.SessionCallIds, repl.Client.GetService<ChatCompletionsClient>()!.SessionCallIds);
    }

    [Fact]
    public async Task CallIdReuse_AfterResume_IsSynthesized_SetSeededFromRestoredHistory()
    {
        var (id, _, _) = await PersistToolSessionAsync();
        string file = Path.Combine(_projectRoot, "a.txt");
        var handler = new ScriptedHandler([ReadCall("call_r1", file)], [Content("alpha")]);
        var clients = new List<ChatCompletionsClient>();
        var settings = CreateSettings();
        var stderr = new StringWriter();
        await using var repl = await Repl.CreateAsync(_projectRoot, settings, settings.Profiles!["ds"],
            new ConsoleTerminal(new StringReader("read again\n/exit\n"), new StringWriter(), stderr),
            new ReplOptions { SessionFolder = _sessionFolder, ProfileName = "ds",
            SessionClientFactory = (p, ids) =>
            {
                var client = (ChatCompletionsClient)Repl.CreateDefaultClient(p, ids, handler);
                clients.Add(client);
                return client;
            } });

        var setBefore = repl.SessionCallIds;
        Assert.True(await repl.ResumeAsync(id, null), stderr.ToString());
        Assert.NotSame(setBefore, repl.SessionCallIds);
        Assert.Contains("call_r1", repl.SessionCallIds);
        Assert.Same(repl.SessionCallIds, repl.Client.GetService<ChatCompletionsClient>()!.SessionCallIds);

        Assert.Equal(0, await repl.RunAsync());

        var callIds = repl.Session.Transcript.SelectMany(m => m.Contents.OfType<FunctionCallContent>()).Select(c => c.CallId).ToList();
        Assert.Equal(2, callIds.Count);
        Assert.Equal("call_r1", callIds[0]);
        Assert.NotEqual("call_r1", callIds[1]);
        Assert.Same(repl.SessionCallIds, clients[^1].SessionCallIds);
    }

    [Fact]
    public async Task Resume_Success_DisposesPreviousProvider_AndReleasesPreviousStore()
    {
        var (id, _, _) = await PersistToolSessionAsync();
        var created = new List<TrackedClient>();
        await using var repl = await CreateTrackedReplAsync(new ScriptedHandler(), "", created);

        Assert.True(await repl.ResumeAsync(id, null));
        Assert.Equal(2, created.Count);
        Assert.Equal(1, created[0].DisposeCount);
        Assert.Equal(0, created[1].DisposeCount);
        Assert.Same(created[1], repl.Client.GetService<TrackedClient>());

        await repl.DisposeAsync();
        Assert.Equal(1, created[1].DisposeCount);
        await repl.DisposeAsync();
        Assert.Equal(1, created[1].DisposeCount);
    }

    [Fact]
    public async Task Resume_FactoryThrows_KeepsCurrentSession_DisposesOpenedStore()
    {
        var (id, path, _) = await PersistToolSessionAsync();
        var created = new List<TrackedClient>();
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        await using var repl = await CreateTrackedReplAsync(new ScriptedHandler(), "", created, stdout, stderr, failOnCall: 2);
        string sessionBefore = repl.Session.SessionId;
        string fileBefore = repl.SessionFilePath;
        var clientBefore = repl.Client;
        var callIdsBefore = repl.SessionCallIds;

        Assert.False(await repl.ResumeAsync(id, "other"));

        Assert.Contains($"cannot resume session {path}: factory boom", stderr.ToString());
        Assert.DoesNotContain("Resumed session", stdout.ToString());
        Assert.Equal(sessionBefore, repl.Session.SessionId);
        Assert.Equal(fileBefore, repl.SessionFilePath);
        Assert.Equal("ds", repl.CurrentProfileName);
        Assert.Equal("deepseek-flash", repl.CurrentProfile.ModelId);
        Assert.Same(clientBefore, repl.Client);
        Assert.Same(callIdsBefore, repl.SessionCallIds);
        Assert.Equal(0, Assert.Single(created).DisposeCount);

        // The opened store was released and nothing was written to the resumed file.
        var (store, loaded) = SessionStore.Open(path);
        store.Dispose();
        Assert.Equal("ds", loaded.ProfileName);
        Assert.DoesNotContain(Lines(path), l => l.GetProperty("t").GetString() == "event" && l.GetProperty("kind").GetString() == "profile");
    }

    [Fact]
    public async Task Resume_ProfileMissing_DisposesOpenedStore()
    {
        var (id, path, _) = await PersistToolSessionAsync();
        var stderr = new StringWriter();
        await using var repl = await CreateReplAsync(new ScriptedHandler(), "", stderr: stderr);

        Assert.False(await repl.ResumeAsync(id, "nope"));
        Assert.Contains("'nope' not found", stderr.ToString());

        var (store, _) = SessionStore.Open(path);
        store.Dispose();
    }

    [Fact]
    public async Task SlashProfile_UnknownPromptVariant_FailsClosed_StateUnchanged()
    {
        var settings = CreateSettings();
        settings.Profiles!["bad"] = settings.Profiles["ds"] with { PromptVariant = "nosuch" };

        var handler = new ScriptedHandler([Content("hi")], [Content("again")]);
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        string path;
        await using (var repl = await CreateReplAsync(handler, "hello\n/profile bad\nmore\n/exit\n", stdout, stderr, settings))
        {
            var clientBefore = repl.Client;
            string sessionBefore = repl.Session.SessionId;
            Assert.Equal(0, await repl.RunAsync());
            path = repl.SessionFilePath;

            Assert.Contains("Cannot switch to profile 'bad': Unknown prompt variant 'nosuch'", stderr.ToString());
            Assert.Contains("Available profiles:", stdout.ToString());
            Assert.DoesNotContain("Switched", stdout.ToString());
            Assert.Equal("ds", repl.CurrentProfileName);
            Assert.Equal("deepseek-flash", repl.CurrentProfile.ModelId);
            Assert.Equal("deepseek-flash", repl.Session.CurrentProfile.ModelId);
            Assert.Equal(sessionBefore, repl.Session.SessionId);
            Assert.Same(clientBefore, repl.Client);
        }

        Assert.Equal("deepseek-flash", Model(handler.Bodies[1]));
        Assert.DoesNotContain(Lines(path), l => l.GetProperty("t").GetString() == "event" && l.GetProperty("kind").GetString() == "profile");
    }

    [Fact]
    public async Task SlashProfile_UnsetEnvironmentVariable_FailsClosed_NamingVariable()
    {
        string unsetVar = "DW17_UNSET_" + Guid.NewGuid().ToString("N");
        var settings = CreateSettings();
        settings.Profiles!["envp"] = settings.Profiles["ds"] with { ApiKey = "${" + unsetVar + "}" };

        var handler = new ScriptedHandler([Content("hi")], [Content("again")]);
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        string path;
        await using (var repl = await CreateReplAsync(handler, "hello\n/profile envp\nmore\n/exit\n", stdout, stderr, settings))
        {
            var clientBefore = repl.Client;
            string sessionBefore = repl.Session.SessionId;
            Assert.Equal(0, await repl.RunAsync());
            path = repl.SessionFilePath;

            Assert.Contains("Cannot switch to profile 'envp'", stderr.ToString());
            Assert.Contains(unsetVar, stderr.ToString());
            Assert.DoesNotContain("Switched", stdout.ToString());
            Assert.Equal("ds", repl.CurrentProfileName);
            Assert.Equal("deepseek-flash", repl.CurrentProfile.ModelId);
            Assert.Equal("deepseek-flash", repl.Session.CurrentProfile.ModelId);
            Assert.Equal(sessionBefore, repl.Session.SessionId);
            Assert.Same(clientBefore, repl.Client);
        }

        Assert.Equal("deepseek-flash", Model(handler.Bodies[1]));
        Assert.DoesNotContain(Lines(path), l => l.GetProperty("t").GetString() == "event" && l.GetProperty("kind").GetString() == "profile");
    }

    [Fact]
    public async Task SlashProfile_NoArgument_PrintsUsageAndCurrentProfile()
    {
        var stdout = new StringWriter();
        await using var repl = await CreateReplAsync(new ScriptedHandler(), "/profile\n/exit\n", stdout);

        Assert.Equal(0, await repl.RunAsync());

        Assert.Contains("Usage: /profile <name>", stdout.ToString());
        Assert.Contains("Current profile: ds (deepseek-flash)", stdout.ToString());
        Assert.Equal("ds", repl.CurrentProfileName);
    }

    [Fact]
    public async Task SlashProfile_NoArgument_AfterSwitch_PrintsUpdatedProfileAndModel()
    {
        var stdout = new StringWriter();
        await using var repl = await CreateReplAsync(new ScriptedHandler(), "/profile other\n/profile\n/exit\n", stdout);

        Assert.Equal(0, await repl.RunAsync());

        Assert.Contains("Current profile: other (other-model)", stdout.ToString());
        Assert.Equal("other", repl.CurrentProfileName);
    }

    [Fact]
    public async Task Resume_UnknownPromptVariant_KeepsCurrentSession_ReleasesStore()
    {
        var (id, path, _) = await PersistToolSessionAsync();
        var settings = CreateSettings();
        settings.Profiles!["bad"] = settings.Profiles["ds"] with { PromptVariant = "nosuch" };

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        await using var repl = await CreateReplAsync(new ScriptedHandler(), "", stdout, stderr, settings);
        string sessionBefore = repl.Session.SessionId;
        string fileBefore = repl.SessionFilePath;
        var clientBefore = repl.Client;

        Assert.False(await repl.ResumeAsync(id, "bad"));

        Assert.Contains($"cannot resume session {path}: Unknown prompt variant 'nosuch'", stderr.ToString());
        Assert.DoesNotContain("Resumed session", stdout.ToString());
        Assert.Equal(sessionBefore, repl.Session.SessionId);
        Assert.Equal(fileBefore, repl.SessionFilePath);
        Assert.Equal("ds", repl.CurrentProfileName);
        Assert.Same(clientBefore, repl.Client);

        var (store, loaded) = SessionStore.Open(path);
        store.Dispose();
        Assert.Equal("ds", loaded.ProfileName);
        Assert.DoesNotContain(Lines(path), l => l.GetProperty("t").GetString() == "event" && l.GetProperty("kind").GetString() == "profile");
    }

    [Fact]
    public async Task Resume_UnsetEnvironmentVariable_FailsNamingProfile_ReleasesStore()
    {
        string unsetVar = "DW17_UNSET_" + Guid.NewGuid().ToString("N");
        var (id, path, _) = await PersistToolSessionAsync();
        var settings = CreateSettings();
        settings.Profiles!["envp"] = settings.Profiles["ds"] with { ApiKey = "${" + unsetVar + "}" };

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        await using var repl = await CreateReplAsync(new ScriptedHandler(), "", stdout, stderr, settings);
        string sessionBefore = repl.Session.SessionId;
        string fileBefore = repl.SessionFilePath;
        var clientBefore = repl.Client;

        Assert.False(await repl.ResumeAsync(id, "envp"));

        Assert.Contains("Cannot use profile 'envp'", stderr.ToString());
        Assert.Contains(unsetVar, stderr.ToString());
        Assert.DoesNotContain("Resumed session", stdout.ToString());
        Assert.Equal(sessionBefore, repl.Session.SessionId);
        Assert.Equal(fileBefore, repl.SessionFilePath);
        Assert.Equal("ds", repl.CurrentProfileName);
        Assert.Same(clientBefore, repl.Client);

        var (store, loaded) = SessionStore.Open(path);
        store.Dispose();
        Assert.Equal("ds", loaded.ProfileName);
        Assert.DoesNotContain(Lines(path), l => l.GetProperty("t").GetString() == "event" && l.GetProperty("kind").GetString() == "profile");
    }

    // DW-138: the resume error labels the profile name, both in its own text and in the exception message.
    [Fact]
    public async Task Resume_UnsetEnvironmentVariable_LabelsProfileName()
    {
        string unsetVar = "DW138_UNSET_" + Guid.NewGuid().ToString("N");
        const string profileName = "p\u001b\u202e";
        var (id, _, _) = await PersistToolSessionAsync();
        var settings = CreateSettings();
        settings.Profiles![profileName] = settings.Profiles["ds"] with { ApiKey = "${" + unsetVar + "}" };

        var stderr = new StringWriter();
        await using var repl = await CreateReplAsync(new ScriptedHandler(), "", new StringWriter(), stderr, settings);

        Assert.False(await repl.ResumeAsync(id, profileName));

        string error = stderr.ToString();
        Assert.Contains(
            $"Cannot use profile 'p__': Environment variable '{unsetVar}' referenced in profile 'p__' is not set.",
            error);
        foreach (string line in error.Split('\n'))
            McpSettingsTests.AssertSafeLabelText(line.TrimEnd('\r'));
    }

    // DW-144: the Resumed session line labels the profile name; the REPL keeps the stored name.
    [Fact]
    public async Task Resume_EscapedProfileName_LabelsProfileNameInResumedLine()
    {
        const string profileName = "p\u001b\u202e";
        var (id, _, _) = await PersistToolSessionAsync();
        var settings = CreateSettings();
        settings.Profiles![profileName] = settings.Profiles["ds"] with { ModelId = "m\u001bid" };

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        await using var repl = await CreateReplAsync(new ScriptedHandler(), "", stdout, stderr, settings);

        Assert.True(await repl.ResumeAsync(id, profileName));

        string[] outLines = stdout.ToString().Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        Assert.Contains($"Resumed session {id} (4 messages, profile 'p__', mode 'ask').", outLines);
        foreach (string line in outLines.Concat(stderr.ToString().Split('\n').Select(l => l.TrimEnd('\r'))))
            McpSettingsTests.AssertSafeLabelText(line);
        Assert.Equal(profileName, repl.CurrentProfileName);
    }

    // DW-147: the Resumed session line labels the header's session id; the session keeps the stored id.
    [Fact]
    public async Task Resume_EscapedHeaderSessionId_LabelsSessionIdInResumedLine()
    {
        var (id, path, _) = await PersistToolSessionAsync();
        var lines = File.ReadAllLines(path);
        var header = System.Text.Json.Nodes.JsonNode.Parse(lines[0])!.AsObject();
        header["sessionId"] = id + "\u001b\u202e";
        lines[0] = header.ToJsonString();
        File.WriteAllText(path, string.Join("\n", lines) + "\n");

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        await using var repl = await CreateReplAsync(new ScriptedHandler(), "", stdout, stderr);

        Assert.True(await repl.ResumeAsync(id, null), stderr.ToString());

        string[] outLines = stdout.ToString().Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        Assert.Contains($"Resumed session {id}__ (4 messages, profile 'ds', mode 'ask').", outLines);
        foreach (string line in outLines.Concat(stderr.ToString().Split('\n').Select(l => l.TrimEnd('\r'))))
            McpSettingsTests.AssertSafeLabelText(line);
        Assert.Equal(id + "\u001b\u202e", repl.Session.SessionId);
    }

    // DW-151: the session file corrupt error labels the header schema, line type and message role it quotes.
    // DW-158: it also labels the unreadable-message exception text, which quotes an unknown content $type.
    [Theory]
    [InlineData("schema")]
    [InlineData("type")]
    [InlineData("role")]
    [InlineData("$type")]
    public async Task Resume_EscapedCorruptReasonText_IsLabelled(string field)
    {
        var (id, path, _) = await PersistToolSessionAsync();
        var lines = File.ReadAllLines(path);
        string expected;
        if (field == "schema")
        {
            var header = System.Text.Json.Nodes.JsonNode.Parse(lines[0])!.AsObject();
            header["schema"] = "codeninja.session\u001b\u202e";
            lines[0] = header.ToJsonString();
            expected = "line 1: unsupported schema 'codeninja.session__' version 1";
        }
        else
        {
            var message = System.Text.Json.Nodes.JsonNode.Parse(lines[2])!.AsObject();
            Assert.Equal("msg", message["t"]!.GetValue<string>());
            if (field == "type")
            {
                message["t"] = "x\u001b\u202e";
                expected = "line 3: unknown line type 'x__'";
            }
            else if (field == "role")
            {
                message["msg"]!["role"] = "x\u001b\u202e";
                expected = "line 3: unexpected role 'x__'";
            }
            else
            {
                // Replacing the value keeps $type the first property, which System.Text.Json needs to read it.
                message["msg"]!["contents"]![0]!["$type"] = "x\u001b\u202e";
                expected = "line 3: unreadable message: Read unrecognized type discriminator id 'x__'";
            }
            lines[2] = message.ToJsonString();
        }
        File.WriteAllText(path, string.Join("\n", lines) + "\n");

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        await using var repl = await CreateReplAsync(new ScriptedHandler(), "", stdout, stderr);
        string sessionBefore = repl.Session.SessionId;

        Assert.False(await repl.ResumeAsync(id, null));

        string[] errLines = stderr.ToString().Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        if (field == "$type")
        {
            // System.Text.Json appends the JSON path and position, so only the start of the line is fixed.
            Assert.Contains(errLines, l => l.StartsWith($"session file corrupt: {path}: {expected}", StringComparison.Ordinal));
        }
        else
        {
            Assert.Contains($"session file corrupt: {path}: {expected}", errLines);
        }
        foreach (string line in stdout.ToString().Split('\n').Select(l => l.TrimEnd('\r')).Concat(errLines))
            McpSettingsTests.AssertSafeLabelText(line);
        Assert.Equal(sessionBefore, repl.Session.SessionId);
    }

    // DW-159: a blank message role makes ChatRole throw ArgumentException; resume reports the line as corrupt.
    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("\t")]
    public async Task Resume_BlankMessageRole_ReportsCorrupt(string role)
    {
        var (id, path, _) = await PersistToolSessionAsync();
        var lines = File.ReadAllLines(path);
        var message = System.Text.Json.Nodes.JsonNode.Parse(lines[2])!.AsObject();
        Assert.Equal("msg", message["t"]!.GetValue<string>());
        message["msg"]!["role"] = role;
        lines[2] = message.ToJsonString();
        File.WriteAllText(path, string.Join("\n", lines) + "\n");

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        await using var repl = await CreateReplAsync(new ScriptedHandler(), "", stdout, stderr);
        string sessionBefore = repl.Session.SessionId;

        Assert.False(await repl.ResumeAsync(id, null));

        string[] errLines = stderr.ToString().Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        Assert.Contains(errLines, l => l.StartsWith($"session file corrupt: {path}: line 3: unreadable message: ", StringComparison.Ordinal));
        foreach (string line in stdout.ToString().Split('\n').Select(l => l.TrimEnd('\r')).Concat(errLines))
            McpSettingsTests.AssertSafeLabelText(line);
        Assert.Equal(sessionBefore, repl.Session.SessionId);
    }

    // A malformed data URI makes Microsoft.Extensions.AI throw UriFormatException; resume reports the line as corrupt.
    [Fact]
    public async Task Resume_MalformedDataUri_ReportsCorrupt()
    {
        var (id, path, _) = await PersistToolSessionAsync();
        var lines = File.ReadAllLines(path);
        var message = System.Text.Json.Nodes.JsonNode.Parse(lines[2])!.AsObject();
        Assert.Equal("msg", message["t"]!.GetValue<string>());
        message["msg"]!["contents"]![0] = System.Text.Json.Nodes.JsonNode.Parse("""{"$type":"data","uri":"data:bad"}""");
        lines[2] = message.ToJsonString();
        File.WriteAllText(path, string.Join("\n", lines) + "\n");

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        await using var repl = await CreateReplAsync(new ScriptedHandler(), "", stdout, stderr);
        string sessionBefore = repl.Session.SessionId;

        Assert.False(await repl.ResumeAsync(id, null));

        string[] errLines = stderr.ToString().Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        Assert.Contains(errLines, l => l.StartsWith($"session file corrupt: {path}: line 3: unreadable message: ", StringComparison.Ordinal));
        foreach (string line in stdout.ToString().Split('\n').Select(l => l.TrimEnd('\r')).Concat(errLines))
            McpSettingsTests.AssertSafeLabelText(line);
        Assert.Equal(sessionBefore, repl.Session.SessionId);
    }

    [Fact]
    public async Task Resume_NonGuidId_FailsWithSessionNotFound()
    {
        var stderr = new StringWriter();
        await using var repl = await CreateReplAsync(new ScriptedHandler(), "", stderr: stderr);
        string sessionBefore = repl.Session.SessionId;

        Assert.False(await repl.ResumeAsync("abc", null));

        Assert.Contains("session not found: abc", stderr.ToString());
        Assert.Equal(sessionBefore, repl.Session.SessionId);
    }

    [Theory]
    [InlineData("a\u001b\u202e", "session not found: a__")]
    [InlineData("a\u001b\nb", "session not found: a_ b")]
    public async Task Resume_IdWithControlAndFormatCharacters_EchoesASafeId(string id, string expected)
    {
        var stderr = new StringWriter();
        await using var repl = await CreateReplAsync(new ScriptedHandler(), "", stderr: stderr);
        string sessionBefore = repl.Session.SessionId;

        Assert.False(await repl.ResumeAsync(id, null));

        string line = Assert.Single(stderr.ToString().Split('\n').Select(l => l.TrimEnd('\r')), l => l.Length > 0);
        Assert.Equal(expected, line);
        McpSettingsTests.AssertSafeLabelText(line);
        Assert.Equal(sessionBefore, repl.Session.SessionId);
    }

    [Fact]
    public async Task SlashResume_PastedIdWithAFormatCharacterAndALineBreak_EchoesASafeIdOnOneLine()
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var handler = new ScriptedHandler();
        var keys = new Queue<ConsoleKeyInfo>(new object[] { Esc, "[200~/resume a\u202e\nb", Esc, "[201~", Enter, "/exit", Enter }
            .SelectMany(k => k is string text ? text.Select(c => new ConsoleKeyInfo(c, 0, false, false, false)) : [(ConsoleKeyInfo)k]));
        var terminal = new ConsoleTerminal(new StringReader(""), stdout, stderr, onExit: _ => { }, width: 80,
            readKey: () => keys.Count > 0 ? keys.Dequeue() : throw new InvalidOperationException("stdin closed"),
            keyAvailable: () => keys.Count > 0);
        await using var repl = await CreateReplAsync(handler, "", terminal: terminal);
        string sessionBefore = repl.Session.SessionId;

        await repl.RunAsync();

        string[] errLines = stderr.ToString().Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        Assert.Equal("session not found: a_ b", Assert.Single(errLines, l => l.Contains("session not found", StringComparison.Ordinal)));
        Assert.DoesNotContain("b", errLines);
        foreach (string line in errLines)
            McpSettingsTests.AssertSafeLabelText(line);
        Assert.Empty(handler.Bodies);
        Assert.Equal(sessionBefore, repl.Session.SessionId);
    }

    [Fact]
    public async Task SlashProfile_BeforeFirstPrompt_HeaderRecordsCurrentProfile()
    {
        var handler = new ScriptedHandler([Content("hi")]);
        string path;
        await using (var repl = await CreateReplAsync(handler, "/profile other\nhello\n/exit\n"))
        {
            await repl.RunAsync();
            path = repl.SessionFilePath;
        }

        var lines = Lines(path);
        Assert.Equal("other", lines[0].GetProperty("profile").GetString());
        Assert.DoesNotContain(lines, l => l.GetProperty("t").GetString() == "event" && l.GetProperty("kind").GetString() == "profile");
    }

    [Fact]
    public async Task SessionStoreWriteFailure_IsReportedAsTurnError_AndReplKeepsRunning()
    {
        // The session folder path is an existing regular file, so the session file cannot be created.
        string blocked = Path.Combine(_root, "not-a-folder");
        File.WriteAllText(blocked, "x");

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        await using var repl = await CreateReplAsync(new ScriptedHandler([Content("hi")]), "hello\n/help\n/exit\n", stdout, stderr, sessionFolder: blocked);

        Assert.Equal(0, await repl.RunAsync());
        Assert.Contains("Error:", stderr.ToString());
        Assert.Contains("Available commands:", stdout.ToString());
    }

    [Fact]
    public async Task Resume_UppercaseId_FindsLowercaseNamedSession()
    {
        var (id, _, persisted) = await PersistToolSessionAsync();

        await using var repl = await CreateReplAsync(new ScriptedHandler(), "");
        Assert.True(await repl.ResumeAsync(id.ToUpperInvariant(), null));
        Assert.Equal(id, repl.Session.SessionId);
        Assert.Equal(persisted, repl.Session.Transcript.Select(Json));
    }

    [Fact]
    public async Task SlashProfile_DifferentVariant_RecordsPrefixEvent_AndResumeReportsNoDrift()
    {
        // A variant that is not shipped, added to a temporary user prompt folder.
        var prompts = TempPrompts(out string userFolder);
        string variantName = "cntest" + Guid.NewGuid().ToString("N");
        File.WriteAllText(Path.Combine(userFolder, variantName + ".md"), "A different prompt variant for this test.");

        var settings = CreateSettings();
        settings.Profiles!["variant2"] = settings.Profiles["ds"] with { PromptVariant = variantName };

        var handler = new ScriptedHandler([Content("hi")]);
        string id;
        string path;
        var eventWrites = new List<string>();
        await using (var repl = await CreateReplAsync(handler, "hello\n/profile variant2\n/exit\n", settings: settings, prompts: prompts))
        {
            handler.OnRequest = n =>
            {
                if (n == 1)
                {
                    SessionStoreFaults.FailWrites(repl.Session.Store!, text =>
                    {
                        if (text.Contains("\"kind\":\"profile\"") || text.Contains("\"kind\":\"prefix\"")) eventWrites.Add(text);
                        return false;
                    }, () => new IOException("unused"));
                }
            };
            await repl.RunAsync();
            id = repl.Session.SessionId;
            path = repl.SessionFilePath;
        }

        // The profile and prefix events went out in one append, profile first.
        var write = Assert.Single(eventWrites);
        Assert.True(write.IndexOf("\"kind\":\"profile\"", StringComparison.Ordinal) < write.IndexOf("\"kind\":\"prefix\"", StringComparison.Ordinal));

        var prefixEvent = Assert.Single(Lines(path), l => l.GetProperty("t").GetString() == "event" && l.GetProperty("kind").GetString() == "prefix");
        string newVariant = PromptAssembler.BuildPrefixParts(_projectRoot, settings.Profiles["variant2"], prompts: prompts).Variant;
        Assert.Equal("A different prompt variant for this test.", newVariant);
        Assert.Equal(PrefixHashes.Hash(newVariant), prefixEvent.GetProperty("prefix").GetProperty("variant").GetString());

        var stderr = new StringWriter();
        await using (var resumed = await CreateReplAsync(new ScriptedHandler(), "", stderr: stderr, settings: settings, prompts: prompts))
        {
            Assert.True(await resumed.ResumeAsync(id, null));
            Assert.Equal("variant2", resumed.CurrentProfileName);
            Assert.DoesNotContain("prefix changed", stderr.ToString());
        }

        // Without the library, the REPL reads no prompt folder, so the added variant is unknown.
        var builtInStderr = new StringWriter();
        await using var builtIn = await CreateReplAsync(new ScriptedHandler(), "", stderr: builtInStderr, settings: settings);
        Assert.False(await builtIn.ResumeAsync(id, null));
        Assert.Contains($"Unknown prompt variant '{variantName}'", builtInStderr.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Resume_AfterTheUserPromptIsEdited_UsesTheEditedText_AndReportsTheVariantChange(bool slashResume)
    {
        var prompts = TempPrompts(out string userFolder);
        Assert.Empty(prompts.Seed());
        var settings = CreateSettings();
        settings.Profiles!["ds"] = settings.Profiles["ds"] with { PromptVariant = "glm" };

        var first = new ScriptedHandler([Content("hi")]);
        string id;
        await using (var repl = await CreateReplAsync(first, "hello\n/exit\n", settings: settings, prompts: prompts))
        {
            await repl.RunAsync();
            id = repl.Session.SessionId;
        }
        Assert.StartsWith(PromptVariants.GetVariant("glm").Trim() + "\n\n", SystemMessage(first.Bodies[0]));

        // The edit applies at the next resume, never inside a running session.
        string glm = Path.Combine(userFolder, "glm.md");
        File.WriteAllText(glm, "\nEDITED GLM PROMPT: answer in one line.\n");

        var handler = new ScriptedHandler([Content("again")]);
        var stderr = new StringWriter();
        if (slashResume)
        {
            await using var repl = await CreateReplAsync(handler, $"/resume {id}\nmore\n/exit\n", stderr: stderr, settings: settings, prompts: prompts);
            Assert.Equal(0, await repl.RunAsync());
        }
        else
        {
            await using var repl = await CreateReplAsync(handler, "more\n/exit\n", stderr: stderr, settings: settings, prompts: prompts);
            Assert.True(await repl.ResumeAsync(id, null));
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.Contains("prefix changed: variant (first request won't hit the cache)", stderr.ToString());
        Assert.StartsWith("EDITED GLM PROMPT: answer in one line.\n\n", SystemMessage(handler.Bodies[0]));
    }

    [Fact]
    public async Task SlashProfile_ReadsThePromptFresh_ButARunningSessionKeepsItsPrefix()
    {
        var prompts = TempPrompts(out string userFolder);
        var settings = CreateSettings();
        settings.Profiles!["ds"] = settings.Profiles["ds"] with { PromptVariant = "glm" };
        settings.Profiles["other"] = settings.Profiles["other"] with { PromptVariant = "glm" };
        string glm = Path.Combine(userFolder, "glm.md");
        File.WriteAllText(glm, "FIRST GLM");

        var handler = new ScriptedHandler([Content("one")], [Content("two")], [Content("three")]);
        handler.OnRequest = n => { if (n == 1) File.WriteAllText(glm, "SECOND GLM"); };
        await using var repl = await CreateReplAsync(handler, "one\ntwo\n/profile other\nthree\n/exit\n", settings: settings, prompts: prompts);
        Assert.Equal(0, await repl.RunAsync());

        Assert.StartsWith("FIRST GLM\n\n", SystemMessage(handler.Bodies[0]));
        Assert.StartsWith("FIRST GLM\n\n", SystemMessage(handler.Bodies[1]));
        Assert.StartsWith("SECOND GLM\n\n", SystemMessage(handler.Bodies[2]));
    }
}
