using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Hooks;
using CodeNinja.Providers;
using CodeNinja.Session;
using CodeNinja.Tools;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// FR28 through the REPL: the <c>/handoff</c> offer after a too-long rejection, no automatic handoff in an interactive
/// session, the unreviewed listing, <c>/handoff review</c>, and the one-shot paths that need hooks, a Ctrl+C or a
/// failing write.
/// </summary>
// SequentialCli: the review tests set VISUAL and EDITOR.
[Collection("SequentialCli")]
public sealed class ReplAutoHandoffTests : IDisposable
{
    private const string Notes = "### Decisions\n- Keep it.\n\n### Dead ends\n- None.\n\n### Next steps\n- Finish.";
    private const string TooLongBody = "{\"error\":{\"message\":\"This model's maximum context length is 1000 tokens\"}}";

    private readonly string _root = Directory.CreateTempSubdirectory("cn-autohandoff-repl-").FullName;
    private readonly string? _originalVisual = Environment.GetEnvironmentVariable("VISUAL");
    private readonly string? _originalEditor = Environment.GetEnvironmentVariable("EDITOR");
    private readonly StringWriter _stdout = new();
    private readonly StringWriter _stderr = new();

    private string Project => Path.Combine(_root, "project");
    private string Sessions => Path.Combine(_root, "sessions");
    private string Handoffs => Path.Combine(Project, ".agents", "handoffs");

