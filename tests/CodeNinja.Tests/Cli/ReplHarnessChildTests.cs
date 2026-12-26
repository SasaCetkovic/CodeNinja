using System.Net;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Decisions;
using CodeNinja.Hooks;
using CodeNinja.Providers;
using CodeNinja.Tests.Agents;
using CodeNinja.Tests.Search;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// Children that resolve to a harness profile (<c>provider</c> <c>codex</c>, <c>opencode</c> or <c>claude</c>, type
/// <c>sub</c>) run in that CLI through the external-runner path: the profile's model and the resolved effort become the
/// CLI's arguments, the child is named by the profile, and the runner checks, routing eligibility and denied providers
/// apply. The fake CLIs
/// replay the pinned captures of the real ones (<see cref="ExternalRunnerTests.Fixture" />) and record their arguments.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class ReplHarnessChildTests : IDisposable
{
    private const string ToolsAnswer = "`note.txt` contains:\n\n```text\nhello\n```";
    private const string CodexThread = "01a15f6c-a882-79d2-87a6-57720b3320e6";

    private readonly string _root = Directory.CreateTempSubdirectory("cn-harness-child-").FullName;
    private readonly StringWriter _stdout = new();
    private readonly StringWriter _stderr = new();
    private readonly List<Handler> _clients = [];
    private string Project => Path.Combine(_root, "project");
    private string Home => Path.Combine(_root, "home");
    private string Sessions => Path.Combine(_root, "sessions");
    private string RunsFile => Path.Combine(_root, "runs");

    public void Dispose() => Directory.Delete(_root, true);

    private static Settings Settings(Profile? harness = null, HookSettings? hooks = null, JevSettings? jev = null,
        IReadOnlyList<string>? denied = null) => new(
        DefaultProfile: "parent",
        Profiles: [
            new("parent", Model: "parent-model", Endpoint: "https://example.com/v1", ApiKey: "key", PromptVariant: "glm"),
            new("cheap", Type: "sub", Model: "cheap-model", Endpoint: "https://example.com/v1", ApiKey: "key", PromptVariant: "glm"),
            harness ?? new Profile("cx", Type: "sub", Provider: "codex", Model: "m", Effort: "high")
        ],
        Hooks: hooks,
        Agents: denied is null ? null : new AgentsSettings(Routing: new RoutingSettings(DeniedProviders: denied)),
        // Hermetic: an empty key keeps Jev offline even when TYPESAFE_API_KEY is set.
        Jev: jev ?? new JevSettings(ApiKey: ""));

    private async Task<Repl> CreateAsync(Handler parent, Settings settings, Func<string, string?> resolveExecutable,
        AgentMode mode = AgentMode.Ask, Handler[]? children = null, JsonLinesOutput? jsonLines = null,
        IHookProcessExecutor? executor = null, IDecisionEngine? engine = null)
    {
        Directory.CreateDirectory(Project);
        var handlers = new Queue<Handler>(new[] { parent }.Concat(children ?? []));
        return await TestRepl.CreateAsync(Project, settings, settings.ProfileNamed("parent"),
            new OneShotTerminal(_stdout, _stderr, jsonLines: jsonLines),
            new ReplOptions { SessionClientFactory = (profile, ids) =>
            {
                lock (handlers)
                {
                    var handler = handlers.Dequeue();
                    _clients.Add(handler);
                    return new ChatCompletionsClient(new HttpClient(handler), profile, sessionCallIds: ids, disposeHttpClient: true);
                }
            }, SessionFolder = Sessions, InitialMode = mode, ProfileName = "parent", UserHomeOverride = Home, JsonLines = jsonLines,
            HookExecutor = executor, DecisionEngine = engine, ResolveExecutable = resolveExecutable });
    }

    private sealed class Handler(params string[] rounds) : HttpMessageHandler
    {
        private readonly Queue<string> _rounds = new(rounds);
        public List<JsonElement> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)).RootElement.Clone());
            string response = _rounds.Count > 0 ? _rounds.Dequeue() : Text("root answer");
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent("data: " + response + "\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
            };
        }
    }

    private static string Text(string content) => FakeChatSse.Text(content);

    private static string Agent(object arguments) => FakeChatSse.ToolCall("Agent", arguments, "spawn");

    private static string Result(JsonElement request) => request.GetProperty("messages").EnumerateArray()
        .Last(m => m.GetProperty("role").GetString() == "tool").GetProperty("content").GetString()!;

    /// <summary>
    /// A fake <paramref name="runner"/> CLI that appends its arguments (NUL-separated, then a record separator) to
    /// <see cref="RunsFile" /> and replays <paramref name="fixture"/>, or <paramref name="resumeFixture"/> for a
    /// continuation (codex <c>exec resume</c>, opencode <c>--session</c>).
    /// </summary>
    private Func<string, string?> FakeCli(string runner, string fixture, string? resumeFixture = null)
    {
        string path = Path.Combine(_root, "fake-" + runner);
        TestScripts.WriteExecutable(path, "#!/usr/bin/env bash\n" +
            $"{{ printf '%s\\0' \"$@\"; printf '\\036'; }} >> '{RunsFile}'\n" +
            "RESUMED=0; for a in \"$@\"; do [ \"$a\" = resume ] || [ \"$a\" = --session ] && RESUMED=1; done\n" +
            $"if [ $RESUMED = 1 ]; then cat '{ExternalRunnerTests.Fixture(runner, resumeFixture ?? fixture)}'; " +
            $"else cat '{ExternalRunnerTests.Fixture(runner, fixture)}'; fi\n");
        return name => name == runner ? path : null;
    }

    /// <summary>Each run's arguments, in run order; none when the CLI never ran.</summary>
    private string[][] Runs() => File.Exists(RunsFile)
        ? File.ReadAllText(RunsFile).Split('\u001e', StringSplitOptions.RemoveEmptyEntries).Select(run => run.Split('\0')[..^1]).ToArray()
        : [];

    private string ParentId => SessionFiles.IdOf(SessionFiles.Single(Sessions));
    private string ChildPath => Path.Combine(Sessions, ParentId + ".1.jsonl");

    private List<JsonElement> ChildLog(string kind) => File.ReadLines(Path.ChangeExtension(ChildPath, ".log.jsonl"))
        .Select(line => JsonDocument.Parse(line).RootElement.Clone())
        .Where(e => e.GetProperty("kind").GetString() == kind)
        .ToList();

    private List<JsonElement> Events() => _stdout.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Select(line => JsonDocument.Parse(line).RootElement.Clone()).ToList();

    private void WriteAgentType(string name, string fields, string body = "")
    {
        Directory.CreateDirectory(Path.Combine(Project, ".agents", "agents"));
        File.WriteAllText(Path.Combine(Project, ".agents", "agents", name + ".md"),
            $"---\nname: {name}\ndescription: {name} type\n{fields}---\n{body}");
    }

    /// <summary>
    /// The acceptance scenario: a fake <c>codex</c> on PATH and the <c>sub</c> profile <c>{provider: codex, model: m,
    /// effort: high}</c>. The child runs <c>codex exec --json … -m m -c model_reasoning_effort=high … &lt;prompt&gt;</c>, the parent
    /// gets the capture's final <c>agent_message</c>, <c>subagentFinish.toolCalls</c> is the capture's one completed tool
    /// item, and <c>subagentStart</c>, the status line and the child's header name the profile.
    /// </summary>
    [Fact]
    public async Task ACallNamingAHarnessProfile_RunsItsCli_WithTheProfilesModelAndEffort_NamedByTheProfile()
    {
        var parent = new Handler(Agent(new { description = "read it", prompt = "Read note.txt", model = "cx" }), Text("root answer"));
        var jsonLines = new JsonLinesOutput(_stdout);
        await using (var repl = await CreateAsync(parent, Settings(), FakeCli("codex", "tools"), jsonLines: jsonLines))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go"));
        }

        var run = Assert.Single(Runs());
        Assert.Equal(["exec", "--json", "--skip-git-repo-check", "-m", "m", "-c", "model_reasoning_effort=high",
            "-c", "sandbox_mode=\"read-only\"", "Read note.txt"], run);
        Assert.Equal(ToolsAnswer, Result(parent.Requests[1]));
        // Only the parent's provider client was made.
        Assert.Single(_clients);

        var events = Events();
        var start = events.Single(e => e.GetProperty("type").GetString() == "subagentStart");
        Assert.Equal("cx", start.GetProperty("profile").GetString());
        Assert.Equal("spawn", start.GetProperty("parentCallId").GetString());
        var finish = events.Single(e => e.GetProperty("type").GetString() == "subagentFinish");
        Assert.Equal("completed", finish.GetProperty("outcome").GetString());
        Assert.Equal(1, finish.GetProperty("toolCalls").GetInt32());

        Assert.Contains("Agent 1: started: read it (profile 'cx')", _stderr.ToString());
        Assert.Equal("cx", SessionFiles.Lines(ChildPath)[0].GetProperty("profile").GetString());
        Assert.Equal(["Read note.txt", ToolsAnswer], SessionFiles.Transcript(ChildPath).Select(m => m.Text));
        var usage = SessionFiles.Lines(Path.ChangeExtension(SessionFiles.Single(Sessions), ".usage"));
        var external = Assert.Single(usage, line => line.GetProperty("purpose").GetString() == "external");
        Assert.Equal("codex", external.GetProperty("provider").GetString());
        Assert.Equal("cx", external.GetProperty("profile").GetString());
        Assert.Equal(JsonValueKind.Null, external.GetProperty("costUsd").ValueKind);
        Assert.DoesNotContain(events, e => e.GetProperty("type").GetString() == "usage" && e.TryGetProperty("agentId", out _));

        var resolution = Assert.Single(ChildLog("agent-resolution"));
        Assert.Equal(("cx", "high", "call", "profile"), (resolution.GetProperty("profile").GetString(),
            resolution.GetProperty("effort").GetString(), resolution.GetProperty("profileSource").GetString(),
            resolution.GetProperty("effortSource").GetString()));
        var runner = Assert.Single(ChildLog("agent-runner"));
        Assert.Equal(("codex", "m", "high"), (runner.GetProperty("runner").GetString(), runner.GetProperty("model").GetString(),
            runner.GetProperty("effort").GetString()));
    }

    /// <summary>
    /// A type's <c>model</c> naming the harness profile resolves to it too: a new run gets the type's body before the task,
    /// the type's mode is the CLI's, and the call's effort beats the profile's.
    /// </summary>
    [Fact]
    public async Task ATypesModelNamingAHarnessProfile_RunsItsCli_WithTheTypeBody_AndTheCallsEffortWins()
    {
        WriteAgentType("reader", "model: cx\nmode: edit\n", "Be brief.");
        var parent = new Handler(Agent(new { description = "d", prompt = "Read note.txt", subagent_type = "reader", effort = "low" }));
        var settings = Settings(new Profile("cx", Type: "sub", Provider: "codex", Model: "m", Effort: "high|low"));
        await using (var repl = await CreateAsync(parent, settings, FakeCli("codex", "tools"), mode: AgentMode.Edit))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go"));
        }

        Assert.Equal(["exec", "--json", "--skip-git-repo-check", "-m", "m", "-c", "model_reasoning_effort=low",
            "--dangerously-bypass-approvals-and-sandbox", "Be brief.\n\nRead note.txt"], Assert.Single(Runs()));
        Assert.Equal(ToolsAnswer, Result(parent.Requests[1]));
        var resolution = Assert.Single(ChildLog("agent-resolution"));
        Assert.Equal(("type", "call"), (resolution.GetProperty("profileSource").GetString(), resolution.GetProperty("effortSource").GetString()));
    }

    /// <summary>An explicit harness profile gets the runner's refusals, and the CLI never runs.</summary>
    [Theory]
    [InlineData("fork", "error: the codex runner does not support fork context")]
    [InlineData("writeScope", "error: the codex runner does not support writeScope")]
    [InlineData("not-installed", "error: codex is not installed or not on PATH")]
    [InlineData("denied", "error: profile 'cx' uses provider 'codex', which agents.routing.deniedProviders denies")]
    [InlineData("effort", "error: Unsupported effort 'low' for profile 'cx'. Available efforts: high.")]
    [InlineData("tools", "error: the codex runner does not support a tools allow-list")]
    public async Task AnExplicitHarnessProfile_TheCallCannotRunOn_IsAnErrorResult(string failure, string expected)
    {
        if (failure == "tools")
        {
            WriteAgentType("reader", "tools: Read, Grep\n");
        }

        object arguments = failure switch
        {
            "fork" => new { description = "d", prompt = "p", model = "cx", context = "fork" },
            "writeScope" => new { description = "d", prompt = "p", model = "cx", writeScope = new[] { "src/**" } },
            "tools" => new { description = "d", prompt = "p", model = "cx", subagent_type = "reader" },
            "effort" => new { description = "d", prompt = "p", model = "cx", effort = "low" },
            _ => new { description = "d", prompt = "p", model = "cx" }
        };
        var parent = new Handler(Agent(arguments));
        var settings = Settings(denied: failure == "denied" ? ["codex"] : null);
        Func<string, string?> resolve = failure == "not-installed" ? _ => null : FakeCli("codex", "tools");
        await using (var repl = await CreateAsync(parent, settings, resolve, mode: AgentMode.Edit))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go"));
        }

        Assert.Equal(expected, Result(parent.Requests[1]));
        Assert.Empty(Runs());
        Assert.Single(_clients);
    }

    /// <summary>A blocking <c>SubagentStop</c> continues the codex thread with <c>exec resume &lt;thread_id&gt;</c> and the reason.</summary>
    [Fact]
    public async Task ABlockingSubagentStop_ResumesTheCodexThread_WithTheReason()
    {
        int stops = 0;
        var executor = new StopExecutor(() => ++stops == 1 ? "{\"decision\":\"block\",\"reason\":\"add tests\"}" : "{}");
        var parent = new Handler(Agent(new { description = "d", prompt = "Hi", model = "cx" }));
        var settings = Settings(hooks: new(SubagentStop: [new("*", [new(Command: "stop")])]));
        await using (var repl = await CreateAsync(parent, settings, FakeCli("codex", "success", resumeFixture: "resume"), executor: executor))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go"));
        }

        Assert.Equal(2, stops);
        Assert.Equal("Bye!", Result(parent.Requests[1]));
        var runs = Runs();
        Assert.Equal(2, runs.Length);
        Assert.Equal(["exec", "resume", CodexThread, "--json", "--skip-git-repo-check", "-m", "m", "-c", "model_reasoning_effort=high",
            "-c", "sandbox_mode=\"read-only\"", "add tests"], runs[1]);
    }

    [Fact]
    public async Task AnOpencodeProfile_RunsOpencode_WithTheEffortAsTheModelsVariant()
    {
        var profile = new Profile("oc", Type: "sub", Provider: "opencode", Model: "fireworks-ai/accounts/fireworks/models/deepseek-v4p1-flash",
            Effort: "high");
        var parent = new Handler(Agent(new { description = "d", prompt = "Hi", model = "oc" }));
        await using (var repl = await CreateAsync(parent, Settings(profile), FakeCli("opencode", "success")))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go"));
        }

        Assert.Equal(["run", "--format", "json", "--model=fireworks-ai/accounts/fireworks/models/deepseek-v4p1-flash#high",
            "--agent", "plan", "Hi"], Assert.Single(Runs()));
        Assert.Equal("Hi! I'm in Plan mode, so I can explore and discuss but won't modify any files yet.\n\nWhat would you like to work on?",
            Result(parent.Requests[1]));
        Assert.Equal("oc", SessionFiles.Lines(ChildPath)[0].GetProperty("profile").GetString());
    }

    /// <summary>
    /// With Jev on, the harness profile is a route candidate for a plain fresh call, and a confident pick runs it in its
    /// CLI; a forking call, one with a write scope in edit mode, one whose type sets <c>tools</c> (codex is no
    /// <c>claude</c> harness), or any call while the CLI is not on PATH has no harness candidate, so the same answer names
    /// no candidate and the child runs on the parent's profile.
    /// </summary>
    [Theory]
    [InlineData("plain")]
    [InlineData("fork")]
    [InlineData("writeScope")]
    [InlineData("tools")]
    [InlineData("not-installed")]
    public async Task TheRoute_OffersAHarnessProfileOnlyToACallItCanServe(string call)
    {
        var answers = new Dictionary<string, DecisionAnswer>(StringComparer.Ordinal) { ["profile"] = new("choice", Choice: "cx", Confidence: 0.9) };
        using var raw = JsonDocument.Parse(JsonSerializer.Serialize(answers, TestJson.Options));
        var engine = RecordingDecisionEngine.Answering(new DecisionResult("jev-1.13.0", answers, raw.RootElement.Clone()));
        // A type's tools allow-list, which codex's own tools would ignore.
        WriteAgentType("reader", "tools: Read, Grep\n");
        object arguments = call switch
        {
            "fork" => new { description = "d", prompt = "Read note.txt", context = "fork" },
            "writeScope" => new { description = "d", prompt = "Read note.txt", writeScope = new[] { "**" } },
            "tools" => new { description = "d", prompt = "Read note.txt", subagent_type = "reader" },
            _ => new { description = "d", prompt = "Read note.txt" }
        };
        var parent = new Handler(Agent(arguments));
        var child = new Handler(Text("child answer"));
        var settings = Settings(jev: new JevSettings(ApiKey: "", Enabled: true));
        var cli = FakeCli("codex", "tools");
        Func<string, string?> resolve = call == "not-installed" ? _ => null : cli;
        await using (var repl = await CreateAsync(parent, settings, resolve, mode: AgentMode.Edit, children: [child],
                         engine: engine))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go"));
        }

        var (_, questions) = Assert.Single(engine.Requests);
        var options = Assert.IsType<ChoiceQuestion>(Assert.Single(questions)).Options;
        if (call == "plain")
        {
            Assert.Equal(["parent", "cheap", "cx"], options.Keys);
            Assert.Equal("type sub; provider codex; model m; effort high; cost unknown.", options["cx"]);
            Assert.Equal(ToolsAnswer, Result(parent.Requests[1]));
            Assert.Single(Runs());
            Assert.Single(_clients);
            Assert.Equal("route", Assert.Single(ChildLog("agent-resolution")).GetProperty("profileSource").GetString());
        }
        else
        {
            Assert.Equal(["parent", "cheap"], options.Keys);
            Assert.Equal("child answer", Result(parent.Requests[1]));
            Assert.Empty(Runs());
            Assert.Equal("parent-model", Assert.Single(child.Requests).GetProperty("model").GetString());
        }
    }

    private const string ClaudeDenied = "CronCreate,CronDelete,CronList,ScheduleWakeup,RemoteTrigger,EnterWorktree,ExitWorktree";

    /// <summary>
    /// A fake <c>claude</c> that appends its arguments to <see cref="RunsFile" /> like <see cref="FakeCli" /> and reports
    /// the answer <c>claude answer</c>.
    /// </summary>
    private Func<string, string?> FakeClaude()
    {
        string path = Path.Combine(_root, "fake-claude");
        TestScripts.WriteExecutable(path, "#!/usr/bin/env bash\n" +
            $"{{ printf '%s\\0' \"$@\"; printf '\\036'; }} >> '{RunsFile}'\n" +
            "echo '{\"type\":\"result\",\"subtype\":\"success\",\"is_error\":false,\"result\":\"claude answer\",\"session_id\":\"s1\"}'\n");
        return name => name == "claude" ? path : null;
    }

    /// <summary>
    /// A <c>claude</c> harness profile runs <c>claude -p</c> with the session named after the child and the call's
    /// description, the fixed deny list, and the profile's model as <c>--model</c> and its effort as <c>--effort</c>.
    /// </summary>
    [Fact]
    public async Task AClaudeProfile_RunsClaude_WithTheProfilesModelAndEffort()
    {
        var profile = new Profile("cl", Type: "sub", Provider: "claude", Model: "haiku", Effort: "low");
        var parent = new Handler(Agent(new { description = "  say\nhi  ", prompt = "Hi", model = "cl" }));
        await using (var repl = await CreateAsync(parent, Settings(profile), FakeClaude()))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go"));
        }

        Assert.Equal(["-p", "Hi", "--output-format", "stream-json", "--verbose", "--permission-mode", "plan",
            "--name", $"CodeNinja {ParentId}.1: say hi", "--disallowed-tools", ClaudeDenied, "--model", "haiku", "--effort", "low"],
            Assert.Single(Runs()));
        Assert.Equal("claude answer", Result(parent.Requests[1]));
        Assert.Equal("cl", SessionFiles.Lines(ChildPath)[0].GetProperty("profile").GetString());
    }

    /// <summary>
    /// A type that sets <c>tools</c> runs on a <c>claude</c> harness profile (here the shipped one, named by the call's
    /// <c>model</c>): the CLI gets the list as <c>--tools</c> and every MCP tool denied, and the child completes with the
    /// CLI's answer instead of the tools refusal.
    /// </summary>
    [Fact]
    public async Task ATypeThatSetsTools_OnAClaudeProfile_RunsClaudeWithTheAllowList()
    {
        WriteAgentType("reader", "tools: Read, Grep\n", "Be brief.");
        var parent = new Handler(Agent(new { description = "read it", prompt = "Read note.txt", model = "claude", subagent_type = "reader" }));
        await using (var repl = await CreateAsync(parent, Settings(TestProfiles.Shipped("claude")), FakeClaude()))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go"));
        }

        Assert.Equal(["-p", "Read note.txt", "--output-format", "stream-json", "--verbose", "--permission-mode", "plan",
            "--append-system-prompt", "Be brief.", "--name", $"CodeNinja {ParentId}.1: read it", "--tools", "Read,Grep",
            "--disallowed-tools", ClaudeDenied + ",mcp__*"], Assert.Single(Runs()));
        Assert.Equal("claude answer", Result(parent.Requests[1]));
        Assert.Single(_clients);
    }

    /// <summary>
    /// For a type that sets <c>tools</c>, the route keeps a <c>claude</c> harness profile among its candidates and drops
    /// the <c>codex</c> one; a confident pick of the <c>claude</c> profile runs it with the allow-list.
    /// </summary>
    [Fact]
    public async Task TheRoute_ForATypeThatSetsTools_KeepsTheClaudeHarness_AndDropsTheCodexOne()
    {
        var answers = new Dictionary<string, DecisionAnswer>(StringComparer.Ordinal) { ["profile"] = new("choice", Choice: "cl", Confidence: 0.9) };
        using var raw = JsonDocument.Parse(JsonSerializer.Serialize(answers, TestJson.Options));
        var engine = RecordingDecisionEngine.Answering(new DecisionResult("jev-1.13.0", answers, raw.RootElement.Clone()));
        WriteAgentType("reader", "tools: Read\n");
        var parent = new Handler(Agent(new { description = "d", prompt = "Read note.txt", subagent_type = "reader" }));
        var settings = Settings(jev: new JevSettings(ApiKey: "", Enabled: true));
        settings = settings with { Profiles = [.. settings.Profiles!, new Profile("cl", Type: "sub", Provider: "claude")] };
        var codex = FakeCli("codex", "tools");
        var claude = FakeClaude();
        await using (var repl = await CreateAsync(parent, settings, name => codex(name) ?? claude(name), engine: engine))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go"));
        }

        var (_, questions) = Assert.Single(engine.Requests);
        Assert.Equal(["parent", "cheap", "cl"], Assert.IsType<ChoiceQuestion>(Assert.Single(questions)).Options.Keys);
        Assert.Equal(["-p", "Read note.txt", "--output-format", "stream-json", "--verbose", "--permission-mode", "plan",
            "--name", $"CodeNinja {ParentId}.1: d", "--tools", "Read", "--disallowed-tools", ClaudeDenied + ",mcp__*"],
            Assert.Single(Runs()));
        Assert.Equal("claude answer", Result(parent.Requests[1]));
        Assert.Equal("route", Assert.Single(ChildLog("agent-resolution")).GetProperty("profileSource").GetString());
    }

    /// <summary>
    /// <c>agents.routing.deniedProviders</c> covers agent-type runners too: a type whose runner, by its frontmatter or by
    /// <c>agents.runners</c>, is a denied provider gets an <c>error:</c> result, and the CLI never runs.
    /// </summary>
    [Theory]
    [InlineData("frontmatter", "error: agent type 'coder' uses provider 'codex', which agents.routing.deniedProviders denies")]
    [InlineData("forced", "error: the agents.runners \"*\" runner uses provider 'codex', which agents.routing.deniedProviders denies")]
    public async Task AnAgentTypeRunner_OnADeniedProvider_IsAnErrorResult(string how, string expected)
    {
        WriteAgentType("coder", "runner: codex\n");
        object arguments = how == "frontmatter"
            ? new { description = "d", prompt = "p", subagent_type = "coder" }
            : new { description = "d", prompt = "p" };
        var parent = new Handler(Agent(arguments));
        var settings = Settings(denied: ["codex"]);
        if (how == "forced")
        {
            settings = settings with
            {
                Agents = settings.Agents! with { Runners = new Dictionary<string, string> { [AgentsSettings.AllTypes] = "codex" } }
            };
        }

        await using (var repl = await CreateAsync(parent, settings, FakeCli("codex", "tools")))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go"));
        }

        Assert.Equal(expected, Result(parent.Requests[1]));
        Assert.Empty(Runs());
        Assert.Single(_clients);
    }

    private static string AgentDescription(JsonElement request) => request.GetProperty("tools").EnumerateArray()
        .Single(t => t.GetProperty("function").GetProperty("name").GetString() == "Agent")
        .GetProperty("function").GetProperty("description").GetString()!;

    /// <summary>
    /// The <c>Agent</c> tool's description lists the profiles a call may name with <c>model</c>, in settings order and of
    /// either type, each with the route's option text and its description cut to 200 bytes, then what a harness cannot
    /// serve. A denied, an unresolvable and a not-installed harness profile are left out; a <c>chatgpt</c> profile is
    /// listed without its sign-in being read. No <c>claude</c> or <c>agy</c> agent type is offered, though both CLIs are
    /// on PATH.
    /// </summary>
    [Fact]
    public async Task TheAgentTool_ListsTheProfilesACallMayName_WithoutDeniedUnresolvableOrNotInstalledOnes()
    {
        string description = string.Concat(Enumerable.Repeat("Codex on the subscription. ", 20));
        var settings = new Settings(
            DefaultProfile: "parent",
            Profiles: [
                new("parent", Provider: "test", Model: "parent-model", Endpoint: "https://example.com/v1", ApiKey: "key", PromptVariant: "glm"),
                new("cheap", Type: "sub", Provider: "test", Model: "cheap-model", Endpoint: "https://example.com/v1", ApiKey: "key",
                    Effort: "low", Cost: "economy", Description: "Fast for quick edits."),
                new("fw", Provider: "fireworks", Model: "m", ApiKey: "key"),
                new("unset", Provider: "test", Model: "m", Endpoint: "https://example.com/v1", ApiKey: "${CN_UNSET_" + Guid.NewGuid().ToString("N") + "}"),
                new("sol", Provider: "chatgpt", Model: "gpt"),
                new("cx", Type: "sub", Provider: "codex", Description: description),
                new("oc", Type: "sub", Provider: "opencode")
            ],
            Agents: new AgentsSettings(Routing: new RoutingSettings(DeniedProviders: ["fireworks"])),
            Jev: new JevSettings(ApiKey: ""));
        var parent = new Handler(Text("root answer"));
        var codex = FakeCli("codex", "tools");
        var claude = FakeCli("claude", "tools");
        var agy = FakeCli("agy", "tools");
        await using (var repl = await CreateAsync(parent, settings, name => codex(name) ?? claude(name) ?? agy(name)))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go"));
        }

        string text = AgentDescription(parent.Requests[0]);
        // 200 bytes with the ellipsis: the longest 197-byte prefix (ASCII here), trimmed, then the 3-byte ellipsis.
        string cut = description.Trim()[..197].TrimEnd() + "…";
        Assert.EndsWith(
            "\nAvailable profiles for model\n" +
            "- \"parent\": type main; provider test; model parent-model; effort low|medium|high|xhigh|max; cost unknown.\n" +
            "- \"cheap\": type sub; provider test; model cheap-model; effort low; cost economy. Fast for quick edits.\n" +
            "- \"sol\": type main; provider chatgpt; model gpt; effort low|medium|high|xhigh|max; cost unknown.\n" +
            $"- \"cx\": type sub; provider codex; model harness default; effort low|medium|high|xhigh|max; cost unknown. {cut}\n" +
            "A harness profile (provider claude, agy, codex or opencode) runs in its own CLI, so it cannot serve a fork or a " +
            "writeScope in edit mode, and only a claude one serves a type that sets tools.", text);
        Assert.Contains("Available agent types\n- \"explorer\":", text);
        Assert.Contains("\n- \"reviewer\":", text);
        Assert.DoesNotContain("- \"claude\":", text);
        Assert.DoesNotContain("- \"agy\":", text);
    }

    /// <summary>With no profile a call may name, the <c>Agent</c> tool's description has no profile section.</summary>
    [Fact]
    public async Task TheAgentTool_HasNoProfileSection_WhenNoProfileQualifies()
    {
        var settings = new Settings(
            DefaultProfile: "parent",
            Profiles: [
                new("parent", Provider: "fireworks", Model: "parent-model", Endpoint: "https://example.com/v1", ApiKey: "key", PromptVariant: "glm"),
                new("cx", Type: "sub", Provider: "codex")
            ],
            Agents: new AgentsSettings(Routing: new RoutingSettings(DeniedProviders: ["fireworks"])),
            Jev: new JevSettings(ApiKey: ""));
        var parent = new Handler(Text("root answer"));
        await using (var repl = await CreateAsync(parent, settings, _ => null))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go"));
        }

        string text = AgentDescription(parent.Requests[0]);
        Assert.DoesNotContain("Available profiles for model", text);
        Assert.DoesNotContain("A harness profile", text);
    }

    /// <summary>A hook executor whose every <c>SubagentStop</c> answer comes from <paramref name="answer"/>.</summary>
    private sealed class StopExecutor(Func<string> answer) : IHookProcessExecutor
    {
        public Task<HookProcessOutput> ExecuteAsync(string command, string cwd, string stdinPayload, int? timeoutSeconds,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new HookProcessOutput(0, answer(), "", false, TimeSpan.Zero));
    }
}
