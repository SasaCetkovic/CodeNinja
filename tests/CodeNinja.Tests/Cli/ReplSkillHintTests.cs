using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Decisions;
using CodeNinja.Hooks;
using CodeNinja.Providers;
using CodeNinja.Skills;
using CodeNinja.Tests.Search;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// The REPL's <c>skill.hint</c> wiring (FR12): a confident fit adds the hint block to the user message, never to the system
/// message or the tools; without the opt-in, or when UserPromptSubmit blocks the prompt, no hint request is sent.
/// </summary>
public sealed class ReplSkillHintTests : IDisposable
{
    private const string Prompt = "merge these two PDF files";

    // The prefix names the project root (DW-112), so the folder name must not contain the "skill-hint" block kind.
    private readonly string _root = Directory.CreateTempSubdirectory("cn-repl-hint-").FullName;
    private string Project => Path.Combine(_root, "project");
    private string Home => Path.Combine(_root, "home");
    private string Xdg => Path.Combine(_root, "xdg");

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

    private static string Text(string content) => JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content } } } }, TestJson.Options);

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

    private string Sessions(string name) => Path.Combine(_root, "sessions-" + name);

    /// <summary>A one-shot REPL whose session files go to <see cref="Sessions"/>(<paramref name="name"/>).</summary>
    private async Task<Repl> CreateAsync(string name, Handler handler, Settings? settings = null, IDecisionEngine? jev = null,
        IHookProcessExecutor? hooks = null)
    {
        Directory.CreateDirectory(Project);
        settings ??= Settings();
        return await TestRepl.CreateAsync(Project, settings, settings.Profiles!["p"], new OneShotTerminal(new StringWriter(), new StringWriter()),
            new ReplOptions { ClientFactory = profile => new ChatCompletionsClient(new HttpClient(handler), profile),
            SessionFolder = Sessions(name), ProfileName = "p", HookExecutor = hooks,
            UserHomeOverride = Home, XdgConfigHomeOverride = Xdg, DecisionEngine = jev });
    }

    private static RecordingDecisionEngine Jev(double choiceConfidence, double fits)
    {
        var answers = new Dictionary<string, DecisionAnswer>(StringComparer.Ordinal)
        {
            ["skill"] = new("choice", Choice: "pdf", Confidence: choiceConfidence),
            ["fits"] = new("noul", Noul: fits)
        };
        using var raw = JsonDocument.Parse(JsonSerializer.Serialize(answers, TestJson.Options));
        return RecordingDecisionEngine.Answering(new DecisionResult("jev-1.13.0", answers, raw.RootElement.Clone()));
    }

    /// <summary>The <c>jev</c> records of the diagnostics logs in a REPL's sessions folder.</summary>
    private List<JsonElement> JevEvents(string name) =>
        Directory.Exists(Sessions(name))
            ? Directory.EnumerateFiles(Sessions(name), "*.log.jsonl")
                .SelectMany(File.ReadLines)
                .Select(line => JsonDocument.Parse(line).RootElement.Clone())
                .Where(e => e.GetProperty("kind").GetString() == "jev")
                .ToList()
            : [];

    private List<JsonElement> HintEvents(string name) =>
        JevEvents(name).Where(e => e.GetProperty("point").GetString() == "skill.hint").ToList();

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
        string hintLine = SkillHintPoint.ContextBlock("pdf");

        // (a) confident fit
        var confident = Jev(0.9, 0.85);
        var handlerA = new Handler(Text("ok"));
        await using var replA = await CreateAsync("a", handlerA, jev: confident);
        Assert.Equal(0, await replA.RunOneShotAsync(Prompt));

        var (state, _) = Assert.Single(confident.Requests);
        Assert.Equal(Prompt, RequestPrompt(state));
        Assert.Contains("\"name\":\"pdf\"", state);
        var requestA = Assert.Single(handlerA.Requests);
        string userA = Content(Assert.Single(Messages(requestA, "user")));
        // The hint is the last context block, on its own line right before the prompt, and nowhere else.
        Assert.EndsWith("\n" + hintLine + "\n" + Prompt, userA);
        Assert.Single(userA.Split('\n'), line => line == hintLine);
        Assert.DoesNotContain("skill-hint", Content(Assert.Single(Messages(requestA, "system"))));
        Assert.DoesNotContain("skill-hint", requestA.GetProperty("tools").GetRawText());

        var hint = Assert.Single(HintEvents("a"));
        Assert.Equal("pdf", hint.GetProperty("chosen").GetString());
        Assert.Equal(JsonValueKind.Number, hint.GetProperty("confidence").ValueKind);
        Assert.False(hint.GetProperty("fallbackUsed").GetBoolean());

        // (b) low confidence: no hint anywhere; the system message and tools are byte-identical to (a)'s.
        var unsure = Jev(0.5, 0.9);
        var handlerB = new Handler(Text("ok"));
        await using var replB = await CreateAsync("b", handlerB, jev: unsure);
        Assert.Equal(0, await replB.RunOneShotAsync(Prompt));

        Assert.Single(unsure.Requests);
        var requestB = Assert.Single(handlerB.Requests);
        Assert.All(requestB.GetProperty("messages").EnumerateArray(), m => Assert.DoesNotContain("skill-hint", Content(m)));
        Assert.Equal(Prompt, Content(Assert.Single(Messages(requestB, "user"))).Split('\n')[^1]);
        Assert.Equal(Content(Assert.Single(Messages(requestA, "system"))), Content(Assert.Single(Messages(requestB, "system"))),
            StringComparer.Ordinal);
        Assert.Contains("- pdf:", Content(Assert.Single(Messages(requestB, "system"))));
        Assert.Equal(requestA.GetProperty("tools").GetRawText(), requestB.GetProperty("tools").GetRawText());
        Assert.Equal("low-confidence", Assert.Single(HintEvents("b")).GetProperty("fallbackReason").GetString());
    }

    [Fact]
    public async Task NotOptedIn_SendsNoHintRequest_AndLogsOneDisabledHintEvent()
    {
        // A working client stands in for an exported key; without the user's jev.enabled opt-in nothing is sent.
        WriteSkill("pdf", "Merge, split and fill PDF files.");
        var client = Jev(0.9, 0.9);
        var handler = new Handler(Text("ok"));
        await using var repl = await CreateAsync("off", handler, Settings(new JevSettings()), client);

        Assert.Equal(0, await repl.RunOneShotAsync(Prompt));

        Assert.Empty(client.Requests);
        var hint = Assert.Single(JevEvents("off"));
        Assert.Equal("skill.hint", hint.GetProperty("point").GetString());
        Assert.True(hint.GetProperty("fallbackUsed").GetBoolean());
        Assert.Equal("disabled", hint.GetProperty("fallbackReason").GetString());
        Assert.DoesNotContain("skill-hint", Assert.Single(handler.Requests).GetRawText());
    }

    [Fact]
    public async Task BlockingUserPromptSubmitHook_SendsNoHintRequest()
    {
        WriteSkill("pdf", "Merge, split and fill PDF files.");
        var client = Jev(0.9, 0.9);
        var handler = new Handler(Text("ok"));
        var hooks = new HookSettings(UserPromptSubmit: [new(Matcher: "*", Hooks: [new(Command: "gate")])]);
        await using var repl = await CreateAsync("blocked", handler, Settings(hooks: hooks), client,
            new HookExecutor(_ => new HookProcessOutput(2, string.Empty, "Blocked", false, TimeSpan.FromMilliseconds(1))));

        Assert.Equal(1, await repl.RunOneShotAsync(Prompt));

        Assert.Empty(client.Requests);
        Assert.Empty(handler.Requests);
        Assert.Empty(HintEvents("blocked"));
    }
}
