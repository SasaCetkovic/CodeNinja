using System.Text.Json;
using System.Text.Json.Nodes;
using CodeNinja.CodeIntel;
using CodeNinja.Hooks;
using CodeNinja.Prompts;
using CodeNinja.Providers;
using CodeNinja.Tests.Providers;
using Microsoft.Extensions.DependencyInjection;

namespace CodeNinja.Tests.Cli;

/// <summary>Compare the serialized requests, including the next request after a gated and a hook-blocked call.</summary>
[Collection("SequentialCli")]
public sealed class PromptPairTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-prompt-pair-").FullName;
    private readonly string? _originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");
    private string Project => Path.Combine(_root, "project");
    private string UserRoot => Path.Combine(_root, "user");
    private string Config => Path.Combine(UserRoot, "config", "codeninja");

    public PromptPairTests()
    {
        Directory.CreateDirectory(Config);
        Directory.CreateDirectory(Project);
        File.WriteAllText(Path.Combine(Project, "AGENTS.md"), "Test project instructions.");
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", Project);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _originalProjectRoot);
        Directory.Delete(_root, true);
    }

    private sealed class DenyHook : IHookProcessExecutor
    {
        public List<string> Calls { get; } = [];

        public Task<HookProcessOutput> ExecuteAsync(string command, string cwd, string stdinPayload, int? timeoutSeconds,
            CancellationToken cancellationToken = default)
        {
            using var json = JsonDocument.Parse(stdinPayload);
            Calls.Add(json.RootElement.GetProperty("tool_name").GetString()!);
            return Task.FromResult(new HookProcessOutput(2, "", "denied by paired hook", false, TimeSpan.Zero));
        }
    }

    private void Configure(string variant, string shell, string preset)
    {
        File.WriteAllText(Path.Combine(Config, "settings.json"), TestJson.Serialize(new
        {
            defaultProfile = "fixture",
            providers = new { mock = new { endpoint = "https://example.invalid/v1", apiKey = "fixture" } },
            profiles = new[] { new { name = "fixture", type = "main", provider = "mock", model = "fixed", effort = "high", promptVariant = variant } },
            harness = new { preset },
            tools = new { shell = shell.ToLowerInvariant() },
            hooks = new { preToolUse = new[] { new { matcher = "Read|Write", hooks = new[] { new { type = "command", command = "deny" } } } } }
        }));
    }

    private static string Stream(string chunk) => $"data: {chunk}\n\ndata: [DONE]\n\n";

    [Theory]
    [InlineData("standard", "Bash", "glm")]
    [InlineData("standard", "PowerShell", "kimi")]
    [InlineData("lean", "Bash", "kimi")]
    [InlineData("lean", "PowerShell", "glm")]
    public async Task SwitchVariant_OnlyVariantBytesChange(string preset, string shell, string baseline)
    {
        var target = Path.Combine(Project, "blocked.txt");
        async Task<string[]> CaptureAsync(string variant)
        {
            Configure(variant, shell, preset);
            var hook = new DenyHook();
            using var wire = ResponsesHandler.Streams(Stream(FakeChatSse.ToolCalls(
                ("Write", new { file_path = target, content = "blocked" }, "write"),
                ("Read", new { file_path = Path.Combine(Project, "AGENTS.md") }, "read"))), Stream(FakeChatSse.Text("done")));
            var result = await ProgramHarness.RunAsync(["--mode", "ask", "-p", "same task"], userRoot: UserRoot,
                clientFactory: profile => new ChatCompletionsClient(new HttpClient(wire), profile, disposeHttpClient: true),
                repoMapFactory: (_, _, _) => Task.FromResult(new RepoMapSnapshot("paired map", [], 0, 0, 0, 0)),
                configureServices: services => services.AddSingleton<IHookProcessExecutor>(hook));

            Assert.True(result.ExitCode == 0, result.Stderr);
            Assert.False(File.Exists(target));
            Assert.Equal(["Read"], hook.Calls);
            Assert.Equal(2, wire.Requests.Count);
            var replay = wire.Requests[1].Json().GetProperty("messages").EnumerateArray()
                .Where(m => m.GetProperty("role").GetString() == "tool").Select(m => m.GetProperty("content").GetString()).ToArray();
            Assert.Collection(replay, blocked => Assert.Contains("not available in ask mode", blocked), denied => Assert.Contains("denied by paired hook", denied));

            return wire.Requests.Select(request =>
            {
                var body = JsonNode.Parse(request.Body)!;
                var names = body["tools"]!.AsArray().Select(tool => tool!["function"]!["name"]!.GetValue<string>()).ToArray();
                Assert.Contains(shell, names);
                if (preset == "lean") Assert.Equal(new[] { "Read", "Grep", "Edit", "Write", shell }.Order(StringComparer.Ordinal), names);
                else Assert.Contains("Agent", names);
                var system = body["messages"]![0]!;
                Assert.Equal("system", system["role"]!.GetValue<string>());
                var text = system["content"]!.GetValue<string>();
                Assert.Contains("Test project instructions.", text);
                Assert.Contains("paired map", text);
                var start = text.IndexOf("\n\nThe project root is `", StringComparison.Ordinal);
                Assert.True(start > 0);
                var actualVariant = text[..start];
                Assert.Contains($"`{shell}`", actualVariant);
                if (variant == "descriptive" || preset == "standard")
                {
                    var original = PromptLibrary.BuiltIn.Resolve(variant).Text.Trim();
                    Assert.Equal(original.Replace("`Bash`", $"`{shell}`", StringComparison.Ordinal), actualVariant);
                }
                else Assert.Contains("Strict tool rules:", actualVariant);
                system["content"] = text[start..];
                return body.ToJsonString(TestJson.Options);
            }).ToArray();
        }

        Assert.Equal(await CaptureAsync(baseline), await CaptureAsync("descriptive"));
    }

    [Fact]
    public async Task Reduced_IncompatibleProjectOverride_FailsWithoutProviderRequest()
    {
        Configure("descriptive", "Bash", "lean");
        var prompts = Directory.CreateDirectory(Path.Combine(Project, ".codeninja", "prompts"));
        File.WriteAllText(Path.Combine(prompts.FullName, "descriptive.md"), "Run `LSP`.");
        using var wire = ResponsesHandler.Streams(Stream(FakeChatSse.Text("unexpected")));
        var result = await ProgramHarness.RunAsync(["-p", "same task"], userRoot: UserRoot,
            clientFactory: profile => new ChatCompletionsClient(new HttpClient(wire), profile, disposeHttpClient: true));
        Assert.Equal(2, result.ExitCode);
        Assert.Contains("unavailable tool 'LSP'", result.Stderr);
        Assert.Empty(wire.Requests);
    }

    [Theory]
    [InlineData("standard")]
    [InlineData("lean")]
    public async Task Restricted_Descriptive_DoesNotAdvertiseShell(string preset)
    {
        Configure("descriptive", "PowerShell", preset);
        using var wire = ResponsesHandler.Streams(Stream(FakeChatSse.Text("done")));
        var result = await ProgramHarness.RunAsync(["--restricted", "--mode", "ask", "-p", "same task"], userRoot: UserRoot,
            clientFactory: profile => new ChatCompletionsClient(new HttpClient(wire), profile, disposeHttpClient: true));
        Assert.True(result.ExitCode == 0, result.Stderr);
        var messages = Assert.Single(wire.Requests).Json().GetProperty("messages").GetRawText();
        Assert.Contains("A reply without tool calls ends the turn.", messages);
        Assert.Contains("Restricted project:", messages);
        Assert.DoesNotContain("Test project instructions.", messages);
        Assert.DoesNotContain("PowerShell", messages);
        Assert.DoesNotContain("Bash", messages);
    }
}