    public ReplAutoHandoffTests()
    {
        Directory.CreateDirectory(Project);
        Directory.CreateDirectory(Path.Combine(_root, "home"));
        Directory.CreateDirectory(Path.Combine(_root, "config"));
        Environment.SetEnvironmentVariable("VISUAL", null);
        Environment.SetEnvironmentVariable("EDITOR", null);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("VISUAL", _originalVisual);
        Environment.SetEnvironmentVariable("EDITOR", _originalEditor);
        foreach (string file in Directory.Exists(Handoffs) ? Directory.GetFiles(Handoffs) : [])
        {
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        Directory.Delete(_root, recursive: true);
    }

    /// <summary>
    /// Answers each request with the next response: a null response is an HTTP 400 whose body is
    /// <see cref="RejectBody"/>.
    /// </summary>
    private sealed class ScriptedHandler(params string[]?[] responses) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];
        public Action<int>? OnRequest { get; set; }
        public string RejectBody { get; set; } = TooLongBody;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            int index;
            string body = await request.Content!.ReadAsStringAsync(cancellationToken);
            lock (Bodies)
            {
                Bodies.Add(body);
                index = Bodies.Count - 1;
            }
            OnRequest?.Invoke(index);
            cancellationToken.ThrowIfCancellationRequested();
            var chunks = index < responses.Length ? responses[index] : [Content("extra")];
            if (chunks == null)
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent(RejectBody, Encoding.UTF8, "application/json")
                };
            }
            var sse = string.Concat(chunks.Select(c => $"data: {c}\n\n")) + "data: [DONE]\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        }
    }

    private sealed class ScriptedInput(params object[] items) : TextReader
    {
        private readonly Queue<object> _items = new(items);

        public override string? ReadLine()
        {
            while (_items.TryDequeue(out var item))
            {
                switch (item)
                {
                    case Action action:
                        action();
                        break;
                    case Func<string> line:
                        return line();
                    default:
                        return (string)item;
                }
            }
            return null;
        }
    }

    /// <summary>Records every hook payload; the first <c>Stop</c> blocks with a reason, every other hook allows.</summary>
    private sealed class StopOnceHooks : IHookProcessExecutor
    {
        public List<JsonElement> Payloads { get; } = [];

        public Task<HookProcessOutput> ExecuteAsync(string command, string cwd, string stdinPayload, int? timeoutSeconds,
            CancellationToken cancellationToken = default)
        {
            var payload = JsonDocument.Parse(stdinPayload).RootElement.Clone();
            bool block;
            lock (Payloads)
            {
                Payloads.Add(payload);
                block = payload.GetProperty("hook_event_name").GetString() == "Stop" &&
                        Payloads.Count(p => p.GetProperty("hook_event_name").GetString() == "Stop") == 1;
            }
            string output = block ? JsonSerializer.Serialize(new { decision = "block", reason = "Read the notes too." }) : "{}";
            return Task.FromResult(new HookProcessOutput(0, output, "", false, TimeSpan.FromMilliseconds(1)));
        }
    }

    private static string Content(string text) =>
        JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = text } } } });

    private static string Usage(long promptTokens) =>
        JsonSerializer.Serialize(new
        {
            choices = Array.Empty<object>(),
            usage = new { prompt_tokens = promptTokens, completion_tokens = 3, total_tokens = promptTokens + 3 }
        });

    private static string ToolCall(string id, string name, object arguments) =>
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
                            new { index = 0, id, type = "function", function = new { name, arguments = JsonSerializer.Serialize(arguments) } }
                        }
                    },
                    finish_reason = "tool_calls"
                }
            }
        });

    private string[] ReadNotes(string id, long promptTokens) =>
        [ToolCall(id, "Read", new { file_path = Path.Combine(Project, "notes.txt") }), Usage(promptTokens)];

    private static Settings CreateSettings(int? contextWindow = null, ContextSettings? context = null, HookSettings? hooks = null) => new(
        DefaultProfile: "p",
        Profiles: new Dictionary<string, Profile>(StringComparer.OrdinalIgnoreCase)
        {
            ["p"] = new Profile(ModelId: "m", Provider: new ProviderSettings("https://p.example.com", "k"), PromptVariant: "glm",
                ContextWindow: contextWindow)
        },
        Tools: new ToolSettings(MaxResultChars: 10000, MaxIterations: 10),
        Hooks: hooks,
        Jev: new JevSettings(ApiKey: ""),
        Context: context);

    private async Task<Repl> CreateReplAsync(ScriptedHandler handler, ITerminal terminal, Settings? settings = null,
        IHookProcessExecutor? hookExecutor = null, JsonLinesOutput? jsonLines = null)
    {
        settings ??= CreateSettings();
        return await Repl.CreateAsync(Project, settings, settings.Profiles!["p"], terminal,
            new ReplOptions { ClientFactory = p => new ChatCompletionsClient(new HttpClient(handler), p), SessionFolder = Sessions, ProfileName = "p",
            InitialMode = AgentMode.Edit, HookExecutor = hookExecutor,
            UserHomeOverride = Path.Combine(_root, "home"), XdgConfigHomeOverride = Path.Combine(_root, "config"),
            JsonLines = jsonLines });
    }

    private async Task<Repl> CreateReplAsync(ScriptedHandler handler, TextReader input, Settings? settings = null) =>
        await CreateReplAsync(handler, new ConsoleTerminal(input, _stdout, _stderr, width: 200), settings);

    private string[] HandoffFiles() =>
        Directory.Exists(Handoffs) ? Directory.GetFiles(Handoffs).Order(StringComparer.Ordinal).ToArray() : [];

    private string WriteHandoff(string name, string text)
    {
        Directory.CreateDirectory(Handoffs);
        string path = Path.Combine(Handoffs, name);
        File.WriteAllText(path, text);
        return path;
    }

    private static string Unreviewed(string task) =>
        $"---\nsourceSession: s\ncreated: 2026-10-05T12:00:00Z\nreviewed: false\n---\n\n## Original task\n\n{task}\n";

    private string Editor(string name, string body)
    {
        string path = Path.Combine(_root, name);
        File.WriteAllText(path, "#!/bin/sh\n" + body + "\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return path;
    }

    private string[] StdoutLines() => _stdout.ToString().Split('\n').Select(Prompts.StripAll).ToArray();

    private static List<string> UserTexts(string body)
    {
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("messages").EnumerateArray()
            .Where(m => m.GetProperty("role").GetString() == "user")
            .Select(m => m.GetProperty("content").GetString() ?? "").ToList();
    }

    [Fact]
    public async Task InteractiveRejection_PrintsTheErrorThenTheOffer_AndHandsNothingOff()
    {
        var handler = new ScriptedHandler(null, [Content("fine")]);
        await using var repl = await CreateReplAsync(handler, new ScriptedInput("Fix login", "again", "/exit"));
        string id = repl.Session.SessionId;

        Assert.Equal(0, await repl.RunAsync());

        string[] stderr = _stderr.ToString().Split('\n');
        int error = Array.FindIndex(stderr, line => line.StartsWith("Error: Provider returned HTTP 400", StringComparison.Ordinal));
        Assert.True(error >= 0, _stderr.ToString());
        Assert.Equal("the context is too long for the model; type /handoff to continue in a fresh session", stderr[error + 1]);
        Assert.Single(stderr, line => line == Repl.ContextTooLongOffer);
        Assert.Equal(id, repl.Session.SessionId);
        Assert.Empty(HandoffFiles());
        Assert.Equal(2, handler.Bodies.Count);
        Assert.DoesNotContain(repl.Session.Transcript, m => m.Text.Contains("/handoff"));
    }

    [Fact]
    public async Task InteractiveOtherRejection_HasNoOffer()
    {
        var handler = new ScriptedHandler(null, [Content("unused")]) { RejectBody = "{\"error\":{\"message\":\"invalid tool schema\"}}" };
        await using var repl = await CreateReplAsync(handler, new ScriptedInput("Fix login", "/exit"));

        Assert.Equal(0, await repl.RunAsync());

        Assert.Contains("Error: Provider returned HTTP 400", _stderr.ToString());
        Assert.DoesNotContain(Repl.ContextTooLongOffer, _stderr.ToString());
    }

    [Fact]
    public async Task Interactive_NeverHandsOffAutomatically()
    {
        File.WriteAllText(Path.Combine(Project, "notes.txt"), "first line\n");
        var handler = new ScriptedHandler(ReadNotes("c1", 990), [Content("Done."), Usage(995)]);
        await using var repl = await CreateReplAsync(handler, new ScriptedInput("Read notes", "/exit"),
            CreateSettings(contextWindow: 1000, new ContextSettings(HandoffPercent: 1, MaxHandoffs: 3)));
        string id = repl.Session.SessionId;

        Assert.Equal(0, await repl.RunAsync());

        Assert.Equal(2, handler.Bodies.Count);
        Assert.Equal(id, repl.Session.SessionId);
        Assert.Empty(HandoffFiles());
        Assert.Contains("warning: the context is 99% full (context.warnPercent is 60); type /handoff to continue in a fresh session",
            _stderr.ToString());
    }

    [Fact]
    public async Task SlashHandoff_NotesRejectedAsTooLong_SayTheContextIsTooFull()
    {
        var handler = new ScriptedHandler([Content("hello")], null);
        await using var repl = await CreateReplAsync(handler, new ScriptedInput("Fix login", "/handoff", "n", "/exit"));

        Assert.Equal(0, await repl.RunAsync());

        string text = File.ReadAllText(Assert.Single(HandoffFiles()));
        Assert.Contains("reviewed: true\n", text);
        Assert.EndsWith("## Notes\n\nThe model's notes are missing: the context is too full for the model to write them\n", text);
        // /handoff's own notes failure is not a turn of the prompt loop, so there is no extra offer line.
        Assert.DoesNotContain(Repl.ContextTooLongOffer, _stderr.ToString());
    }

    [Fact]
    public async Task Listing_ShowsUnreviewedHandoffsSorted_BeforeTheBanner_AndAgainAfterResume()
    {
        // A session to resume later.
        string resumable;
        await using (var first = await CreateReplAsync(new ScriptedHandler([Content("hello")]), new ScriptedInput("hi", "/exit")))
        {
            Assert.Equal(0, await first.RunAsync());
            resumable = first.Session.SessionId;
        }
        _stdout.GetStringBuilder().Clear();

        WriteHandoff("20261005T120000Z-b.md", Unreviewed("b").Replace("reviewed: false", "reviewed: FALSE"));
        WriteHandoff("20261005T110000Z-a.md", Unreviewed("a"));
        WriteHandoff("20261005T130000Z-c.md", Unreviewed("c").Replace("reviewed: false", "reviewed: true"));
        WriteHandoff("notes.txt", Unreviewed("not markdown"));
        Directory.CreateDirectory(Path.Combine(Handoffs, "nested.md"));
        Directory.CreateDirectory(Path.Combine(Handoffs, "sub"));
        File.WriteAllText(Path.Combine(Handoffs, "sub", "deep.md"), Unreviewed("deep"));
        string unreadable = WriteHandoff("20261005T140000Z-x.md", Unreviewed("x"));
        bool canLock = !OperatingSystem.IsWindows();
        if (canLock)
        {
            File.SetUnixFileMode(unreadable, UnixFileMode.None);
            try
            {
                File.ReadAllText(unreadable);
                canLock = false; // Running as root: the file stays readable, so it is listed.
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        await using var repl = await CreateReplAsync(new ScriptedHandler(), new ScriptedInput($"/resume {resumable}", "/exit"));
        Assert.Equal(0, await repl.RunAsync());

        string[] expected =
        [
            "Unreviewed handoff: .agents/handoffs/20261005T110000Z-a.md (/handoff review 20261005T110000Z-a.md)",
            "Unreviewed handoff: .agents/handoffs/20261005T120000Z-b.md (/handoff review 20261005T120000Z-b.md)"
        ];
        string[] lines = StdoutLines();
        if (canLock)
        {
            Assert.Equal(expected, lines[..2]);
            Assert.StartsWith("CodeNinja interactive session started", lines[2]);
            int resumed = Array.FindIndex(lines, line => line.StartsWith("Resumed session ", StringComparison.Ordinal));
            Assert.True(resumed > 2);
            Assert.Equal(expected, lines[(resumed + 1)..(resumed + 3)]);
        }
        Assert.Equal(canLock ? 4 : 6, lines.Count(line => line.StartsWith("Unreviewed handoff:", StringComparison.Ordinal)));
        Assert.DoesNotContain(repl.Session.Transcript, m => m.Text.Contains("Unreviewed"));
    }

    [Fact]
    public async Task Listing_IsNotRepeatedAfterAFailedResume()
    {
        WriteHandoff("20261005T110000Z-a.md", Unreviewed("a"));
        await using var repl = await CreateReplAsync(new ScriptedHandler(), new ScriptedInput("/resume no-such-id", "/exit"));

        Assert.Equal(0, await repl.RunAsync());

        Assert.Contains("session not found: no-such-id", _stderr.ToString());
        Assert.Single(StdoutLines(), line => line.StartsWith("Unreviewed handoff:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Review_AfterASavedEdit_MarksTheFile_AndTheListingDropsIt()
    {
        string path = WriteHandoff("20261005T110000Z-a.md", Unreviewed("a"));
        string appending = Editor("append.sh", "printf 'Checked.\\n' >> \"$1\"");
        Environment.SetEnvironmentVariable("VISUAL", appending);
        await using (var repl = await CreateReplAsync(new ScriptedHandler(), new ScriptedInput("/handoff review 20261005T110000Z-a.md", "/exit")))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.Equal(Unreviewed("a").Replace("reviewed: false", "reviewed: true") + "Checked.\n", File.ReadAllText(path));
        Assert.Contains("Marked .agents/handoffs/20261005T110000Z-a.md reviewed.\n", _stdout.ToString());
        Assert.StartsWith("Unreviewed handoff: .agents/handoffs/20261005T110000Z-a.md", _stdout.ToString());

        _stdout.GetStringBuilder().Clear();
        await using (var again = await CreateReplAsync(new ScriptedHandler(), new ScriptedInput("/exit")))
        {
            Assert.Equal(0, await again.RunAsync());
        }
        Assert.DoesNotContain("Unreviewed handoff", _stdout.ToString());
    }

    [Fact]
    public async Task Review_AcceptsProjectRelativeAndAbsolutePaths_AndAddsAMissingLine()
    {
        string a = WriteHandoff("a.md", Unreviewed("a"));
        string b = WriteHandoff("b.md", "---\nsourceSession: s\n---\nbody\n");
        Environment.SetEnvironmentVariable("EDITOR", Editor("true.sh", "exit 0"));
        await using var repl = await CreateReplAsync(new ScriptedHandler(),
            new ScriptedInput("/handoff review .agents/handoffs/a.md", $"/handoff REVIEW {b}", "/exit"));

        Assert.Equal(0, await repl.RunAsync());

        Assert.Contains("reviewed: true\n", File.ReadAllText(a));
        Assert.Equal("---\nsourceSession: s\nreviewed: true\n---\nbody\n", File.ReadAllText(b));
        Assert.Contains("Marked .agents/handoffs/a.md reviewed.\n", _stdout.ToString());
        Assert.Contains("Marked .agents/handoffs/b.md reviewed.\n", _stdout.ToString());
    }

    [Fact]
    public async Task Review_WithoutAnEditor_OrWithAFailingOne_LeavesTheFileUnmarked()
    {
        string path = WriteHandoff("a.md", Unreviewed("a"));
        string failing = Editor("fail.sh", "printf 'x' >> \"$1\"; exit 2");
        await using var repl = await CreateReplAsync(new ScriptedHandler(), new ScriptedInput("/handoff review a.md",
            (Action)(() => Environment.SetEnvironmentVariable("EDITOR", failing)), "/handoff review a.md", "/exit"));

        Assert.Equal(0, await repl.RunAsync());

        Assert.Contains("Reviewing a handoff needs an editor: set $VISUAL or $EDITOR (for example, export EDITOR=nano)\n",
            _stdout.ToString());
        Assert.Contains($"editor '{failing}' exited with code 2", _stderr.ToString());
        Assert.True(Handoff.IsUnreviewed(File.ReadAllText(path)));
        Assert.DoesNotContain("Marked", _stdout.ToString());
    }

    [Fact]
    public async Task Review_AFileWithoutFrontMatter_IsNotMarked()
    {
        string path = WriteHandoff("plain.md", "just notes\n");
        Environment.SetEnvironmentVariable("EDITOR", Editor("true.sh", "exit 0"));
        await using var repl = await CreateReplAsync(new ScriptedHandler(), new ScriptedInput("/handoff review plain.md", "/exit"));

        Assert.Equal(0, await repl.RunAsync());

        Assert.Contains(".agents/handoffs/plain.md has no front matter; not marked reviewed.\n", _stdout.ToString());
        Assert.Equal("just notes\n", File.ReadAllText(path));
    }

    [Fact]
    public async Task Review_AnythingElse_IsNoHandoffFile_AndBadArgumentsPrintTheUsage()
    {
        WriteHandoff("a.md", Unreviewed("a"));
        WriteHandoff("a.txt", Unreviewed("a"));
        File.WriteAllText(Path.Combine(Project, "outside.md"), Unreviewed("o"));
        Environment.SetEnvironmentVariable("EDITOR", Editor("touch.sh", "printf 'edited' > \"$1\""));
        await using var repl = await CreateReplAsync(new ScriptedHandler(), new ScriptedInput(
            "/handoff review nope.md", "/handoff review a.txt", "/handoff review outside.md", "/handoff review ../outside.md",
            "/handoff review .agents/handoffs/../../outside.md", "/handoff review", "/handoff review a.md b.md", "/handoff now",
            "/exit"));

        Assert.Equal(0, await repl.RunAsync());

        string stdout = _stdout.ToString();
        foreach (string name in new[] { "nope.md", "a.txt", "outside.md", "../outside.md", ".agents/handoffs/../../outside.md" })
        {
            Assert.Contains($"No handoff file {name} in .agents/handoffs.\n", stdout);
        }
        Assert.Equal(3, stdout.Split("Usage: /handoff, or /handoff review <file>\n").Length - 1);
        Assert.Equal(Unreviewed("o"), File.ReadAllText(Path.Combine(Project, "outside.md")));
        Assert.Equal(Unreviewed("a"), File.ReadAllText(Path.Combine(Handoffs, "a.txt")));
    }

    [Fact]
    public async Task OneShot_AStopHookContinuationOverTheThreshold_HandsOff()
    {
        File.WriteAllText(Path.Combine(Project, "notes.txt"), "first line\n");
        var hook = new List<HookMatcherEntry> { new(Matcher: "*", Hooks: [new HookCommandEntry(Command: "record")]) };
        var hooks = new HookSettings(SessionStart: hook, UserPromptSubmit: hook, Stop: hook);
        var executor = new StopOnceHooks();
        var handler = new ScriptedHandler(
            [Content("First answer."), Usage(100)],
            ReadNotes("c1", 900),
            [Content(Notes), Usage(920)],
            [Content("Done."), Usage(150)]);
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var settings = CreateSettings(contextWindow: 1000, new ContextSettings(HandoffPercent: 50), hooks);
        await using var repl = await CreateReplAsync(handler, new OneShotTerminal(stdout, stderr), settings, executor);
        string oldId = repl.Session.SessionId;

        int exitCode = await repl.RunOneShotAsync("Read notes");

        Assert.True(exitCode == 0, stderr.ToString());
        Assert.Equal("Done.\n", stdout.ToString());
        string newId = repl.Session.SessionId;
        Assert.NotEqual(oldId, newId);
        Assert.Single(HandoffFiles());
        Assert.Equal("Read the notes too.", UserTexts(handler.Bodies[1])[^1]);
        Assert.Equal(Handoff.NotesPrompt, UserTexts(handler.Bodies[2])[^1]);
        Assert.EndsWith(Handoff.ContinuePrompt, UserTexts(handler.Bodies[3]).Single());

        // No Stop hook for the turn that handed off, and no UserPromptSubmit for the continue prompt.
        var calls = executor.Payloads.Select(p => (Event: p.GetProperty("hook_event_name").GetString(),
            Session: p.GetProperty("session_id").GetString())).ToList();
        Assert.Equal(
            [
                ("SessionStart", oldId), ("UserPromptSubmit", oldId), ("Stop", oldId),
                ("SessionStart", newId), ("Stop", newId)
            ],
            calls);
        Assert.Contains($"handoff: wrote .agents/handoffs/", stderr.ToString());
    }

    [Fact]
    public async Task OneShot_CtrlCDuringTheNotesRequest_Exits1_CancelledWithoutAFreshSession()
    {
        File.WriteAllText(Path.Combine(Project, "notes.txt"), "first line\n");
        OneShotTerminal? terminal = null;
        var handler = new ScriptedHandler(ReadNotes("c1", 100), ReadNotes("c2", 900), [Content(Notes)])
        {
            OnRequest = index =>
            {
                if (index == 2) terminal!.HandleCancelKey();
            }
        };
        var stdout = new StringWriter();
        var jsonLines = new JsonLinesOutput(stdout);
        terminal = new OneShotTerminal(stdout, _stderr, jsonLines: jsonLines);
        await using var repl = await CreateReplAsync(handler, terminal, CreateSettings(contextWindow: 1000, new ContextSettings(HandoffPercent: 50)),
            jsonLines: jsonLines);
        string id = repl.Session.SessionId;

        Assert.Equal(1, await repl.RunOneShotAsync("Read notes"));

        Assert.Equal(id, repl.Session.SessionId);
        Assert.Empty(HandoffFiles());
        Assert.Equal(3, handler.Bodies.Count);
        Assert.Equal(Handoff.NotesPrompt, UserTexts(handler.Bodies[2])[^1]);
        var last = JsonDocument.Parse(stdout.ToString().TrimEnd('\n').Split('\n')[^1]).RootElement;
        Assert.Equal("error", last.GetProperty("type").GetString());
        Assert.True(last.GetProperty("cancelled").GetBoolean());
        Assert.DoesNotContain("\"type\":\"handoff\"", stdout.ToString());
    }

    [Fact]
    public async Task OneShot_AFailedWrite_Exits1_WithThePrintedReason()
    {
        File.WriteAllText(Path.Combine(Project, "notes.txt"), "first line\n");
        Directory.CreateDirectory(Path.Combine(Project, ".agents"));
        File.WriteAllText(Handoffs, "a file where the folder should be");
        var handler = new ScriptedHandler(ReadNotes("c1", 100), ReadNotes("c2", 900), [Content(Notes)]);
        var stdout = new StringWriter();
        var jsonLines = new JsonLinesOutput(stdout);
        var terminal = new OneShotTerminal(stdout, _stderr, jsonLines: jsonLines);
        await using var repl = await CreateReplAsync(handler, terminal, CreateSettings(contextWindow: 1000, new ContextSettings(HandoffPercent: 50)),
            jsonLines: jsonLines);
        string id = repl.Session.SessionId;

        Assert.Equal(1, await repl.RunOneShotAsync("Read notes"));

        Assert.Equal(id, repl.Session.SessionId);
        string printed = _stderr.ToString().Split('\n').Single(line => line.StartsWith("cannot write handoff in ", StringComparison.Ordinal));
        var last = JsonDocument.Parse(stdout.ToString().TrimEnd('\n').Split('\n')[^1]).RootElement;
        Assert.Equal("error", last.GetProperty("type").GetString());
        Assert.Equal(printed, last.GetProperty("message").GetString());
        Assert.False(last.GetProperty("cancelled").GetBoolean());
    }

    [Fact]
    public async Task OneShot_FreshFileFirstWriteFails_Exits1_DeletesTheFreshFile_AndTheSessionStays()
    {
        File.WriteAllText(Path.Combine(Project, "notes.txt"), "first line\n");
        var handler = new ScriptedHandler(ReadNotes("c1", 100), ReadNotes("c2", 900), [Content(Notes)]);
        var stdout = new StringWriter();
        var jsonLines = new JsonLinesOutput(stdout);
        var terminal = new OneShotTerminal(stdout, _stderr, jsonLines: jsonLines);
        string? freshPath = null;
        bool freshFileCreated = false;
        string id;
        string oldPath;
        await using (var repl = await CreateReplAsync(handler, terminal,
            CreateSettings(contextWindow: 1000, new ContextSettings(HandoffPercent: 50)), jsonLines: jsonLines))
        {
            // The fault fires only once the fresh file exists, so its deletion is not trivially true.
            repl.FreshSessionStoreCreated = store =>
            {
                freshPath = store.FilePath;
                SessionStoreFaults.FailWritesFromCreation(store, () => new IOException("disk full"));
                freshFileCreated = File.Exists(store.FilePath);
            };
            id = repl.Session.SessionId;
            oldPath = repl.SessionFilePath;

            Assert.Equal(1, await repl.RunOneShotAsync("Read notes"));

            Assert.Equal(id, repl.Session.SessionId);
        }

        Assert.NotNull(freshPath);
        Assert.True(freshFileCreated);
        string expected = $"cannot create session file {freshPath}: disk full";
        Assert.Equal(expected, _stderr.ToString().ReplaceLineEndings("\n").Split('\n')
            .Single(line => line.StartsWith("cannot create session file ", StringComparison.Ordinal)));
        Assert.Equal(3, handler.Bodies.Count);
        string[] stdoutLines = stdout.ToString().TrimEnd('\n').Split('\n');
        Assert.Single(stdoutLines, line => line.Contains("\"type\":\"error\""));
        var last = JsonDocument.Parse(stdoutLines[^1]).RootElement;
        Assert.Equal("error", last.GetProperty("type").GetString());
        Assert.Equal(expected, last.GetProperty("message").GetString());
        Assert.False(last.GetProperty("cancelled").GetBoolean());
        Assert.DoesNotContain("\"type\":\"handoff\"", stdout.ToString());
        Assert.Single(HandoffFiles());
        Assert.False(File.Exists(freshPath));
        Assert.Equal([id + ".jsonl"], Directory.GetFiles(Sessions, "*.jsonl").Select(Path.GetFileName)
            .Where(name => !name!.EndsWith(".log.jsonl", StringComparison.Ordinal)));
        Assert.DoesNotContain("\"kind\":\"handoff\"", File.ReadAllText(oldPath));
    }
}
