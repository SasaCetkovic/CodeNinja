using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.CodeIntel;
using CodeNinja.Config;
using CodeNinja.Tools;
using CodeNinja.Hooks;
using CodeNinja.Providers;
using CodeNinja.Skills;
using CodeNinja.Tests.Config;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

public sealed class ReplSkillCommandTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-repl-skill-command-").FullName;
    private string Project => Path.Combine(_root, "project");
    private string Home => Path.Combine(_root, "home");
    private string Sessions => Path.Combine(_root, "sessions");
    public void Dispose() => Directory.Delete(_root, true);

    private string WriteSkill(string name, string body = "Check each change.")
    {
        string folder = Directory.CreateDirectory(Path.Combine(Project, ".agents", "skills", name)).FullName;
        string path = Path.Combine(folder, "SKILL.md");
        File.WriteAllText(path, $"---\nname: {name}\ndescription: About {name}\n---\n{body}");
        return path;
    }

    private async Task<Repl> CreateAsync(Handler handler, string script, StringWriter output, StringWriter errors, bool defer = false,
        IHookProcessExecutor? executor = null, HookSettings? hooks = null, ConsoleTerminal? terminal = null)
    {
        Directory.CreateDirectory(Project);
        var settings = new Settings(DefaultProfile: "test", Profiles: new Dictionary<string, Profile>
        {
            ["test"] = new(ModelId: "test", Provider: new("https://example.com/v1", "key"))
        }, Hooks: hooks);
        return await Repl.CreateAsync(Project, settings, settings.Profiles!["test"],
            terminal ?? new ConsoleTerminal(new StringReader(script), output, errors),
            new ReplOptions { ClientFactory = profile => new ChatCompletionsClient(new HttpClient(handler), profile),
            SessionFolder = Sessions, HookExecutor = executor, RepoMap = RepoMapSnapshot.Empty, DeferRepoMap = defer,
            RepoMapFactory = (_, _, _) => Task.FromResult(RepoMapSnapshot.Empty), UserHomeOverride = Home });
    }

    /// <summary>Answers every request with <c>done</c> and keeps the request bodies.</summary>
    private sealed class Handler : HttpMessageHandler
    {
        public List<JsonElement> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)).RootElement.Clone());
            string chunk = JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = "done" } } } });
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent("data: " + chunk + "\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
            };
        }
    }

    private static JsonElement[] Messages(JsonElement request) => request.GetProperty("messages").EnumerateArray().ToArray();

    private static readonly ConsoleKeyInfo Enter = new('\r', ConsoleKey.Enter, false, false, false);
    private static readonly ConsoleKeyInfo Esc = new('\u001b', ConsoleKey.Escape, false, false, false);

    /// <summary>
    /// A terminal whose line editor reads <paramref name="pasted"/> as one bracketed paste, then <c>/exit</c>; inside the
    /// paste a line break is kept as <c>\n</c> and a tab as is.
    /// </summary>
    private static ConsoleTerminal PasteTerminal(string pasted, StringWriter output, StringWriter errors)
    {
        var keys = new Queue<ConsoleKeyInfo>(new object[] { Esc, "[200~" + pasted, Esc, "[201~", Enter, "/exit", Enter }
            .SelectMany(k => k is string text ? text.Select(c => new ConsoleKeyInfo(c, 0, false, false, false)) : [(ConsoleKeyInfo)k]));
        return new ConsoleTerminal(new StringReader(""), output, errors, onExit: _ => { }, width: 80,
            readKey: () => keys.Count > 0 ? keys.Dequeue() : throw new InvalidOperationException("stdin closed"),
            keyAvailable: () => keys.Count > 0);
    }

    [Fact]
    public async Task ASkillCommandAddsTheSkillCallAndResultBeforeTheModelIsCalled()
    {
        WriteSkill("review-guide");
        var handler = new Handler();
        var output = new StringWriter();
        var errors = new StringWriter();
        await using var repl = await CreateAsync(handler, "/review-guide check Foo\n/exit\n", output, errors);

        Assert.Equal(0, await repl.RunAsync());

        var request = Assert.Single(handler.Requests);
        var messages = Messages(request);
        Assert.Equal(["system", "user", "assistant", "tool"], messages.Select(m => m.GetProperty("role").GetString()));
        Assert.EndsWith("\ncheck Foo", messages[1].GetProperty("content").GetString());
        var call = Assert.Single(messages[2].GetProperty("tool_calls").EnumerateArray());
        Assert.Equal("Skill", call.GetProperty("function").GetProperty("name").GetString());
        Assert.Equal("{\"name\":\"review-guide\"}", call.GetProperty("function").GetProperty("arguments").GetString());
        Assert.Equal(call.GetProperty("id").GetString(), messages[3].GetProperty("tool_call_id").GetString());
        string result = messages[3].GetProperty("content").GetString()!;
        Assert.StartsWith("Skill activated: \"review-guide\"\nBase directory: ", result);
        Assert.EndsWith("\n\nCheck each change.", result);

        // Shown as tool activity, before the answer.
        string stdout = output.ToString();
        Assert.Contains("Skill review-guide\n", stdout);
        Assert.True(stdout.IndexOf("Skill review-guide", StringComparison.Ordinal) < stdout.IndexOf("done", StringComparison.Ordinal));
        Assert.DoesNotContain('\u001b', stdout);
        Assert.Equal(["review-guide"], SkillActivation.LoadedIdentities(repl.Session.Transcript));
        Assert.DoesNotContain("error", errors.ToString());
    }

    [Fact]
    public async Task ASkillCommandWithoutTextAsksToUseTheSkillAndASecondRunFindsItLoaded()
    {
        WriteSkill("review-guide");
        var handler = new Handler();
        await using var repl = await CreateAsync(handler, "/review-guide check Foo\n/Review-Guide   \n/exit\n", new StringWriter(), new StringWriter());

        Assert.Equal(0, await repl.RunAsync());

        Assert.Equal(2, handler.Requests.Count);
        var messages = Messages(handler.Requests[1]);
        Assert.EndsWith("Use the review-guide skill.", messages[^3].GetProperty("content").GetString());
        Assert.Equal("Skill already loaded: \"review-guide\"", messages[^1].GetProperty("content").GetString());
    }

    [Fact]
    public async Task ABuiltInCommandWinsOverASkillOfTheSameName()
    {
        WriteSkill("help");
        var handler = new Handler();
        var output = new StringWriter();
        await using var repl = await CreateAsync(handler, "/help\n/exit\n", output, new StringWriter());

        Assert.Equal(0, await repl.RunAsync());

        Assert.Empty(handler.Requests);
        Assert.Contains("Available commands:", output.ToString());
        Assert.Contains("  /<skill-name> [text]  Run a skill (Tab after / lists them)\n", output.ToString());
    }

    [Fact]
    public async Task AnUnknownCommandKeepsTheUnknownCommandReply()
    {
        WriteSkill("review-guide");
        var handler = new Handler();
        var output = new StringWriter();
        await using var repl = await CreateAsync(handler, "/zzz\n/exit\n", output, new StringWriter());

        Assert.Equal(0, await repl.RunAsync());

        Assert.Empty(handler.Requests);
        Assert.Contains("Unknown command: /zzz", output.ToString());
    }

    [Fact]
    public async Task ASkillCommandFollowedByALineBreakActivatesTheSkillAndKeepsTheLineBreaks()
    {
        WriteSkill("review-guide");
        var handler = new Handler();
        var output = new StringWriter();
        var errors = new StringWriter();
        await using var repl = await CreateAsync(handler, "", output, errors,
            terminal: PasteTerminal("/review-guide\nfocus on the parser\nline two", output, errors));

        Assert.Equal(0, await repl.RunAsync());

        var messages = Messages(Assert.Single(handler.Requests));
        Assert.Equal(["system", "user", "assistant", "tool"], messages.Select(m => m.GetProperty("role").GetString()));
        Assert.EndsWith("\nfocus on the parser\nline two", messages[1].GetProperty("content").GetString());
        Assert.DoesNotContain("/review-guide", messages[1].GetProperty("content").GetString());
        var call = Assert.Single(messages[2].GetProperty("tool_calls").EnumerateArray());
        Assert.Equal("Skill", call.GetProperty("function").GetProperty("name").GetString());
        Assert.Equal("{\"name\":\"review-guide\"}", call.GetProperty("function").GetProperty("arguments").GetString());
        Assert.StartsWith("Skill activated: \"review-guide\"", messages[3].GetProperty("content").GetString());
        Assert.DoesNotContain("Unknown command", output.ToString());
    }

    [Fact]
    public async Task ASkillCommandFollowedByATabActivatesTheSkill()
    {
        WriteSkill("review-guide");
        var handler = new Handler();
        var output = new StringWriter();
        var errors = new StringWriter();
        await using var repl = await CreateAsync(handler, "", output, errors, terminal: PasteTerminal("/review-guide\tcheck Foo", output, errors));

        Assert.Equal(0, await repl.RunAsync());

        var messages = Messages(Assert.Single(handler.Requests));
        Assert.EndsWith("\ncheck Foo", messages[1].GetProperty("content").GetString());
        Assert.Equal("Skill", Assert.Single(messages[2].GetProperty("tool_calls").EnumerateArray())
            .GetProperty("function").GetProperty("name").GetString());
        Assert.DoesNotContain("Unknown command", output.ToString());
    }

    [Fact]
    public async Task ABuiltInCommandFollowedByALineBreakRunsTheCommand()
    {
        var handler = new Handler();
        var output = new StringWriter();
        var errors = new StringWriter();
        await using var repl = await CreateAsync(handler, "", output, errors, terminal: PasteTerminal("/help\nx", output, errors));

        Assert.Equal(0, await repl.RunAsync());

        Assert.Empty(handler.Requests);
        Assert.Contains("Available commands:", output.ToString());
        Assert.DoesNotContain("Unknown command", output.ToString());
    }

    [Fact]
    public async Task AModeCommandFollowedByALineBreakPrintsItsUsage()
    {
        var handler = new Handler();
        var output = new StringWriter();
        var errors = new StringWriter();
        await using var repl = await CreateAsync(handler, "", output, errors, terminal: PasteTerminal("/edit\nfoo", output, errors));

        Assert.Equal(0, await repl.RunAsync());

        Assert.Empty(handler.Requests);
        Assert.Contains("Usage: /edit", output.ToString());
        Assert.DoesNotContain("Unknown command", output.ToString());
        Assert.Equal(AgentMode.Ask, repl.Mode);
    }

    [Fact]
    public async Task AnUnknownCommandFollowedByALineBreakNamesTheWordOnly()
    {
        var handler = new Handler();
        var output = new StringWriter();
        var errors = new StringWriter();
        await using var repl = await CreateAsync(handler, "", output, errors, terminal: PasteTerminal("/zzz\nx", output, errors));

        Assert.Equal(0, await repl.RunAsync());

        Assert.Empty(handler.Requests);
        string stdout = output.ToString();
        Assert.Contains("Unknown command: /zzz" + Environment.NewLine, stdout);
        Assert.DoesNotContain("Unknown command: /zzz" + Environment.NewLine + "x", stdout);
        Assert.Contains("Available commands:", stdout);
    }

    [Fact]
    public async Task AnUnknownCommandWithControlAndFormatCharactersEchoesASafeWord()
    {
        var handler = new Handler();
        var output = new StringWriter();
        var errors = new StringWriter();
        await using var repl = await CreateAsync(handler, "/zz\u001b\u202e\n/exit\n", output, errors);

        Assert.Equal(0, await repl.RunAsync());

        Assert.Empty(handler.Requests);
        string stdout = output.ToString();
        string line = Assert.Single(stdout.Split('\n').Select(l => l.TrimEnd('\r')), l => l.Contains("Unknown command:", StringComparison.Ordinal));
        Assert.EndsWith("Unknown command: /zz__", line);
        McpSettingsTests.AssertSafeLabelText(line);
        Assert.Contains("Available commands:", stdout);
    }

    [Fact]
    public async Task AMixedCaseUnknownCommandIsEchoedAsTyped()
    {
        var handler = new Handler();
        var output = new StringWriter();
        await using var repl = await CreateAsync(handler, "/ZZ\n/exit\n", output, new StringWriter());

        Assert.Equal(0, await repl.RunAsync());

        Assert.Empty(handler.Requests);
        Assert.Contains("Unknown command: /ZZ" + Environment.NewLine, output.ToString());
        Assert.Contains("Available commands:", output.ToString());
    }

    [Fact]
    public async Task AMixedCaseKnownCommandStillRuns()
    {
        var handler = new Handler();
        var output = new StringWriter();
        await using var repl = await CreateAsync(handler, "/HELP\n/exit\n", output, new StringWriter());

        Assert.Equal(0, await repl.RunAsync());

        Assert.Empty(handler.Requests);
        Assert.DoesNotContain("Unknown command:", output.ToString());
        Assert.Contains("Available commands:", output.ToString());
    }

    [Fact]
    public async Task AMixedCaseUnknownCommandWithControlAndFormatCharactersEchoesASafeWordAsTyped()
    {
        var handler = new Handler();
        var output = new StringWriter();
        await using var repl = await CreateAsync(handler, "/Zz\u001b\u202e\n/exit\n", output, new StringWriter());

        Assert.Equal(0, await repl.RunAsync());

        Assert.Empty(handler.Requests);
        string stdout = output.ToString();
        string line = Assert.Single(stdout.Split('\n').Select(l => l.TrimEnd('\r')), l => l.Contains("Unknown command:", StringComparison.Ordinal));
        Assert.EndsWith("Unknown command: /Zz__", line);
        McpSettingsTests.AssertSafeLabelText(line);
        Assert.Contains("Available commands:", stdout);
    }

    [Fact]
    public async Task APastedUnknownCommandWithAFormatCharacterAndALineBreakEchoesASafeWordOnOneLine()
    {
        var handler = new Handler();
        var output = new StringWriter();
        var errors = new StringWriter();
        await using var repl = await CreateAsync(handler, "", output, errors, terminal: PasteTerminal("/zz\u202e\nx", output, errors));

        Assert.Equal(0, await repl.RunAsync());

        Assert.Empty(handler.Requests);
        string stdout = output.ToString();
        string line = Assert.Single(stdout.Split('\n').Select(l => l.TrimEnd('\r')), l => l.Contains("Unknown command:", StringComparison.Ordinal));
        // The line editor's own escapes may precede the reply on the same line; the reply itself must be safe.
        string reply = line[line.IndexOf("Unknown command:", StringComparison.Ordinal)..];
        Assert.Equal("Unknown command: /zz_", reply);
        McpSettingsTests.AssertSafeLabelText(reply);
        Assert.Contains("Available commands:", stdout);
    }

    [Fact]
    public async Task AnActivationErrorPrintsTheErrorAndSendsNothing()
    {
        string path = WriteSkill("review-guide");
        var handler = new Handler();
        var errors = new StringWriter();
        await using var repl = await CreateAsync(handler, "/review-guide check Foo\n/exit\n", new StringWriter(), errors);
        File.Delete(path);

        Assert.Equal(0, await repl.RunAsync());

        Assert.Empty(handler.Requests);
        Assert.Empty(repl.Session.Transcript);
        Assert.Contains("error: cannot activate skill: ", errors.ToString());
    }

    [Fact]
    public async Task TheSkillCallRunsNoToolHooks()
    {
        WriteSkill("review-guide");
        var executor = new CountingExecutor();
        var hooks = new HookSettings(
            PreToolUse: [new(".*", [new(Command: "pre")])],
            PostToolUse: [new(".*", [new(Command: "post")])]);
        var handler = new Handler();
        await using var repl = await CreateAsync(handler, "/review-guide check Foo\n/exit\n", new StringWriter(), new StringWriter(),
            executor: executor, hooks: hooks);

        Assert.Equal(0, await repl.RunAsync());

        Assert.Single(handler.Requests);
        Assert.Equal(0, executor.Calls);
    }

    [Fact]
    public async Task AResumeDerivesTheLoadedSkillFromTheTranscript()
    {
        WriteSkill("review-guide");
        string id;
        await using (var repl = await CreateAsync(new Handler(), "/review-guide check Foo\n/exit\n", new StringWriter(), new StringWriter()))
        {
            Assert.Equal(0, await repl.RunAsync());
            id = repl.Session.SessionId;
        }

        var handler = new Handler();
        await using var resumed = await CreateAsync(handler, "/review-guide again\n/exit\n", new StringWriter(), new StringWriter(), defer: true);
        Assert.True(await resumed.ResumeAsync(id, null));
        Assert.Equal(["review-guide"], SkillActivation.LoadedIdentities(resumed.Session.Transcript));

        Assert.Equal(0, await resumed.RunAsync());
        Assert.Equal("Skill already loaded: \"review-guide\"", Messages(Assert.Single(handler.Requests))[^1].GetProperty("content").GetString());
    }

    [Fact]
    public async Task TheUserPromptSubmitHookSeesTheSkillPromptBeforeActivation()
    {
        WriteSkill("review-guide");
        var executor = new PromptExecutor(_ => "{}");
        var hooks = new HookSettings(UserPromptSubmit: [new("*", [new(Command: "prompt")])]);
        var handler = new Handler();
        await using var repl = await CreateAsync(handler, "/review-guide check Foo\n/review-guide\n/exit\n", new StringWriter(), new StringWriter(),
            executor: executor, hooks: hooks);

        Assert.Equal(0, await repl.RunAsync());

        Assert.Equal(["check Foo", "Use the review-guide skill."], executor.Prompts);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task ABlockedSkillPromptSendsNothingAndActivatesNothing()
    {
        WriteSkill("review-guide", new string('x', 20000));
        var executor = new PromptExecutor(prompt => prompt == "check Foo" ? null : "{}");
        var hooks = new HookSettings(UserPromptSubmit: [new("*", [new(Command: "prompt")])]);
        var handler = new Handler();
        var errors = new StringWriter();
        await using var repl = await CreateAsync(handler, "/review-guide check Foo\n/exit\n", new StringWriter(), errors,
            executor: executor, hooks: hooks);

        Assert.Equal(0, await repl.RunAsync());

        Assert.Equal(["check Foo"], executor.Prompts);
        Assert.Empty(handler.Requests);
        Assert.Contains("blocked by test", errors.ToString());
        // The oversized body would have warned had the skill been activated.
        Assert.DoesNotContain("tools.maxResultChars", errors.ToString());
        Assert.DoesNotContain(repl.Session.Transcript.SelectMany(m => m.Contents).OfType<FunctionCallContent>(),
            call => call.Name == "Skill");
    }

    [Fact]
    public async Task TheReplSuggestsItsSkillsAndResumesExceptTheOpenSession()
    {
        WriteSkill("review-guide");
        Directory.CreateDirectory(Sessions);
        string older = Guid.CreateVersion7().ToString();
        File.WriteAllText(Path.Combine(Sessions, older + ".jsonl"), "{}\n");
        File.SetLastWriteTimeUtc(Path.Combine(Sessions, older + ".jsonl"), DateTime.UtcNow.AddHours(-1));
        var terminal = new ConsoleTerminal(new StringReader("/review-guide check Foo\n/exit\n"), new StringWriter(), new StringWriter());
        await using var repl = await CreateAsync(new Handler(), "", new StringWriter(), new StringWriter(), terminal: terminal);

        var suggestions = Assert.IsType<ReplSuggestions>(terminal.Suggestions);
        suggestions.BeginPrompt();
        Assert.Equal(ReplSuggestions.Commands.Select(c => c.Item).Append("/review-guide"),
            suggestions.Suggest("/", 1)!.Items.Select(i => i.Item));
        Assert.Equal(["/review-guide"], suggestions.Suggest("/rev", 4)!.Items.Select(i => i.Item));

        Assert.Equal(0, await repl.RunAsync());
        Assert.True(File.Exists(repl.SessionFilePath));

        suggestions.BeginPrompt();
        Assert.Equal([older], suggestions.Suggest("/resume ", 8)!.Items.Select(i => i.Item));
    }

    [Fact]
    public void APlainTerminalReadsLinesWithoutEscapeCodes()
    {
        var output = new StringWriter();
        using var terminal = new ConsoleTerminal(new StringReader("/pro\t\n@src\n"), output, new StringWriter());
        terminal.Suggestions = new ThrowingSource();
        terminal.Write("> ");
        Assert.Equal("/pro\t", terminal.ReadLine());
        Assert.Equal("@src", terminal.ReadLine());
        Assert.Null(terminal.ReadLine());
        Assert.Equal("> ", output.ToString());
    }

    private sealed class ThrowingSource : ISuggestionSource
    {
        public void BeginPrompt() => throw new InvalidOperationException("not a terminal");
        public SuggestionList? Suggest(string line, int cursor) => throw new InvalidOperationException("not a terminal");
    }

    /// <summary>Records each hook's <c>prompt</c>; a null response blocks with exit code 2.</summary>
    private sealed class PromptExecutor(Func<string, string?> respond) : IHookProcessExecutor
    {
        public List<string> Prompts { get; } = [];
        public Task<HookProcessOutput> ExecuteAsync(string command, string cwd, string stdinPayload, int? timeoutSeconds,
            CancellationToken cancellationToken = default)
        {
            using var doc = JsonDocument.Parse(stdinPayload);
            string prompt = doc.RootElement.TryGetProperty("prompt", out var p) ? p.GetString() ?? "" : "";
            if (doc.RootElement.GetProperty("hook_event_name").GetString() != "UserPromptSubmit")
                return Task.FromResult(new HookProcessOutput(0, "{}", "", false, TimeSpan.Zero));
            lock (Prompts) Prompts.Add(prompt);
            return Task.FromResult(respond(prompt) is { } stdout
                ? new HookProcessOutput(0, stdout, "", false, TimeSpan.Zero)
                : new HookProcessOutput(2, "", "blocked by test", false, TimeSpan.Zero));
        }
    }

    private sealed class CountingExecutor : IHookProcessExecutor
    {
        private int _calls;
        public int Calls => _calls;
        public Task<HookProcessOutput> ExecuteAsync(string command, string cwd, string stdinPayload, int? timeoutSeconds,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(new HookProcessOutput(0, "{}", "", false, TimeSpan.Zero));
        }
    }
}
