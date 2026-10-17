using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.CodeIntel;
using CodeNinja.Config;
using CodeNinja.Hooks;
using CodeNinja.Providers;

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
        IHookProcessExecutor? executor = null, HookSettings? hooks = null, bool defer = false)
    {
        Directory.CreateDirectory(Project);
        var settings = new Settings(DefaultProfile: "test", Profiles: new Dictionary<string, Profile>
        {
            ["test"] = new(ModelId: "test", Provider: new("https://example.com/v1", "key"))
        }, Tools: new(MaxResultChars: max), Hooks: hooks);
        return await TestRepl.CreateAsync(Project, settings, settings.Profiles!["test"],
            new ConsoleTerminal(new StringReader(""), new StringWriter(), errors ?? new StringWriter()),
            new ReplOptions { ClientFactory = profile => new ChatCompletionsClient(new HttpClient(handler), profile),
            SessionFolder = Sessions, HookExecutor = executor, DeferRepoMap = defer,
            RepoMapFactory = (_, _, _) => Task.FromResult(RepoMapSnapshot.Empty), UserHomeOverride = Home });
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
                    function = new { name = call.Name, arguments = JsonSerializer.Serialize(call.Arguments, TestJson.Options) }
                }).ToArray()
            };
            string chunk = JsonSerializer.Serialize(new { choices = new[] { new { delta } } }, TestJson.Options);
            return new(HttpStatusCode.OK) { Content = new StringContent("data: " + chunk + "\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream") };
        }
    }

    private static string Prefix(JsonElement request) => request.GetProperty("messages").EnumerateArray()
        .Single(message => message.GetProperty("role").GetString() == "system").GetProperty("content").GetString()!;
    private static string[] Results(JsonElement request) => request.GetProperty("messages").EnumerateArray()
        .Where(message => message.GetProperty("role").GetString() == "tool")
        .Select(message => message.GetProperty("content").GetString()!).ToArray();

    private static bool AlreadyLoaded(string result) =>
        result.Contains("already loaded", StringComparison.Ordinal) && !result.Contains("BODY", StringComparison.Ordinal)
            && !result.Contains("PRIVATE", StringComparison.Ordinal);

    [Fact]
    public async Task RealRequestsKeepPrefixMetadataOnlyAndDeduplicateBatchRoundTurnResumeAndFork()
    {
        string body = "\r\nPRIVATE Žluťoučký 🥷\r\n  \t\r\n\r\n" + new string('z', 300);
        string path = Write("test", body);
        var errors = new StringWriter();
        var handler = new Handler([Skill("test"), Skill("test")], [Skill("test")], [], [Skill("test")]);
        await using (var repl = await CreateAsync(handler, errors, max: 20))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("activate"));
            Assert.Equal(0, await repl.RunOneShotAsync("again"));
        }
        string id = SessionFiles.IdOf(SessionFiles.Single(Sessions));

        // The prefix carries the metadata only and, like the tool list, never changes.
        Assert.All(handler.Requests, request => Assert.DoesNotContain("PRIVATE", Prefix(request)));
        Assert.Single(handler.Requests.Select(Prefix).Distinct());
        Assert.Single(handler.Requests.Select(request => request.GetProperty("tools").GetRawText()).Distinct());

        // One call of a batch activates: its result carries the whole body although it is over tools.maxResultChars, and
        // nothing is spilled. The other call, a later round and the next turn find the skill loaded.
        var firstBatch = Results(handler.Requests[1]);
        Assert.Equal(2, firstBatch.Length);
        string activated = Assert.Single(firstBatch, result => result.Contains("PRIVATE", StringComparison.Ordinal));
        Assert.Equal(body, activated[(activated.IndexOf("\n\n", StringComparison.Ordinal) + 2)..]);
        Assert.Single(firstBatch, AlreadyLoaded);
        Assert.All(Results(handler.Requests[^1]).Skip(2), result => Assert.True(AlreadyLoaded(result), result));
        Assert.Empty(Directory.GetDirectories(Sessions));
        Assert.Contains("tools.maxResultChars", errors.ToString());
        Assert.Single(File.ReadLines(Path.Combine(Sessions, id + ".log.jsonl")), line => line.Contains("skill-warning"));

        // Resume rediscovers the metadata, but a previously loaded skill never needs its body read again, in the resumed
        // session or in a fork of it.
        Write("test", "different body");
        var resumedHandler = new Handler([Skill("test")],
            [new("Agent", new { description = "fork", prompt = "use the skill", context = "fork" })], [Skill("test")])
        {
            OnRequest = count => { if (count == 1) File.Delete(path); }
        };
        await using var resumed = await CreateAsync(resumedHandler, defer: true);
        Assert.True(await resumed.ResumeAsync(id, null));
        Assert.Equal(0, await resumed.RunOneShotAsync("resumed"));
        Assert.Equal(5, resumedHandler.Requests.Count);
        Assert.True(AlreadyLoaded(Results(resumedHandler.Requests[1])[^1]));
        Assert.True(AlreadyLoaded(Results(resumedHandler.Requests[3])[^1]));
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

        // A blocked call loads nothing; the rewritten one loads the skill it was rewritten to, which a call by that name then
        // finds loaded, and the original is still activated afterwards.
        var results = Results(handler.Requests[^1]);
        Assert.Equal(4, results.Length);
        Assert.Contains("blocked", results[0]);
        Assert.DoesNotContain("BODY", results[0]);
        Assert.EndsWith("REWRITTEN BODY", results[1]);
        Assert.True(AlreadyLoaded(results[2]), results[2]);
        Assert.EndsWith("ORIGINAL BODY", results[3]);

        // A missing file is an error the model can retry once the file is back.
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

    private sealed class Executor(Func<string, int, string> response) : IHookProcessExecutor
    {
        private int _calls;
        public Task<HookProcessOutput> ExecuteAsync(string command, string cwd, string stdinPayload, int? timeoutSeconds, CancellationToken cancellationToken = default) =>
            Task.FromResult(new HookProcessOutput(0, response(stdinPayload, Interlocked.Increment(ref _calls)), "", false, TimeSpan.Zero));
    }
}
