using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Exceptions;
using CodeNinja.Providers;
using CodeNinja.Session;
using CodeNinja.Tests.Config;
using Microsoft.Extensions.AI;
using Xunit;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// Session persistence, resume and <c>/profile</c> through the REPL: what reaches the session file and the next
/// request, how a failed switch or resume leaves the current session, and which providers are released.
/// </summary>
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
        JsonSerializer.Serialize(new { choices = new[] { new { delta = new { reasoning_content = text } } } }, TestJson.Options);

    private static string Content(string text) =>
        FakeChatSse.Text(text);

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
                                function = new { name = "Read", arguments = JsonSerializer.Serialize(new { file_path = filePath }, TestJson.Options) }
                            }
                        }
                    },
                    finish_reason = "tool_calls"
                }
            }
        }, TestJson.Options);

    private static Settings CreateSettings() => new(
        DefaultProfile: "ds",
        Profiles: [
            new Profile("ds", Model: "deepseek-flash", Endpoint: "https://api.deepseek.com/v1", ApiKey: "k", PromptVariant: "deepseek"),
            new Profile("other", Model: "other-model", Endpoint: "https://q.example.com", ApiKey: "k", PromptVariant: "deepseek")
        ],
        Tools: new ToolSettings(MaxIterations: 5));

    /// <summary>
    /// Settings with a profile that cannot be used (or, for <c>factory</c>, whose provider the tracked factory fails to
    /// build), the profile's name and a word the error names.
    /// </summary>
    private static (Settings Settings, string Target, string Reason) Unusable(string failure)
    {
        var settings = CreateSettings();
        string unset = "CN_RESUME_UNSET_" + Guid.NewGuid().ToString("N");
        switch (failure)
        {
            case "factory":
                return (settings, "other", "factory boom");
            case "variant":
                settings.Profiles!.Add(settings.ProfileNamed("ds") with { Name = "bad", PromptVariant = "nosuch" });
                return (settings, "bad", "nosuch");
            case "env":
                settings.Profiles!.Add(settings.ProfileNamed("ds") with { Name = "envp", ApiKey = "${" + unset + "}" });
                return (settings, "envp", unset);
            default:
                return (settings, "nope", "nope");
        }
    }

    private async Task<Repl> CreateReplAsync(ScriptedHandler handler, string input, StringWriter? stdout = null, StringWriter? stderr = null,
        string? sessionFolder = null)
    {
        var settings = CreateSettings();
        return await TestRepl.CreateAsync(_projectRoot, settings, settings.ProfileNamed("ds"),
            new ConsoleTerminal(new StringReader(input), stdout ?? new StringWriter(), stderr ?? new StringWriter()),
            new ReplOptions { ClientFactory = p => new ChatCompletionsClient(new HttpClient(handler), p),
            SessionFolder = sessionFolder ?? _sessionFolder,
            ProfileName = "ds" });
    }

    /// <summary>
    /// A provider client wrapper that counts the requests it serves and its disposals (and disposes the wrapped client).
    /// </summary>
    private sealed class TrackedClient(IChatClient inner) : DelegatingChatClient(inner)
    {
        public int DisposeCount { get; private set; }
        public int Requests { get; private set; }

        public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Requests++;
            return base.GetResponseAsync(messages, options, cancellationToken);
        }

        public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Requests++;
            return base.GetStreamingResponseAsync(messages, options, cancellationToken);
        }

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
        StringWriter? stderr = null, Settings? settings = null, int? failOnCall = null)
    {
        settings ??= CreateSettings();
        int calls = 0;
        return await TestRepl.CreateAsync(_projectRoot, settings, settings.ProfileNamed("ds"),
            new ConsoleTerminal(new StringReader(input), new StringWriter(), stderr ?? new StringWriter()),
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

    private static List<JsonElement> Messages(string body)
    {
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("messages").EnumerateArray().Select(m => m.Clone()).ToList();
    }

    private static List<string> Roles(string body) => Messages(body).Select(m => m.GetProperty("role").GetString()!).ToList();

    private static string Json(ChatMessage m) => JsonSerializer.Serialize(m, AIJsonUtilities.DefaultOptions);

    private static string[] Lines(StringWriter writer) => writer.ToString().Split('\n').Select(l => l.TrimEnd('\r')).ToArray();

    /// <summary>
    /// Runs one prompt with a DeepSeek tool round (reasoning + Read call, then reasoning + answer) and exits; returns the
    /// session's id and file.
    /// </summary>
    private async Task<(string Id, string Path)> PersistToolSessionAsync()
    {
        var handler = new ScriptedHandler(
            [Reasoning("I should read a.txt"), ReadCall("call_r1", Path.Combine(_projectRoot, "a.txt"))],
            [Reasoning("Now I know"), Content("It says alpha.")]);
        await using (var repl = await CreateReplAsync(handler, "what is in a.txt?\n/exit\n"))
            await repl.RunAsync();
        string path = SessionFiles.Single(_sessionFolder);
        return (SessionFiles.IdOf(path), path);
    }

    [Fact]
    public async Task Persist_WritesHeaderThenOneMsgLinePerMessage_EachUnitBeforeTheNext()
    {
        string? fileAtSecondRequest = null;
        long persisted = -1;
        var handler = new ScriptedHandler(
            [Reasoning("I should read a.txt"), ReadCall("call_r1", Path.Combine(_projectRoot, "a.txt"))],
            [Reasoning("Now I know"), Content("It says alpha.")]);
        await using (var repl = await CreateReplAsync(handler, "what is in a.txt?\n/exit\n"))
        {
            handler.OnRequest = n =>
            {
                if (n != 2) return;
                string transcript = SessionFiles.Single(_sessionFolder);
                // Seeking the owner's stream for a snapshot can itself flush buffered writes.
                persisted = new FileInfo(transcript).Length;
                fileAtSecondRequest = LockedFile.Read(transcript, repl);
            };
            Assert.Equal(0, await repl.RunAsync());
        }

        // The tool round's unit (assistant + results) was on disk before the next request started.
        Assert.NotNull(fileAtSecondRequest);
        Assert.Equal(persisted, Encoding.UTF8.GetByteCount(fileAtSecondRequest));
        Assert.Equal(5, fileAtSecondRequest.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);

        // One file in the session folder, named by the session's version-7 id.
        string path = SessionFiles.Single(_sessionFolder);
        Assert.Equal(_sessionFolder, Path.GetDirectoryName(path));
        Assert.True(Guid.TryParse(SessionFiles.IdOf(path), out var id));
        Assert.Equal(7, id.Version);

        var lines = SessionFiles.Lines(path);
        Assert.Equal(["header", "event", "msg", "msg", "msg", "msg"], lines.Select(l => l.GetProperty("t").GetString()));
        Assert.Equal("mode", lines[1].GetProperty("kind").GetString());
        Assert.Equal(SessionFiles.IdOf(path), lines[0].GetProperty("sessionId").GetString());
        Assert.Equal("ds", lines[0].GetProperty("profile").GetString());
        Assert.Equal(_projectRoot, lines[0].GetProperty("cwd").GetString());
        Assert.Equal(["user", "assistant", "tool", "assistant"],
            lines.Skip(2).Select(l => l.GetProperty("msg").GetProperty("role").GetString()));
    }

    [Fact]
    public async Task Resume_SameProfile_RestoresTranscriptExactly_AndAppendsToSameFile_ReplayingReasoning()
    {
        var (id, path) = await PersistToolSessionAsync();
        var persisted = SessionFiles.Transcript(path).Select(Json).ToList();
        int linesBefore = SessionFiles.Lines(path).Count;

        var handler = new ScriptedHandler([Content("Still alpha.")]);
        var stderr = new StringWriter();
        await using (var repl = await CreateReplAsync(handler, "and now?\n/exit\n", stderr: stderr))
        {
            Assert.True(await repl.ResumeAsync(id, null));
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.DoesNotContain("prefix changed", stderr.ToString());

        // The turn appended its two messages to the same file, after the restored ones, unchanged.
        var lines = SessionFiles.Lines(path);
        Assert.Equal(linesBefore + 2, lines.Count);
        Assert.Single(lines, l => l.GetProperty("t").GetString() == "header");
        Assert.Single(SessionFiles.All(_sessionFolder));
        var transcript = SessionFiles.Transcript(path);
        Assert.Equal(6, transcript.Count);
        Assert.Equal(persisted, transcript.Take(4).Select(Json));

        // The next request carries the restored history on the same model, replaying reasoning_content for DeepSeek.
        string body = Assert.Single(handler.Bodies);
        Assert.Equal("deepseek-flash", Model(body));
        Assert.Equal(["system", "user", "assistant", "tool", "assistant", "user"], Roles(body));
        var messages = Messages(body);
        var toolCallMessage = messages.Single(m => m.GetProperty("role").GetString() == "assistant" && m.TryGetProperty("tool_calls", out _));
        Assert.Equal("call_r1", toolCallMessage.GetProperty("tool_calls")[0].GetProperty("id").GetString());
        Assert.Equal("I should read a.txt", toolCallMessage.GetProperty("reasoning_content").GetString());
        var finalAssistant = messages.Last(m => m.GetProperty("role").GetString() == "assistant");
        Assert.Equal("Now I know", finalAssistant.GetProperty("reasoning_content").GetString());

        // A restored string result goes out unquoted.
        var toolMessage = messages.Single(m => m.GetProperty("role").GetString() == "tool");
        Assert.False(toolMessage.GetProperty("content").GetString()!.StartsWith('"'));
        Assert.Contains("alpha", toolMessage.GetProperty("content").GetString());
    }

    [Fact]
    public async Task Resume_OtherOriginProfile_StripsReasoningInMemoryOnly_AndRecordsProfileEvent()
    {
        var (id, path) = await PersistToolSessionAsync();

        var handler = new ScriptedHandler([Content("on other")]);
        await using (var repl = await CreateReplAsync(handler, "next\n/exit\n"))
        {
            Assert.True(await repl.ResumeAsync(id, "other"));
            Assert.Equal(0, await repl.RunAsync());
        }

        // The next request goes to the other model with the recorded tool call but none of the recorded reasoning.
        string body = Assert.Single(handler.Bodies);
        Assert.Equal("other-model", Model(body));
        var assistants = Messages(body).Where(m => m.GetProperty("role").GetString() == "assistant").ToList();
        Assert.Equal(2, assistants.Count);
        Assert.Single(assistants, a => a.TryGetProperty("tool_calls", out _));
        Assert.DoesNotContain("I should read a.txt", body);
        Assert.DoesNotContain("Now I know", body);

        var profileEvent = Assert.Single(SessionFiles.Events(path, "profile"));
        Assert.Equal("other", profileEvent.GetProperty("name").GetString());

        // The file keeps the original reasoning.
        Assert.Contains(SessionFiles.Transcript(path),
            m => m.Contents.OfType<TextReasoningContent>().Any(r => r.Text == "I should read a.txt"));

        // Resuming again with the recorded (latest) profile keeps "other".
        var again = new ScriptedHandler([Content("still other")]);
        await using (var repl = await CreateReplAsync(again, "more\n/exit\n"))
        {
            Assert.True(await repl.ResumeAsync(id, null));
            Assert.Equal(0, await repl.RunAsync());
        }
        Assert.Equal("other-model", Model(Assert.Single(again.Bodies)));
    }

    [Fact]
    public async Task Resume_PrefixDrift_AppendsPrefixEvent_ReportsChangedParts_AndLogsCache()
    {
        File.WriteAllText(Path.Combine(_projectRoot, "AGENTS.md"), "Initial instructions.");
        var (id, path) = await PersistToolSessionAsync();
        File.WriteAllText(Path.Combine(_projectRoot, "AGENTS.md"), "Always answer in haiku.");

        var stderr = new StringWriter();
        await using (var repl = await CreateReplAsync(new ScriptedHandler(), "", stderr: stderr))
        {
            Assert.True(await repl.ResumeAsync(id, null));
        }

        // The notice names the changed part and no other.
        string notice = Assert.Single(Lines(stderr), l => l.Contains("prefix changed", StringComparison.Ordinal));
        Assert.Contains("instructions", notice);
        foreach (string part in new[] { "tools", "variant", "projectRoot", "typePrompt", "catalog", "repoMap" })
            Assert.DoesNotContain(part, notice);

        // The appended prefix event differs from the header's recorded prefix in the instructions hash only.
        var lines = SessionFiles.Lines(path);
        var recorded = lines[0].GetProperty("prefix");
        var current = Assert.Single(SessionFiles.Events(path, "prefix")).GetProperty("prefix");
        Assert.Equal(["instructions"], recorded.EnumerateObject()
            .Where(p => p.Value.GetString() != current.GetProperty(p.Name).GetString())
            .Select(p => p.Name));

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
    public async Task SlashResume_Failure_KeepsCurrentSession_Success_SwitchesToIt()
    {
        var (id, path) = await PersistToolSessionAsync();
        var persisted = SessionFiles.Transcript(path).Select(Json).ToList();
        string unknown = Guid.CreateVersion7().ToString();

        // A failed /resume keeps the fresh session: the next prompt goes out without history and starts its own file.
        var handler = new ScriptedHandler([Content("hi")]);
        var stderr = new StringWriter();
        await using (var repl = await CreateReplAsync(handler, $"/resume {unknown}\nhello\n/exit\n", stderr: stderr))
            Assert.Equal(0, await repl.RunAsync());

        Assert.Contains(unknown, stderr.ToString());
        Assert.Equal(["system", "user"], Roles(Assert.Single(handler.Bodies)));
        string fresh = Assert.Single(SessionFiles.All(_sessionFolder), f => f != path);
        Assert.Equal(["user", "assistant"], SessionFiles.Transcript(fresh).Select(m => m.Role.Value));
        Assert.Equal(persisted, SessionFiles.Transcript(path).Select(Json));

        // A successful one switches to it: the next prompt carries its history and appends to its file.
        var resumed = new ScriptedHandler([Content("again")]);
        await using (var repl = await CreateReplAsync(resumed, $"/resume {id}\nmore\n/exit\n"))
            Assert.Equal(0, await repl.RunAsync());

        Assert.Equal(["system", "user", "assistant", "tool", "assistant", "user"], Roles(Assert.Single(resumed.Bodies)));
        Assert.Equal(2, SessionFiles.All(_sessionFolder).Count);
        var transcript = SessionFiles.Transcript(path);
        Assert.Equal(6, transcript.Count);
        Assert.Equal(persisted, transcript.Take(4).Select(Json));
    }

    [Fact]
    public async Task SlashProfile_Success_WritesOneAppend_DisposesPreviousProviderOnce_CurrentOnReplDispose()
    {
        var handler = new ScriptedHandler([Content("hi")], [Content("again")]);
        var created = new List<TrackedClient>();
        await using (var repl = await CreateTrackedReplAsync(handler, "hello\n/profile other\nmore\n/exit\n", created))
        {
            Assert.Equal(0, await repl.RunAsync());

            // The switch built one provider, which served the next turn, and released the previous one once.
            Assert.Equal(2, created.Count);
            Assert.Equal((1, 1), (created[0].Requests, created[1].Requests));
            Assert.Equal(1, created[0].DisposeCount);
            Assert.Equal(0, created[1].DisposeCount);
        }
        Assert.Equal(1, created[0].DisposeCount);
        Assert.Equal(1, created[1].DisposeCount);
        Assert.Equal("other-model", Model(handler.Bodies[1]));

        // One profile event, recorded between the turns.
        var lines = SessionFiles.Lines(SessionFiles.Single(_sessionFolder));
        int profile = lines.ToList().FindIndex(l => l.GetProperty("t").GetString() == "event" && l.GetProperty("kind").GetString() == "profile");
        Assert.Single(lines, l => l.GetProperty("t").GetString() == "event" && l.GetProperty("kind").GetString() == "profile");
        Assert.Equal("other", lines[profile].GetProperty("name").GetString());
        var roles = lines.Select(l => l.GetProperty("t").GetString() == "msg" ? l.GetProperty("msg").GetProperty("role").GetString() : null).ToList();
        Assert.Equal(["user", "assistant"], roles.Take(profile).OfType<string>());
        Assert.Equal(["user", "assistant"], roles.Skip(profile + 1).OfType<string>());
    }

    [Theory]
    [InlineData("factory")]
    [InlineData("variant")]
    [InlineData("env")]
    public async Task SlashProfile_Failure_ChangesNothing_AndTheNextTurnUsesTheOldModel(string failure)
    {
        var (settings, target, reason) = Unusable(failure);
        var handler = new ScriptedHandler([Content("hi")], [Content("again")]);
        var created = new List<TrackedClient>();
        var stderr = new StringWriter();
        await using (var repl = await CreateTrackedReplAsync(handler, $"hello\n/profile {target}\nmore\n/exit\n", created,
            stderr, settings, failOnCall: failure == "factory" ? 2 : null))
        {
            Assert.Equal(0, await repl.RunAsync());

            // The first provider served both turns and stays live; one built for the failed switch was released.
            Assert.Equal(2, created[0].Requests);
            Assert.Equal(0, created[0].DisposeCount);
            Assert.All(created.Skip(1), c => Assert.Equal((0, 1), (c.Requests, c.DisposeCount)));
        }

        Assert.Contains(target, stderr.ToString());
        Assert.Contains(reason, stderr.ToString());
        Assert.Equal("deepseek-flash", Model(handler.Bodies[1]));
        string path = SessionFiles.Single(_sessionFolder);
        Assert.Empty(SessionFiles.Events(path, "profile"));
        Assert.Equal(4, SessionFiles.Transcript(path).Count);
    }

    [Theory]
    [InlineData("factory")]
    [InlineData("variant")]
    [InlineData("env")]
    [InlineData("missing")]
    public async Task Resume_Failure_KeepsTheCurrentSession_AndReleasesTheTarget(string failure)
    {
        var (id, path) = await PersistToolSessionAsync();
        string before = File.ReadAllText(path);
        var (settings, target, reason) = Unusable(failure);
        var handler = new ScriptedHandler([Content("hi")]);
        var created = new List<TrackedClient>();
        var stderr = new StringWriter();
        await using (var repl = await CreateTrackedReplAsync(handler, "hello\n/exit\n", created, stderr, settings,
            failOnCall: failure == "factory" ? 2 : null))
        {
            Assert.False(await repl.ResumeAsync(id, target));
            Assert.Contains(reason, stderr.ToString());

            // Nothing reached the target, and its file is free again: another REPL resumes it.
            Assert.Equal(before, File.ReadAllText(path));
            await using (var other = await CreateReplAsync(new ScriptedHandler(), ""))
                Assert.True(await other.ResumeAsync(id, null));

            // The next prompt runs in the current session, on its provider, without the target's history.
            Assert.Equal(0, await repl.RunAsync());
            Assert.Equal(1, created[0].Requests);
            Assert.All(created.Skip(1), c => Assert.Equal((0, 1), (c.Requests, c.DisposeCount)));
        }

        Assert.Equal(["system", "user"], Roles(Assert.Single(handler.Bodies)));
        Assert.Equal("deepseek-flash", Model(handler.Bodies[0]));
        Assert.Equal(before, File.ReadAllText(path));
        Assert.Single(SessionFiles.All(_sessionFolder), f => f != path);
    }

    [Fact]
    public async Task CallIdReuse_AfterResume_IsSynthesized_SetSeededFromRestoredHistory()
    {
        var (id, path) = await PersistToolSessionAsync();
        string file = Path.Combine(_projectRoot, "a.txt");
        var handler = new ScriptedHandler([ReadCall("call_r1", file)], [Content("alpha")]);
        var settings = CreateSettings();
        var stderr = new StringWriter();
        await using (var repl = await TestRepl.CreateAsync(_projectRoot, settings, settings.ProfileNamed("ds"),
            new ConsoleTerminal(new StringReader("read again\n/exit\n"), new StringWriter(), stderr),
            new ReplOptions { SessionFolder = _sessionFolder, ProfileName = "ds",
            SessionClientFactory = (p, ids) => Repl.CreateDefaultClient(p, ids, handler) }))
        {
            Assert.True(await repl.ResumeAsync(id, null), stderr.ToString());
            Assert.Equal(0, await repl.RunAsync());
        }

        // The model reused the restored call's id, so the new call got a fresh one.
        var transcript = SessionFiles.Transcript(path);
        var callIds = transcript.SelectMany(m => m.Contents.OfType<FunctionCallContent>()).Select(c => c.CallId).ToList();
        Assert.Equal(2, callIds.Count);
        Assert.Equal("call_r1", callIds[0]);
        Assert.NotEqual("call_r1", callIds[1]);
        Assert.False(string.IsNullOrEmpty(callIds[1]));
        Assert.Equal(callIds, transcript.SelectMany(m => m.Contents.OfType<FunctionResultContent>()).Select(r => r.CallId));

        // The follow-up request carries the synthesized id on the call and on its result.
        var messages = Messages(handler.Bodies[1]);
        Assert.Equal(callIds, messages.Where(m => m.TryGetProperty("tool_calls", out _))
            .Select(m => m.GetProperty("tool_calls")[0].GetProperty("id").GetString()));
        Assert.Equal(callIds, messages.Where(m => m.GetProperty("role").GetString() == "tool")
            .Select(m => m.GetProperty("tool_call_id").GetString()));
    }

    // DW-147: the Resumed session line labels the header's session id; the session keeps the stored id.
    [Fact]
    public async Task Resume_EscapedHeaderSessionId_LabelsSessionIdInResumedLine()
    {
        var (id, path) = await PersistToolSessionAsync();
        var lines = File.ReadAllLines(path);
        var header = System.Text.Json.Nodes.JsonNode.Parse(lines[0])!.AsObject();
        header["sessionId"] = id + "\u001b\u202e";
        lines[0] = header.ToJsonString();
        File.WriteAllText(path, string.Join("\n", lines) + "\n");

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        await using (var repl = await CreateReplAsync(new ScriptedHandler([Content("ok")]), "more\n/exit\n", stdout, stderr))
        {
            Assert.True(await repl.ResumeAsync(id, null), stderr.ToString());
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.Contains(Lines(stdout), l => l.Contains(id + "__", StringComparison.Ordinal));
        foreach (string line in Lines(stdout).Concat(Lines(stderr)))
            McpSettingsTests.AssertSafeLabelText(line);

        // The next turn appended to the same file, under its unchanged header.
        Assert.Single(SessionFiles.All(_sessionFolder));
        Assert.Equal(id + "\u001b\u202e", SessionFiles.Lines(path)[0].GetProperty("sessionId").GetString());
        Assert.Equal(6, SessionFiles.Transcript(path).Count);
    }

    [Fact]
    public async Task SessionStoreWriteFailure_IsReportedAsTurnError_AndReplKeepsRunning()
    {
        // The session folder path is an existing regular file, so the session file cannot be created.
        string blocked = Path.Combine(_root, "not-a-folder");
        File.WriteAllText(blocked, "x");

        var stderr = new StringWriter();
        await using var repl = await CreateReplAsync(new ScriptedHandler([Content("hi")], [Content("again")]), "hello\nagain\n/exit\n",
            stderr: stderr, sessionFolder: blocked);

        // Both prompts are answered with a turn error, and /exit still ends the REPL.
        Assert.Equal(0, await repl.RunAsync());
        Assert.Equal(2, Lines(stderr).Count(l => l.Contains("Error:", StringComparison.Ordinal)));
        Assert.Equal("x", File.ReadAllText(blocked));
    }

    [Fact]
    public void ExtractPromptHistory_StripsContextBlocks_PreservesMultiLine_Deduplicates_AndSkipsSyntheticPrompts()
    {
        var transcript = new List<ChatMessage>
        {
            new(ChatRole.User, "<cn-context kind=\"mode\">ask</cn-context>\n<cn-context kind=\"dirs\">dirs</cn-context>\nfirst prompt"),
            new(ChatRole.Assistant, "reply 1"),
            new(ChatRole.User, "first prompt"),
            new(ChatRole.Assistant, "reply 2"),
            new(ChatRole.User, "<cn-context kind=\"goal\">goal</cn-context>\ntests pass"),
            new(ChatRole.Assistant, "working"),
            new(ChatRole.User, "<cn-context kind=\"goal\">goal</cn-context>\nThe goal is not met yet: one failing test."),
            new(ChatRole.Assistant, "fixed"),
            new(ChatRole.User, "<cn-context kind=\"chat\">msg</cn-context>\n" + Repl.WakePrompt),
            new(ChatRole.Assistant, "woken"),
            new(ChatRole.User, "line 1\r\nline 2"),
            new(ChatRole.Assistant, "multi"),
            new(ChatRole.User, Handoff.NotesPrompt),
            new(ChatRole.Assistant, "### Decisions\n- kept"),
            new(ChatRole.User, "<cn-context kind=\"handoff\">h</cn-context>\n" + Handoff.ContinuePrompt),
            new(ChatRole.Assistant, "continued")
        };

        var history = Repl.ExtractPromptHistory(transcript);

        Assert.Equal(["first prompt", "tests pass", "line 1\nline 2"], history);
    }

    [Fact]
    public void ExtractLastExchange_FindsLastAssistantOutputAndPrecedingPrompt_HandlesToolRoundsSyntheticAndEmpty()
    {
        // Multi-round tool call followed by final answer and then a trailing unanswered user message.
        var toolCall = new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c1", "Read")]);
        var toolResult = new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c1", "alpha")]);
        var transcript = new List<ChatMessage>
        {
            new(ChatRole.User, "<cn-context kind=\"mode\">ask</cn-context>\nwhat is in a.txt?"),
            toolCall,
            toolResult,
            new(ChatRole.Assistant, [new TextReasoningContent("thinking"), new TextContent("It says alpha.\n")]),
            new(ChatRole.User, "aborted prompt")
        };

        var exchange = Repl.ExtractLastExchange(transcript);

        Assert.Equal(new Repl.ResumedExchange("what is in a.txt?", "It says alpha."), exchange);

        // Synthetic preceding user prompt (handoff notes) yields Prompt = null and keeps the assistant output.
        var handoffTranscript = new List<ChatMessage>
        {
            new(ChatRole.User, Handoff.NotesPrompt),
            new(ChatRole.Assistant, "### Decisions\n- done")
        };
        Assert.Equal(new Repl.ResumedExchange(null, "### Decisions\n- done"), Repl.ExtractLastExchange(handoffTranscript));

        // Empty or no-assistant transcript yields null.
        Assert.Null(Repl.ExtractLastExchange([]));
        Assert.Null(Repl.ExtractLastExchange([new(ChatRole.User, "hello"), toolCall, toolResult]));
    }

    [Fact]
    public async Task SlashResume_DisplaysLastOutput_ReplacesUpArrowHistory_AndFailureKeepsCurrentHistory()
    {
        var (id, _) = await PersistToolSessionAsync();
        string unknown = Guid.CreateVersion7().ToString();

        var up = new ConsoleKeyInfo('\0', ConsoleKey.UpArrow, false, false, false);
        var enter = new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false);
        var keys = new Queue<ConsoleKeyInfo>(
            new object[]
            {
                "local prompt", enter,
                $"/resume {unknown}", enter,
                // Failed /resume kept current history: Up -> "/resume <unknown>", Up -> "local prompt"
                up, up, enter,
                $"/resume {id}", enter,
                // Successful /resume replaced history with resumed session's prompt ("what is in a.txt?").
                up, enter,
                "/exit", enter
            }.SelectMany(k => k switch
            {
                string text => text.Select(c => new ConsoleKeyInfo(c, 0, false, false, false)),
                ConsoleKeyInfo key => [key],
                _ => throw new ArgumentException("key")
            }));

        var handler = new ScriptedHandler([Content("local 1")], [Content("local 2")], [Content("replayed")]);
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var settings = CreateSettings();
        using var terminal = new ConsoleTerminal(new StringReader(""), stdout, stderr, onExit: _ => { }, width: 100,
            readKey: () => keys.Count > 0 ? keys.Dequeue() : throw new InvalidOperationException("stdin closed"));
        await using var repl = await TestRepl.CreateAsync(_projectRoot, settings, settings.ProfileNamed("ds"), terminal,
            new ReplOptions
            {
                ClientFactory = p => new ChatCompletionsClient(new HttpClient(handler), p),
                SessionFolder = _sessionFolder,
                ProfileName = "ds"
            });

        Assert.Equal(0, await repl.RunAsync());

        // The second request re-sent "local prompt" (failed /resume kept local history); the third re-sent
        // "what is in a.txt?" (successful /resume loaded the resumed session's prompt history).
        Assert.Equal(3, handler.Bodies.Count);
        Assert.EndsWith("local prompt", Messages(handler.Bodies[1]).Last(m => m.GetProperty("role").GetString() == "user").GetProperty("content").GetString());
        Assert.Equal("what is in a.txt?", Messages(handler.Bodies[2]).Last(m => m.GetProperty("role").GetString() == "user").GetProperty("content").GetString());

        // /resume displayed the resumed session's last prompt and assistant output right after the Resumed session line.
        string text = stdout.ToString();
        int resumedAt = text.IndexOf($"Resumed session {id}", StringComparison.Ordinal);
        int promptAt = text.IndexOf("> what is in a.txt?", resumedAt, StringComparison.Ordinal);
        int outputAt = text.IndexOf("It says alpha.", promptAt, StringComparison.Ordinal);
        Assert.True(resumedAt >= 0 && promptAt > resumedAt && outputAt > promptAt, text);
        Assert.Equal($"Session {id}. Resume with: codeninja --resume {id}", repl.ExitHint);
    }

    [Fact]
    public async Task Exit_CapturesHintForCreatedSessions_OnEofAndCtrlC()
    {
        // Uncreated session exited immediately: no session file, no hint.
        await using (var repl = await CreateReplAsync(new ScriptedHandler(), "/exit\n"))
        {
            Assert.Equal(0, await repl.RunAsync());
            Assert.Null(repl.ExitHint);
        }
        Assert.Empty(SessionFiles.All(_sessionFolder));

        // Created session exited via EOF (Ctrl+D): captures the hint, but leaves printing to the CLI.
        var eofOut = new StringWriter();
        string? eofHint;
        await using (var repl = await CreateReplAsync(new ScriptedHandler([Content("hi")]), "hello\n", stdout: eofOut))
        {
            Assert.Equal(0, await repl.RunAsync());
            eofHint = repl.ExitHint;
        }
        string eofId = SessionFiles.IdOf(SessionFiles.Single(_sessionFolder));
        Assert.Equal($"Session {eofId}. Resume with: codeninja --resume {eofId}", eofHint);
        Assert.DoesNotContain("Resume with:", eofOut.ToString());

        // Resumed session exited with no new prompts via Ctrl+C on an empty line: still captures the hint.
        var ctrlC = new ConsoleKeyInfo('\u0003', ConsoleKey.C, false, false, true);
        var ctrlCOut = new StringWriter();
        var settings = CreateSettings();
        using var ctrlCTerminal = new ConsoleTerminal(new StringReader(""), ctrlCOut, new StringWriter(), onExit: _ => { }, width: 100,
            readKey: () => ctrlC);
        await using (var repl = await TestRepl.CreateAsync(_projectRoot, settings, settings.ProfileNamed("ds"), ctrlCTerminal,
            new ReplOptions
            {
                ClientFactory = p => new ChatCompletionsClient(new HttpClient(new ScriptedHandler()), p),
                SessionFolder = _sessionFolder,
                ProfileName = "ds",
                WorktreeName = "feat"
            }))
        {
            Assert.True(await repl.ResumeAsync(eofId, null));
            await Assert.ThrowsAsync<SessionInterruptedException>(() => repl.RunAsync());
            Assert.Equal($"Session {eofId}. Resume with: codeninja -w feat --resume {eofId}", repl.ExitHint);
        }

        Assert.DoesNotContain("Resume with:", ctrlCOut.ToString());
    }

    [Theory]
    [InlineData("<cn-context kind=\"mode\">literal example</cn-context>")]
    [InlineData("<cn-context kind=\"mode\">literal example</cn-context>\nWhat does this mean?")]
    public async Task Resume_KeepsLiteralContextAndSanitizesOnlyThePreview(string prompt)
    {
        const string answer = "first line\n\t  indented\a text";
        await using (var original = await CreateReplAsync(new ScriptedHandler([Content(answer)]), ""))
        {
            Assert.Equal(0, await original.RunOneShotAsync(prompt));
        }

        var path = SessionFiles.Single(_sessionFolder);
        var before = File.ReadAllText(path);
        var transcript = SessionFiles.Transcript(path);
        Assert.Equal([prompt], Repl.ExtractPromptHistory(transcript));
        Assert.Equal(new Repl.ResumedExchange(prompt, answer), Repl.ExtractLastExchange(transcript));

        var stdout = new StringWriter();
        await using (var resumed = await CreateReplAsync(new ScriptedHandler(), "/exit\n", stdout: stdout))
        {
            Assert.True(await resumed.ResumeAsync(SessionFiles.IdOf(path), null));
            Assert.Equal(0, await resumed.RunAsync());
        }

        var output = stdout.ToString().ReplaceLineEndings("\n");
        Assert.Contains("> " + prompt.Replace('\n', '↵'), output);
        Assert.Contains("first line\n\t  indented_ text", output);
        Assert.DoesNotContain('\a', output);
        Assert.Equal(before, File.ReadAllText(path));
    }

    [Fact]
    public async Task Resume_SyntheticLastPrompt_ShowsLastOutputHeading()
    {
        var (id, path) = await PersistToolSessionAsync();
        // Append a handoff notes exchange as the final unit in the session file.
        using (var opened = SessionStore.Open(path).Store)
        {
            opened.AppendUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, Handoff.NotesPrompt)));
            opened.AppendUnit(new AssistantExchangeUnit(new ChatMessage(ChatRole.Assistant, "### Decisions\n- use X")));
        }

        var stdout = new StringWriter();
        await using (var repl = await CreateReplAsync(new ScriptedHandler(), "/exit\n", stdout: stdout))
        {
            Assert.True(await repl.ResumeAsync(id, null));
            Assert.Equal(0, await repl.RunAsync());
        }

        string text = stdout.ToString();
        Assert.Contains("Last output:", text);
        Assert.Contains("### Decisions", text);
        Assert.Contains("- use X", text);
        Assert.DoesNotContain("> Write handoff notes", text);
    }
}
