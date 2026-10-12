using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Hooks;
using CodeNinja.Jev;
using CodeNinja.Providers;
using CodeNinja.Tests.Search;
using CodeNinja.Tools;

namespace CodeNinja.Tests.Cli;

/// <summary>Proves the Repl adds a <c>skill.hint</c> block to the user message, never to the system message (FR12).</summary>
public sealed class ReplSkillHintTests : IDisposable
{
    private const string Prompt = "merge these two PDF files";
    private const string HintLine =
        "<cn-context kind=\"skill-hint\">The \"pdf\" skill looks relevant to this request; activate it with the Skill tool if it applies.</cn-context>";

    // The prefix names the project root (DW-112), so the folder name must not contain the "skill-hint" block kind.
    private readonly string _root = Directory.CreateTempSubdirectory("cn-repl-hint-").FullName;
    private string Project => Path.Combine(_root, "project");
    private string Home => Path.Combine(_root, "home");
    private string Xdg => Path.Combine(_root, "xdg");
    private string Sessions => Path.Combine(_root, "sessions");

    public void Dispose() => Directory.Delete(_root, true);

    private sealed class Handler(params string[] rounds) : HttpMessageHandler
    {
        private readonly Queue<string> _rounds = new(rounds);
        public List<JsonElement> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)).RootElement.Clone());
            string response = _rounds.Count > 0 ? _rounds.Dequeue() : Text("done");
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent("data: " + response + "\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
            };
        }
    }

    private sealed class HookExecutor(Func<string, HookProcessOutput> respond) : IHookProcessExecutor
    {
        public Task<HookProcessOutput> ExecuteAsync(string command, string cwd, string stdinPayload, int? timeoutSeconds,
            CancellationToken cancellationToken = default) => Task.FromResult(respond(command));
    }

    private static HookProcessOutput HookOut(int exitCode, string stderr = "") =>
        new(exitCode, exitCode == 0 ? "{}" : string.Empty, stderr, false, TimeSpan.FromMilliseconds(1));

    private static string Text(string content) => JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content } } } });

    private static string ToolCall(string id, string name, object arguments) => JsonSerializer.Serialize(new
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

    private static Settings Settings(JevSettings? jev = null, HookSettings? hooks = null) => new(
        DefaultProfile: "p",
        Profiles: new(StringComparer.OrdinalIgnoreCase)
        {
            ["p"] = new(ModelId: "m", Provider: new("https://example.com/v1", "key"), PromptVariant: "glm")
        },
        Hooks: hooks,
        Jev: jev ?? new JevSettings(ApiKey: "", Enabled: true));

    private void WriteSkill(string name, string description)
    {
        string folder = Directory.CreateDirectory(Path.Combine(Home, ".claude", "skills", name)).FullName;
        File.WriteAllText(Path.Combine(folder, "SKILL.md"), $"---\nname: {name}\ndescription: {description}\n---\nBODY");
    }

    private async Task<Repl> CreateAsync(Handler handler, Settings? settings = null, IJevClient? jev = null, string input = "",
        AgentMode mode = AgentMode.Ask, IHookProcessExecutor? hooks = null, bool oneShot = true)
    {
        Directory.CreateDirectory(Project);
        settings ??= Settings();
        ITerminal terminal = oneShot
            ? new OneShotTerminal(new StringWriter(), new StringWriter())
            : new ConsoleTerminal(new StringReader(input), new StringWriter(), new StringWriter());
        return await Repl.CreateAsync(Project, settings, settings.Profiles!["p"], terminal,
            new ReplOptions { ClientFactory = profile => new ChatCompletionsClient(new HttpClient(handler), profile),
            SessionFolder = Sessions, ProfileName = "p", InitialMode = mode, HookExecutor = hooks,
            UserHomeOverride = Home, XdgConfigHomeOverride = Xdg, JevClient = jev });
    }

    private static RecordingJevClient Jev(double choiceConfidence, double fits)
    {
        var answers = new Dictionary<string, JevAnswer>(StringComparer.Ordinal)
        {
            ["skill"] = new("choice", Choice: "pdf", Confidence: choiceConfidence),
            ["fits"] = new("noul", Noul: fits)
        };
        using var raw = JsonDocument.Parse(JsonSerializer.Serialize(answers));
        return RecordingJevClient.Answering(new JevResult("jev-1.13.0", answers, raw.RootElement.Clone()));
    }

    private static List<JsonElement> HintEvents(Repl repl, string sessions) =>
        JevEvents(repl, sessions).Where(e => e.GetProperty("point").GetString() == "skill.hint").ToList();

    private static List<JsonElement> JevEvents(Repl repl, string sessions) =>
        File.Exists(Path.Combine(sessions, repl.Session.SessionId + ".log.jsonl"))
            ? File.ReadLines(Path.Combine(sessions, repl.Session.SessionId + ".log.jsonl"))
                .Select(line => JsonDocument.Parse(line).RootElement.Clone())
                .Where(e => e.GetProperty("kind").GetString() == "jev")
                .ToList()
            : [];

    private static IEnumerable<JsonElement> Messages(JsonElement request, string role) =>
        request.GetProperty("messages").EnumerateArray().Where(m => m.GetProperty("role").GetString() == role);

    private static string Content(JsonElement message) => message.GetProperty("content").ValueKind == JsonValueKind.String
        ? message.GetProperty("content").GetString()!
        : string.Concat(message.GetProperty("content").EnumerateArray()
            .Select(p => p.TryGetProperty("text", out var t) ? t.GetString() : ""));

    private static string RequestPrompt(string state)
    {
        using var doc = JsonDocument.Parse(state);
        return doc.RootElement.GetProperty("request").GetString()!;
    }

    [Fact]
    public async Task ConfidentFit_AddsHintLineToUserMessage_AndLowConfidenceLeavesSystemAndToolsIdentical()
    {
        WriteSkill("pdf", "Merge, split and fill PDF files.");

        // (a) confident fit
        var confident = Jev(0.9, 0.85);
        var handlerA = new Handler(Text("ok"));
        await using var replA = await CreateAsync(handlerA, jev: confident);
        Assert.Equal(0, await replA.RunOneShotAsync(Prompt));

        var (state, questions) = Assert.Single(confident.Requests);
        Assert.Equal(Prompt, RequestPrompt(state));
        Assert.Contains("\"name\":\"pdf\"", state);
        var requestA = Assert.Single(handlerA.Requests);
        string userA = Content(Assert.Single(Messages(requestA, "user")));
        // The hint is the last context block, on its own line right before the prompt.
        Assert.EndsWith("\n" + HintLine + "\n" + Prompt, userA);
        Assert.Single(userA.Split('\n'), line => line == HintLine);
        Assert.Equal(1, CountOccurrences(requestA.GetRawText(), "skill-hint"));

        var hint = Assert.Single(HintEvents(replA, Sessions));
        Assert.Equal("pdf", hint.GetProperty("chosen").GetString());
        Assert.Equal(JsonValueKind.Number, hint.GetProperty("confidence").ValueKind);
        Assert.False(hint.GetProperty("fallbackUsed").GetBoolean());

        // (b) low confidence: no hint anywhere; the system message and tools are byte-identical to (a)'s.
        var unsure = Jev(0.5, 0.9);
        var handlerB = new Handler(Text("ok"));
        await using var replB = await CreateAsync(handlerB, jev: unsure);
        Assert.Equal(0, await replB.RunOneShotAsync(Prompt));

        Assert.Single(unsure.Requests);
        var requestB = Assert.Single(handlerB.Requests);
        Assert.All(requestB.GetProperty("messages").EnumerateArray(), m => Assert.DoesNotContain("skill-hint", Content(m)));
        Assert.Equal(Prompt, Content(Assert.Single(Messages(requestB, "user"))).Split('\n')[^1]);
        Assert.Equal(Content(Assert.Single(Messages(requestA, "system"))), Content(Assert.Single(Messages(requestB, "system"))),
            StringComparer.Ordinal);
        Assert.Contains("- pdf:", Content(Assert.Single(Messages(requestB, "system"))));
        Assert.Equal(requestA.GetProperty("tools").GetRawText(), requestB.GetProperty("tools").GetRawText());
        var low = Assert.Single(HintEvents(replB, Sessions));
        Assert.Equal("low-confidence", low.GetProperty("fallbackReason").GetString());
    }

    [Fact]
    public async Task UnsetKey_LogsOneNoKeyHintEvent_AndNoBlock()
    {
        WriteSkill("pdf", "Merge, split and fill PDF files.");
        string unset = "CN_JEV_UNSET_" + Guid.NewGuid().ToString("N");
        var handler = new Handler(Text("ok"));
        await using var repl = await CreateAsync(handler, Settings(new JevSettings(ApiKey: "${" + unset + "}", Enabled: true)));

        Assert.Equal(0, await repl.RunOneShotAsync(Prompt));

        var hint = Assert.Single(HintEvents(repl, Sessions));
        Assert.True(hint.GetProperty("fallbackUsed").GetBoolean());
        Assert.Equal("no-key", hint.GetProperty("fallbackReason").GetString());
        Assert.DoesNotContain("skill-hint", Assert.Single(handler.Requests).GetRawText());
    }

    [Fact]
    public async Task NotOptedIn_SendsNoHintRequest_AndLogsOneDisabledHintEvent()
    {
        // A working client stands in for an exported key; without the user's jev.enabled opt-in nothing is sent.
        WriteSkill("pdf", "Merge, split and fill PDF files.");
        var client = Jev(0.9, 0.9);
        var handler = new Handler(Text("ok"));
        await using var repl = await CreateAsync(handler, Settings(new JevSettings()), client);

        Assert.Equal(0, await repl.RunOneShotAsync(Prompt));

        Assert.Empty(client.Requests);
        var hint = Assert.Single(JevEvents(repl, Sessions));
        Assert.Equal("skill.hint", hint.GetProperty("point").GetString());
        Assert.True(hint.GetProperty("fallbackUsed").GetBoolean());
        Assert.Equal("disabled", hint.GetProperty("fallbackReason").GetString());
        Assert.DoesNotContain("skill-hint", Assert.Single(handler.Requests).GetRawText());
    }

    [Fact]
    public async Task NoSkills_MakesNoHintRequest_AndLogsNoHintEvent()
    {
        var client = Jev(0.9, 0.9);
        var handler = new Handler(Text("ok"));
        await using var repl = await CreateAsync(handler, jev: client);

        Assert.Equal(0, await repl.RunOneShotAsync(Prompt));

        Assert.Empty(client.Requests);
        Assert.Empty(HintEvents(repl, Sessions));
        Assert.DoesNotContain("skill-hint", Assert.Single(handler.Requests).GetRawText());
    }

    [Fact]
    public async Task BlockingUserPromptSubmitHook_SendsNoHintRequest()
    {
        WriteSkill("pdf", "Merge, split and fill PDF files.");
        var client = Jev(0.9, 0.9);
        var handler = new Handler(Text("ok"));
        var hooks = new HookSettings(UserPromptSubmit: [new(Matcher: "*", Hooks: [new(Command: "gate")])]);
        await using var repl = await CreateAsync(handler, Settings(hooks: hooks), client, hooks: new HookExecutor(_ => HookOut(2, "Blocked")));

        Assert.Equal(1, await repl.RunOneShotAsync(Prompt));

        Assert.Empty(client.Requests);
        Assert.Empty(handler.Requests);
        Assert.Empty(HintEvents(repl, Sessions));
    }

    [Fact]
    public async Task InteractivePrompt_SendsExactlyOneHintRequest()
    {
        WriteSkill("pdf", "Merge, split and fill PDF files.");
        var client = Jev(0.9, 0.9);
        var handler = new Handler(Text("ok"));
        await using var repl = await CreateAsync(handler, jev: client, input: "  " + Prompt + "  \n", oneShot: false);

        Assert.Equal(0, await repl.RunAsync());

        var (state, _) = Assert.Single(client.Requests);
        Assert.Equal(Prompt, RequestPrompt(state));
        Assert.EndsWith(HintLine + "\n" + Prompt, Content(Assert.Single(Messages(Assert.Single(handler.Requests), "user"))));
    }

    [Fact]
    public async Task PlanHandoffPrompt_SendsExactlyOneHintRequest_AndHintFollowsThePlanBlock()
    {
        WriteSkill("pdf", "Merge, split and fill PDF files.");
        var client = Jev(0.9, 0.9);
        string plan = Path.Combine(Project, ".agents", "plans", "plan.md");
        var handler = new Handler(
            ToolCall("w", "Write", new { file_path = plan, content = "# Plan" }),
            Text("planned"),
            Text("implemented"));
        await using var repl = await CreateAsync(handler, jev: client, input: "make a plan\ny\n", mode: AgentMode.Plan, oneShot: false);

        Assert.Equal(0, await repl.RunAsync());

        Assert.Equal(["make a plan", Repl.DefaultPlanPrompt], client.Requests.Select(r => RequestPrompt(r.State)));
        Assert.Single(client.Requests, r => RequestPrompt(r.State) == Repl.DefaultPlanPrompt);
        string editUser = Content(Messages(handler.Requests[^1], "user").Last());
        Assert.Contains("<cn-context kind=\"plan\">", editUser);
        Assert.EndsWith(HintLine + "\n" + Repl.DefaultPlanPrompt, editUser);
        Assert.Equal(2, HintEvents(repl, Sessions).Count);
    }

    [Fact]
    public async Task PlanHandoff_HintCancelled_RestoresPlanModeAndRethrows()
    {
        WriteSkill("pdf", "Merge, split and fill PDF files.");
        using var cts = new CancellationTokenSource();
        var fallback = Jev(0.9, 0.9);
        var client = new RecordingJevClient((state, questions, token) =>
        {
            if (RequestPrompt(state) == Repl.DefaultPlanPrompt)
            {
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            }

            return fallback.AskAsync(state, questions, token);
        });
        string plan = Path.Combine(Project, ".agents", "plans", "plan.md");
        var handler = new Handler(
            ToolCall("w", "Write", new { file_path = plan, content = "# Plan" }),
            Text("planned"));
        await using var repl = await CreateAsync(handler, jev: client, input: "make a plan\ny\n", mode: AgentMode.Plan, oneShot: false);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => repl.RunAsync(cts.Token));

        Assert.Equal(AgentMode.Plan, repl.Mode);
        Assert.Equal(2, client.Requests.Count);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task StopHookContinuation_SendsNoExtraHintRequest()
    {
        WriteSkill("pdf", "Merge, split and fill PDF files.");
        var client = Jev(0.9, 0.9);
        var handler = new Handler(Text("first"), Text("second"));
        int stops = 0;
        var hooks = new HookSettings(Stop: [new(Matcher: "*", Hooks: [new(Command: "stop")])]);
        await using var repl = await CreateAsync(handler, Settings(hooks: hooks), client,
            hooks: new HookExecutor(_ => ++stops == 1 ? HookOut(2, "Keep going") : HookOut(0)));

        Assert.Equal(0, await repl.RunOneShotAsync(Prompt));

        Assert.Equal(2, handler.Requests.Count);
        var (state, _) = Assert.Single(client.Requests);
        Assert.Equal(Prompt, RequestPrompt(state));
        Assert.DoesNotContain("skill-hint", Content(Messages(handler.Requests[1], "user").Last()));
        Assert.Single(HintEvents(repl, Sessions));
    }

    private static int CountOccurrences(string text, string value)
    {
        int count = 0;
        for (int i = text.IndexOf(value, StringComparison.Ordinal); i >= 0; i = text.IndexOf(value, i + value.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }
}
