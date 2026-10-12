using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Providers;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

public sealed class ReplToolPipelineTests : IDisposable
{
    private readonly string _projectRoot = Directory.CreateTempSubdirectory("cn-repl-project-").FullName;
    private readonly string _sessionFolder = Path.Combine(Path.GetTempPath(), "cn-tool-pipeline-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        Directory.Delete(_projectRoot, recursive: true);
        if (Directory.Exists(_sessionFolder)) Directory.Delete(_sessionFolder, recursive: true);
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public List<string> Bodies { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            var sse = "data: {\"choices\":[{\"delta\":{\"content\":\"ok\"}}]}\n\ndata: [DONE]\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        }
    }

    private static Settings CreateSettings(int maxIterations = 7) => new(
        DefaultProfile: "p",
        Profiles: new Dictionary<string, Profile>(StringComparer.OrdinalIgnoreCase)
        {
            ["p"] = new Profile(ModelId: "m", Provider: new ProviderSettings("https://p.example.com", "k"), PromptVariant: "glm"),
            ["q"] = new Profile(ModelId: "m2", Provider: new ProviderSettings("https://q.example.com", "k"), PromptVariant: "qwen")
        },
        Tools: new ToolSettings(MaxIterations: maxIterations),
        Jev: new JevSettings(ApiKey: ""));

    private static void AssertKeysSorted(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = element.EnumerateObject().Select(p => p.Name).ToList();
            Assert.Equal(names.OrderBy(n => n, StringComparer.Ordinal), names);
            foreach (var p in element.EnumerateObject()) AssertKeysSorted(p.Value);
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray()) AssertKeysSorted(item);
        }
    }

    [Fact]
    public async Task Turn_HttpRequestBody_CarriesSortedCanonicalTools()
    {
        var handler = new CapturingHandler();
        var terminal = new ConsoleTerminal(new StringReader("what is here?\n/exit\n"), new StringWriter(), new StringWriter());
        var settings = CreateSettings();
        await using var repl = await Repl.CreateAsync(_projectRoot, settings, settings.Profiles!["p"], terminal,
            new ReplOptions { ClientFactory = p => new ChatCompletionsClient(new HttpClient(handler), p), SessionFolder = _sessionFolder });

        await repl.RunAsync();

        using var doc = JsonDocument.Parse(Assert.Single(handler.Bodies));
        var tools = doc.RootElement.GetProperty("tools").EnumerateArray().ToList();
        Assert.Equal(["Agent", "Bash", "Delete", "Edit", "Glob", "Grep", "Read", "Search", "Skill", "Symbols", "Write"], tools.Select(t => t.GetProperty("function").GetProperty("name").GetString()));

        foreach (var tool in tools)
        {
            AssertKeysSorted(tool.GetProperty("function").GetProperty("parameters"));
        }

        var readParams = tools.Single(t => t.GetProperty("function").GetProperty("name").GetString() == "Read").GetProperty("function").GetProperty("parameters");
        Assert.Equal(["file_path"], readParams.GetProperty("required").EnumerateArray().Select(e => e.GetString()));

        Assert.All(repl.Tools, t => Assert.Equal(
            t.Name switch { "Write" or "Edit" or "Delete" => "write", "Bash" => "exec", _ => "read" },
            t.AdditionalProperties["cn.access"]));

        var bashParams = tools[1].GetProperty("function").GetProperty("parameters");
        Assert.Equal(["command"], bashParams.GetProperty("required").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public async Task TwoSessions_SendIdenticalToolsJson_WithWriteAndEditShapes_AndNoMetadata()
    {
        async Task<(string ToolsJson, CodeNinja.Session.PrefixHashes Hashes)> RunOnce()
        {
            var handler = new CapturingHandler();
            var terminal = new ConsoleTerminal(new StringReader("hi\n/exit\n"), new StringWriter(), new StringWriter());
            var settings = CreateSettings();
            await using var repl = await Repl.CreateAsync(_projectRoot, settings, settings.Profiles!["p"], terminal,
                new ReplOptions { ClientFactory = p => new ChatCompletionsClient(new HttpClient(handler), p), SessionFolder = _sessionFolder });
            await repl.RunAsync();
            using var doc = JsonDocument.Parse(Assert.Single(handler.Bodies));
            return (doc.RootElement.GetProperty("tools").GetRawText(),
                CodeNinja.Session.PrefixHashes.Compute(repl.Tools, "v", "i"));
        }

        var first = await RunOnce();
        var second = await RunOnce();

        Assert.Equal(first.ToolsJson, second.ToolsJson);
        Assert.Equal(first.Hashes.Tools, second.Hashes.Tools);
        Assert.DoesNotContain("cn.", first.ToolsJson);

        using var tools = JsonDocument.Parse(first.ToolsJson);
        var byName = tools.RootElement.EnumerateArray()
            .ToDictionary(t => t.GetProperty("function").GetProperty("name").GetString()!, t => t.GetProperty("function").GetProperty("parameters"));

        var write = byName["Write"];
        Assert.Equal(["content", "file_path"], write.GetProperty("properties").EnumerateObject().Select(p => p.Name));
        Assert.Equal(["file_path", "content"], write.GetProperty("required").EnumerateArray().Select(e => e.GetString()));
        Assert.False(write.GetProperty("additionalProperties").GetBoolean());

        var edit = byName["Edit"];
        Assert.Equal(["file_path", "new_string", "old_string", "replace_all"], edit.GetProperty("properties").EnumerateObject().Select(p => p.Name));
        Assert.Equal(["file_path", "old_string", "new_string"], edit.GetProperty("required").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal("boolean", edit.GetProperty("properties").GetProperty("replace_all").GetProperty("type").GetString());
        Assert.False(edit.GetProperty("properties").GetProperty("replace_all").GetProperty("default").GetBoolean());
        Assert.False(edit.GetProperty("additionalProperties").GetBoolean());

        var bash = byName["Bash"];
        Assert.Equal(["command", "timeout"], bash.GetProperty("properties").EnumerateObject().Select(p => p.Name));
        Assert.Equal(["command"], bash.GetProperty("required").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(0, bash.GetProperty("properties").GetProperty("timeout").GetProperty("exclusiveMinimum").GetInt32());
        Assert.False(bash.GetProperty("additionalProperties").GetBoolean());

        var agentContext = byName["Agent"].GetProperty("properties").GetProperty("context");
        Assert.Equal("string", agentContext.GetProperty("type").GetString());
        Assert.Equal(["fresh", "fork"], agentContext.GetProperty("enum").EnumerateArray().Select(e => e.GetString()));
        Assert.False(string.IsNullOrWhiteSpace(agentContext.GetProperty("description").GetString()));
    }

    [Fact]
    public async Task ToolInvoker_ReceivesConfiguredToolSettings()
    {
        string folder = Path.Combine(Path.GetTempPath(), "cn-repl-" + Guid.NewGuid().ToString("N"));
        try
        {
            var settings = CreateSettings() with { Tools = new ToolSettings(MaxResultChars: 40) };
            var terminal = new ConsoleTerminal(new StringReader(""), new StringWriter(), new StringWriter());
            await using var repl = await Repl.CreateAsync(_projectRoot, settings, settings.Profiles!["p"], terminal,
                new ReplOptions { ClientFactory = p => new ChatCompletionsClient(new HttpClient(), p), SessionFolder = folder });

            string result = repl.ToolInvoker.Truncate(new string('a', 100), "c");

            Assert.StartsWith(new string('a', 40) + "\n[output truncated: showing 40 of 100 characters", result);
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task Client_IsConfiguredFicc_WithChokePoint_IncludingAfterProfileSwitch()
    {
        var terminal = new ConsoleTerminal(new StringReader("/profile q\n/exit\n"), new StringWriter(), new StringWriter());
        var settings = CreateSettings(maxIterations: 7);
        await using var repl = await Repl.CreateAsync(_projectRoot, settings, settings.Profiles!["p"], terminal,
            new ReplOptions { ClientFactory = p => new ChatCompletionsClient(new HttpClient(), p), SessionFolder = _sessionFolder });

        void AssertFicc()
        {
            var ficc = Assert.IsType<FunctionInvokingChatClient>(repl.Client);
            Assert.True(ficc.AllowConcurrentInvocation);
            Assert.Equal(7, ficc.MaximumIterationsPerRequest);
            Assert.NotNull(ficc.FunctionInvoker);
            Assert.Same(repl.ToolInvoker, ficc.FunctionInvoker!.Target);
            Assert.Equal(nameof(CodeNinja.Tools.ToolInvoker.InvokeAsync), ficc.FunctionInvoker.Method.Name);
        }

        AssertFicc();
        await repl.RunAsync();
        Assert.Equal("m2", repl.CurrentProfile.ModelId);
        AssertFicc();
    }

    [Fact]
    public async Task ToolInvoker_ReceivesHookRunner()
    {
        string folder = Path.Combine(Path.GetTempPath(), "cn-repl-hooks-" + Guid.NewGuid().ToString("N"));
        try
        {
            var settings = CreateSettings();
            var terminal = new ConsoleTerminal(new StringReader(""), new StringWriter(), new StringWriter());
            await using var repl = await Repl.CreateAsync(_projectRoot, settings, settings.Profiles!["p"], terminal,
                new ReplOptions { ClientFactory = p => new ChatCompletionsClient(new HttpClient(), p), SessionFolder = folder });

            Assert.NotNull(repl.ToolInvoker.HookRunner);
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }
}
