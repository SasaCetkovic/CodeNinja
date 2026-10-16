using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Providers;

namespace CodeNinja.Tests.Cli;

/// <summary>The tools JSON a session sends: stable across sessions, canonically ordered, free of CodeNinja metadata.</summary>
public sealed class ReplToolPipelineTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-tool-pipeline-").FullName;
    private string Project => Path.Combine(_root, "project");

    public void Dispose() => Directory.Delete(_root, recursive: true);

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

    private static Settings CreateSettings() => new(
        DefaultProfile: "p",
        Profiles: new Dictionary<string, Profile>(StringComparer.OrdinalIgnoreCase)
        {
            ["p"] = new Profile(ModelId: "m", Provider: new ProviderSettings("https://p.example.com", "k"), PromptVariant: "glm")
        },
        Tools: new ToolSettings(MaxIterations: 7),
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
    public async Task TwoFreshSessions_SendByteIdenticalRecursivelyKeySortedToolsJson_WithNoMetadata()
    {
        Directory.CreateDirectory(Project);
        async Task<(string ToolsJson, string ToolsHash)> RunOnce(string sessions)
        {
            var handler = new CapturingHandler();
            var terminal = new ConsoleTerminal(new StringReader("hi\n/exit\n"), new StringWriter(), new StringWriter());
            var settings = CreateSettings();
            await using (var repl = await TestRepl.CreateAsync(Project, settings, settings.Profiles!["p"], terminal,
                new ReplOptions { ClientFactory = p => new ChatCompletionsClient(new HttpClient(handler), p), SessionFolder = sessions }))
                await repl.RunAsync();
            using var doc = JsonDocument.Parse(Assert.Single(handler.Bodies));
            var header = SessionFiles.Lines(SessionFiles.Single(sessions))[0];
            return (doc.RootElement.GetProperty("tools").GetRawText(), header.GetProperty("prefix").GetProperty("tools").GetString()!);
        }

        var first = await RunOnce(Path.Combine(_root, "sessions-1"));
        var second = await RunOnce(Path.Combine(_root, "sessions-2"));

        // Byte-identical requests, so both sessions also record the same tools hash.
        Assert.Equal(first.ToolsJson, second.ToolsJson);
        Assert.Equal(first.ToolsHash, second.ToolsHash);
        Assert.DoesNotContain("cn.", first.ToolsJson);

        // Sorted by name, and every schema's keys are sorted at every level.
        using var tools = JsonDocument.Parse(first.ToolsJson);
        var names = tools.RootElement.EnumerateArray().Select(t => t.GetProperty("function").GetProperty("name").GetString()!).ToList();
        Assert.Contains("Read", names);
        Assert.Equal(names.Order(StringComparer.Ordinal), names);
        foreach (var tool in tools.RootElement.EnumerateArray())
            AssertKeysSorted(tool.GetProperty("function").GetProperty("parameters"));
    }
}
