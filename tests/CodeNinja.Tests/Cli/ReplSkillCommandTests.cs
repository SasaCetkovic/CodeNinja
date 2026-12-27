using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.CodeIntel;
using CodeNinja.Config;
using CodeNinja.Hooks;
using CodeNinja.Providers;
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

    private async Task<Repl> CreateAsync(Handler handler, string script, StringWriter output, StringWriter errors,
        IHookProcessExecutor? executor = null, HookSettings? hooks = null)
    {
        Directory.CreateDirectory(Project);
        var settings = new Settings(DefaultProfile: "test", Profiles: [
            new("test", Model: "test", Endpoint: "https://example.com/v1", ApiKey: "key")
        ], Hooks: hooks);
        return await TestRepl.CreateAsync(Project, settings, settings.ProfileNamed("test"),
            new ConsoleTerminal(new StringReader(script), output, errors),
            new ReplOptions { ClientFactory = profile => new ChatCompletionsClient(new HttpClient(handler), profile),
            SessionFolder = Sessions, HookExecutor = executor,
            RepoMapFactory = (_, _, _) => Task.FromResult(RepoMapSnapshot.Empty), UserHomeOverride = Home });
    }

    /// <summary>Answers every request with <c>done</c> and keeps the request bodies.</summary>
    private sealed class Handler : HttpMessageHandler
    {
        public List<JsonElement> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)).RootElement.Clone());
            string chunk = FakeChatSse.Text("done");
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent("data: " + chunk + "\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
            };
        }
    }

    private static JsonElement[] Messages(JsonElement request) => request.GetProperty("messages").EnumerateArray().ToArray();

    [Fact]
    public async Task ASkillCommandAddsTheSkillCallAndResultBeforeTheModelIsCalled()
    {
        WriteSkill("review-guide");
        var handler = new Handler();
        var output = new StringWriter();
        var errors = new StringWriter();
        await using var repl = await CreateAsync(handler, "/review-guide check Foo\n/exit\n", output, errors);

        Assert.Equal(0, await repl.RunAsync());

        // The one request already carries the user's text, the Skill call and its result with the skill's body.
        var request = Assert.Single(handler.Requests);
        var messages = Messages(request);
        Assert.Equal(["system", "user", "assistant", "tool"], messages.Select(m => m.GetProperty("role").GetString()));
        Assert.EndsWith("\ncheck Foo", messages[1].GetProperty("content").GetString());
        var call = Assert.Single(messages[2].GetProperty("tool_calls").EnumerateArray());
        Assert.Equal("Skill", call.GetProperty("function").GetProperty("name").GetString());
        using (var arguments = JsonDocument.Parse(call.GetProperty("function").GetProperty("arguments").GetString()!))
            Assert.Equal("review-guide", arguments.RootElement.GetProperty("name").GetString());
        Assert.Equal(call.GetProperty("id").GetString(), messages[3].GetProperty("tool_call_id").GetString());
        Assert.EndsWith("Check each change.", messages[3].GetProperty("content").GetString());

        // Shown as tool activity, before the answer.
        string stdout = output.ToString();
        Assert.InRange(stdout.IndexOf("review-guide", StringComparison.Ordinal), 0, stdout.IndexOf("done", StringComparison.Ordinal));
        Assert.DoesNotContain('\u001b', stdout);
        Assert.DoesNotContain("error", errors.ToString());

        // The session records the call and its result before the answer.
        var transcript = SessionFiles.Transcript(SessionFiles.Single(Sessions), repl);
        Assert.Equal(["user", "assistant", "tool", "assistant"], transcript.Select(m => m.Role.Value));
        Assert.Equal("Skill", Assert.Single(transcript[1].Contents.OfType<FunctionCallContent>()).Name);
        Assert.Equal(["/review-guide check Foo"], Repl.ExtractPromptHistory(transcript));
        Assert.Equal(new Repl.ResumedExchange("/review-guide check Foo", "done"), Repl.ExtractLastExchange(transcript));
    }

    [Fact]
    public async Task TheUserPromptSubmitHookSeesTheSkillPrompt_ABlockSendsAndActivatesNothing_AndTheSkillCallRunsNoToolHooks()
    {
        WriteSkill("review-guide");
        var executor = new RecordingExecutor(prompt => prompt != "check Foo");
        var hooks = new HookSettings(
            UserPromptSubmit: [new("*", [new(Command: "prompt")])],
            PreToolUse: [new(".*", [new(Command: "pre")])],
            PostToolUse: [new(".*", [new(Command: "post")])]);
        var handler = new Handler();
        var errors = new StringWriter();
        await using var repl = await CreateAsync(handler, "/review-guide check Foo\n/review-guide go on\n/exit\n", new StringWriter(), errors,
            executor: executor, hooks: hooks);

        Assert.Equal(0, await repl.RunAsync());

        // Each prompt hook saw the text after the command; the first blocked, so only the second command sent a request.
        Assert.Equal(["check Foo", "go on"], executor.Prompts);
        Assert.Contains("blocked by test", errors.ToString());
        var messages = Messages(Assert.Single(handler.Requests));
        Assert.EndsWith("go on", messages[1].GetProperty("content").GetString());

        // The blocked command activated nothing: the second one's call still activates the skill, once.
        Assert.EndsWith("Check each change.", messages[^1].GetProperty("content").GetString());
        var transcript = SessionFiles.Transcript(SessionFiles.Single(Sessions), repl);
        Assert.Single(transcript.SelectMany(m => m.Contents).OfType<FunctionCallContent>(), call => call.Name == "Skill");

        // The skill call ran no tool hooks.
        Assert.Equal(["UserPromptSubmit", "UserPromptSubmit"], executor.Events);
    }

    [Fact]
    public async Task ABuiltInCommandWinsOverASkillOfTheSameName()
    {
        WriteSkill("help");
        var handler = new Handler();
        await using var repl = await CreateAsync(handler, "/help\n/exit\n", new StringWriter(), new StringWriter());

        Assert.Equal(0, await repl.RunAsync());

        // The skill would have sent its call; the built-in sends nothing.
        Assert.Empty(handler.Requests);
        Assert.Empty(SessionFiles.All(Sessions));
    }

    /// <summary>
    /// Records each hook's event and each <c>UserPromptSubmit</c> prompt; a prompt <paramref name="allow"/> refuses is
    /// blocked with exit code 2.
    /// </summary>
    private sealed class RecordingExecutor(Func<string, bool> allow) : IHookProcessExecutor
    {
        public List<string> Events { get; } = [];
        public List<string> Prompts { get; } = [];

        public Task<HookProcessOutput> ExecuteAsync(string command, string cwd, string stdinPayload, int? timeoutSeconds,
            CancellationToken cancellationToken = default)
        {
            using var doc = JsonDocument.Parse(stdinPayload);
            string name = doc.RootElement.GetProperty("hook_event_name").GetString()!;
            lock (Events) Events.Add(name);
            if (name != "UserPromptSubmit") return Task.FromResult(new HookProcessOutput(0, "{}", "", false, TimeSpan.Zero));
            string prompt = doc.RootElement.TryGetProperty("prompt", out var p) ? p.GetString() ?? "" : "";
            lock (Prompts) Prompts.Add(prompt);
            return Task.FromResult(allow(prompt)
                ? new HookProcessOutput(0, "{}", "", false, TimeSpan.Zero)
                : new HookProcessOutput(2, "", "blocked by test", false, TimeSpan.Zero));
        }
    }

    [Fact]
    public async Task AnUnknownCommandSendsNothing_AndQuitInAnyCaseEndsTheSession()
    {
        var handler = new Handler();
        var output = new StringWriter();
        await using var repl = await CreateAsync(handler, "/nosuch\n/QUIT\nnever sent\n", output, new StringWriter());

        Assert.Equal(0, await repl.RunAsync());

        // The unknown command is named back; /QUIT ends the session before the next line is read as a prompt.
        Assert.Contains("/nosuch", output.ToString());
        Assert.Empty(handler.Requests);
        Assert.Empty(SessionFiles.All(Sessions));
    }
}
