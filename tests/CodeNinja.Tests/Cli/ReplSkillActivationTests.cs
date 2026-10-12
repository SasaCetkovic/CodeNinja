using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.CodeIntel;
using CodeNinja.Config;
using CodeNinja.Hooks;
using CodeNinja.Providers;
using CodeNinja.Session;
using CodeNinja.Skills;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

public sealed class ReplSkillActivationTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-repl-activation-").FullName;
    private string Project => Path.Combine(_root, "project");
    private string Home => Path.Combine(_root, "home");
    private string Sessions => Path.Combine(_root, "sessions");
    public void Dispose() => Directory.Delete(_root, true);

    private string Write(string name, string body)
    {
        string folder = Directory.CreateDirectory(Path.Combine(Project, ".agents", "skills", name)).FullName;
        string path = Path.Combine(folder, "SKILL.md");
        File.WriteAllText(path, $"---\r\nname: {name}\r\ndescription: Test {name}\r\n---\r\n" + body);
        return path;
    }

    private async Task<Repl> CreateAsync(Handler handler, StringWriter? errors = null, int max = 10000,
        AgentMode mode = AgentMode.Ask, IHookProcessExecutor? executor = null, HookSettings? hooks = null, bool defer = false)
    {
        Directory.CreateDirectory(Project);
        var settings = new Settings(DefaultProfile: "test", Profiles: new Dictionary<string, Profile>
        {
            ["test"] = new(ModelId: "test", Provider: new("https://example.com/v1", "key"))
        }, Tools: new(MaxResultChars: max), Hooks: hooks);
        return await Repl.CreateAsync(Project, settings, settings.Profiles!["test"],
            new ConsoleTerminal(new StringReader(""), new StringWriter(), errors ?? new StringWriter()),
            new ReplOptions { ClientFactory = profile => new ChatCompletionsClient(new HttpClient(handler), profile),
            SessionFolder = Sessions, InitialMode = mode, HookExecutor = executor, RepoMap = RepoMapSnapshot.Empty,
            DeferRepoMap = defer, RepoMapFactory = (_, _, _) => Task.FromResult(RepoMapSnapshot.Empty), UserHomeOverride = Home });
    }

    private sealed record Call(string Name, object Arguments);
    private static Call Skill(string name) => new("Skill", new { name });
    private sealed class Handler(params Call[][] rounds) : HttpMessageHandler
    {
        public List<JsonElement> Requests { get; } = [];
        public Action<int>? OnRequest { get; init; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)).RootElement.Clone());
            OnRequest?.Invoke(Requests.Count);
            var calls = Requests.Count <= rounds.Length ? rounds[Requests.Count - 1] : [];
            object delta = calls.Length == 0 ? new { content = "done" } : new
            {
                tool_calls = calls.Select((call, index) => new
                {
                    index, id = $"c{Requests.Count}-{index}", type = "function",
                    function = new { name = call.Name, arguments = JsonSerializer.Serialize(call.Arguments) }
                }).ToArray()
            };
            string chunk = JsonSerializer.Serialize(new { choices = new[] { new { delta } } });
            return new(HttpStatusCode.OK) { Content = new StringContent("data: " + chunk + "\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream") };
        }
    }

    private static string Prefix(JsonElement request) => request.GetProperty("messages").EnumerateArray()
        .Single(message => message.GetProperty("role").GetString() == "system").GetProperty("content").GetString()!;
    private static string[] Results(JsonElement request) => request.GetProperty("messages").EnumerateArray()
        .Where(message => message.GetProperty("role").GetString() == "tool")
        .Select(message => message.GetProperty("content").GetString()!).ToArray();

    [Fact]
    public async Task RealRequestsKeepPrefixMetadataOnlyAndDeduplicateBatchRoundTurnResumeAndFork()
    {
        string body = "\r\nPRIVATE Žluťoučký 🥷\r\n  \t\r\n\r\n" + new string('z', 300);
        string path = Write("test", body);
        var errors = new StringWriter();
        var handler = new Handler([Skill("test"), Skill("test")], [Skill("test")], [], [Skill("test")]);
        string id;
        IReadOnlyList<ChatMessage> fork;
        await using (var repl = await CreateAsync(handler, errors, max: 20))
        {
            var tool = Assert.IsType<ToolFunction>(Assert.Single(repl.Tools, tool => tool.Name == "Skill"));
            Assert.Equal("read", ToolFunction.ToolAccess(tool));
            Assert.True(tool.PreserveSuccessfulResult);
            string schema = tool.JsonSchema.GetRawText();
            Assert.Equal(0, await repl.RunOneShotAsync("activate"));
            Assert.Equal(0, await repl.RunOneShotAsync("again"));
            Assert.Equal(schema, tool.JsonSchema.GetRawText());
            id = repl.Session.SessionId;
            fork = repl.Session.ForkSnapshot();
            Assert.False(Directory.Exists(repl.ToolInvoker.SpillFolder));
        }
        Assert.All(handler.Requests, request => Assert.DoesNotContain("PRIVATE", Prefix(request)));
        Assert.Single(handler.Requests.Select(Prefix).Distinct());
        var firstBatch = Results(handler.Requests[1]);
        Assert.Equal(2, firstBatch.Length);
        Assert.Single(firstBatch, result => result.StartsWith("Skill activated:"));
        string activated = firstBatch.Single(result => result.StartsWith("Skill activated:"));
        Assert.Equal(body, activated[(activated.IndexOf("\n\n", StringComparison.Ordinal) + 2)..]);
        Assert.Single(firstBatch, result => result == "Skill already loaded: \"test\"");
        Assert.All(Results(handler.Requests[^1]).Skip(2), result => Assert.Equal("Skill already loaded: \"test\"", result));
        Assert.Contains("tools.maxResultChars", errors.ToString());
        Assert.Single(File.ReadLines(Path.Combine(Sessions, id + ".log.jsonl")), line => line.Contains("skill-warning"));
        Assert.Equal(["test"], SkillActivation.LoadedIdentities(fork));

        // Rediscover metadata on resume, but a previously loaded skill never needs its body read again.
        Write("test", "different body");
        var resumedHandler = new Handler([Skill("test")]) { OnRequest = count => { if (count == 1) File.Delete(path); } };
        await using var resumed = await CreateAsync(resumedHandler, defer: true);
        Assert.True(await resumed.ResumeAsync(id, null));
        Assert.Equal(0, await resumed.RunOneShotAsync("resumed"));
        Assert.Equal("Skill already loaded: \"test\"", Results(resumedHandler.Requests[^1])[^1]);
        var activation = new SkillActivation(() => SkillCatalog.Empty);
        Assert.Equal("Skill already loaded: \"test\"", await activation.ActivateAsync("test", null, fork));
    }

    [Fact]
    public async Task MissingFileAndPreHookBlockRemainRetryableAndRewritesUseActualIdentity()
    {
        string path = Write("original", "ORIGINAL BODY");
        Write("rewritten", "REWRITTEN BODY");
        var executor = new Executor((payload, count) => count switch
        {
            1 => "{\"decision\":\"block\",\"reason\":\"try again\"}",
            2 => "{\"hookSpecificOutput\":{\"hookEventName\":\"PreToolUse\",\"updatedInput\":{\"name\":\"rewritten\"}}}",
            _ => "{}"
        });
        var hooks = new HookSettings(PreToolUse: [new("Skill", [new(Command: "pre")])]);
        var handler = new Handler([Skill("original")], [Skill("original")], [Skill("rewritten")], [Skill("original")], []);
        await using var repl = await CreateAsync(handler, executor: executor, hooks: hooks);
        Assert.Equal(0, await repl.RunOneShotAsync("go"));
        var results = Results(handler.Requests[^1]);
        Assert.StartsWith("tool call blocked:", results[0]);
        Assert.StartsWith("Skill activated: \"rewritten\"", results[1]);
        Assert.Equal("Skill already loaded: \"rewritten\"", results[2]);
        Assert.StartsWith("Skill activated: \"original\"", results[3]);

        var retryHandler = new Handler([Skill("original")], [Skill("original")])
        {
            OnRequest = count => { if (count == 1) File.Delete(path); if (count == 2) Write("original", "REPAIRED"); }
        };
        await using var retry = await CreateAsync(retryHandler);
        Assert.Equal(0, await retry.RunOneShotAsync("retry"));
        var retries = Results(retryHandler.Requests[^1]);
        Assert.StartsWith("error:", retries[0]);
        Assert.EndsWith("REPAIRED", retries[1]);
    }

    [Fact]
    public async Task PostHookBlockDoesNotSuppressSuccessfulRetryInTheSameBatch()
    {
        const string body = "BODY WITH TRAILING WHITESPACE\r\n\r\n";
        Write("test", body);
        var executor = new Executor((_, count) => count == 1 ? "{\"decision\":\"block\",\"reason\":\"retry\"}" : "{\"additionalContext\":\"POST CONTEXT\"}");
        var hooks = new HookSettings(PostToolUse: [new("Skill", [new(Command: "post")])]);
        var handler = new Handler([Skill("test"), Skill("test")], [Skill("test")]);
        await using var repl = await CreateAsync(handler, max: 1, executor: executor, hooks: hooks);
        Assert.Equal(0, await repl.RunOneShotAsync("go"));
        var results = Results(handler.Requests[^1]);
        Assert.Single(results, result => result.StartsWith("tool call blocked:"));
        string success = Assert.Single(results, result => result.StartsWith("Skill activated:"));
        Assert.Contains(body + "\nPOST CONTEXT", success);
        Assert.StartsWith("Skill already loaded:", results[^1]);
        Assert.Equal(["test"], SkillActivation.LoadedIdentities(repl.Session.Transcript));
    }

    [Theory]
    [InlineData(AgentMode.Ask, false)]
    [InlineData(AgentMode.Plan, false)]
    [InlineData(AgentMode.Edit, true)]
    public async Task DependenciesLoadOnlyOnRequestAndBashUsesExistingModeGate(AgentMode mode, bool execute)
    {
        string skill = Write("test", "Read resource.txt and run script.sh with Bash.");
        string folder = Path.GetDirectoryName(skill)!;
        string resource = Path.Combine(folder, "resource.txt");
        File.WriteAllText(resource, "PRIVATE RESOURCE");
        string script = Path.Combine(folder, "script.sh");
        string marker = Path.Combine(folder, "executed");
        File.WriteAllText(script, "echo SCRIPT OUTPUT\nprintf done > '" + marker + "'\n");
        var handler = new Handler([Skill("test")], [new("Read", new { file_path = resource })], [new("Bash", new { command = "bash '" + script + "'" })]);
        await using var repl = await CreateAsync(handler, mode: mode);
        Assert.Equal(0, await repl.RunOneShotAsync("dependencies"));
        string[] results = Results(handler.Requests[^1]);
        Assert.DoesNotContain("PRIVATE RESOURCE", results[0]);
        Assert.Contains("PRIVATE RESOURCE", results[1]);
        Assert.Equal(execute, File.Exists(marker));
        if (execute) Assert.Contains("SCRIPT OUTPUT", results[2]);
        else Assert.StartsWith("tool call blocked:", results[2]);
    }

    private sealed class Executor(Func<string, int, string> response) : IHookProcessExecutor
    {
        private int _calls;
        public Task<HookProcessOutput> ExecuteAsync(string command, string cwd, string stdinPayload, int? timeoutSeconds, CancellationToken cancellationToken = default) =>
            Task.FromResult(new HookProcessOutput(0, response(stdinPayload, Interlocked.Increment(ref _calls)), "", false, TimeSpan.Zero));
    }
}
