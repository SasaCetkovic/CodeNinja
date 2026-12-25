using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Providers;
using CodeNinja.Tests.Providers;

namespace CodeNinja.Tests.Cli;

/// <summary>Drive Main through the terminal and inspect the serialized requests, not just the client factory's profiles.</summary>
[Collection("SequentialCli")]
public sealed class ProgramEffortTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-cli-effort-").FullName;
    private readonly string? _originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");
    private string Project => Path.Combine(_root, "project");
    private string UserRoot => Path.Combine(_root, "user");
    private string ProjectSettings => Path.Combine(Project, ".codeninja", "settings.json");
    private string LocalSettings => Path.Combine(Project, ".codeninja", "settings.local.json");
    private string SessionId => SessionFiles.IdOf(SessionFiles.Single(SessionPaths.GetSessionFolder(Project, Path.Combine(UserRoot, "state"))));

    public ProgramEffortTests()
    {
        Directory.CreateDirectory(Path.Combine(Project, ".codeninja"));
        File.WriteAllText(ProjectSettings, """
            {
              "defaultProfile": "normal",
              "providers": { "test": { "endpoint": "https://test.example/v1", "apiKey": "k" } },
              "profiles": [
                { "name": "normal", "type": "main", "provider": "test", "model": "a", "effort": "high | Low | Turbo" },
                { "name": "fixed", "type": "main", "provider": "test", "model": "b", "effort": "high" },
                { "name": "plain", "type": "main", "provider": "test", "model": "c" },
                { "name": "worker", "type": "sub", "provider": "test", "model": "d", "effort": "high|LOW" }
              ]
            }
            """);
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", Project);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _originalProjectRoot);
        CommandLineTests.DeleteBestEffort(_root);
    }

    private static string Stream(string chunk) => $"data: {chunk}\n\ndata: [DONE]\n\n";
    private static ResponsesHandler Answers(int count) => ResponsesHandler.Streams([.. Enumerable.Repeat(Stream(FakeChatSse.Text("ok")), count)]);

    // Switching profiles disposes the old client. Keep one recording handler across the entire script.
    private Task<ProgramHarness.Result> RunAsync(ResponsesHandler wire, string[] args, params string[] lines) =>
        ProgramHarness.RunAsync(args, lines.Length == 0 ? null : lines,
            profile => new ChatCompletionsClient(new HttpClient(wire, disposeHandler: false), profile, disposeHttpClient: true),
            userRoot: UserRoot);

    private static string[] Efforts(ResponsesHandler wire) =>
        wire.Requests.Select(r => r.Json().GetProperty("reasoning_effort").GetString()!).ToArray();

    [Fact]
    public async Task Effort_ChangesTheNextRequest_KeepsHistory_RejectsAnUnavailableLevel_AndResets()
    {
        using var wire = Answers(4);
        var result = await RunAsync(wire, [], "first", "/effort low", "second", "/effort max", "/effort", "third",
            "/effort default", "fourth");

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Contains("Unsupported effort 'max' for profile 'normal'", result.Stderr);
        Assert.Contains("Current effort: Low", result.Stdout);
        Assert.Contains("Available efforts: high, Low, Turbo", result.Stdout);
        Assert.Equal(["high", "Low", "Low", "high"], Efforts(wire));
        var messages = wire.Requests[1].Json().GetProperty("messages").EnumerateArray().ToArray();
        Assert.EndsWith("first", messages[^3].GetProperty("content").GetString());
        Assert.Equal("ok", messages[^2].GetProperty("content").GetString());
        Assert.EndsWith("second", messages[^1].GetProperty("content").GetString());
    }

    [Fact]
    public async Task OmittedList_OffersMax_ButSendsNoEffortInitiallyOrAfterReset()
    {
        using var wire = Answers(3);
        var result = await RunAsync(wire, ["--profile", "plain"], "/effort", "first", "/effort MAX", "second", "/effort default", "third");

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Contains("Current effort: provider default", result.Stdout);
        Assert.Contains("Available efforts: low, medium, high, xhigh, max", result.Stdout);
        Assert.Collection(wire.Requests,
            r => Assert.False(r.Json().TryGetProperty("reasoning_effort", out _)),
            r => Assert.Equal("max", r.Json().GetProperty("reasoning_effort").GetString()),
            r => Assert.False(r.Json().TryGetProperty("reasoning_effort", out _)));
    }

    [Fact]
    public async Task ProfileSwitch_FallsBackLocally_RestoresThePreference_AndResetClearsItEvenOnTheFallback()
    {
        using var wire = Answers(4);
        var result = await RunAsync(wire, [], "/effort low", "/profile fixed", "one", "/profile plain", "two",
            "/profile normal", "three", "/profile fixed", "/effort default", "/profile normal", "four");

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Contains("Effort 'Low' is unavailable here; using high", result.Stdout);
        Assert.Equal(["b", "c", "a", "a"], wire.Requests.Select(r => r.Json().GetProperty("model").GetString()));
        Assert.Equal(["high", "low", "Low", "high"], Efforts(wire));
    }

    [Fact]
    public async Task TopLevelPreference_IsOverriddenForOneInvocation_AndResumeDoesNotRestoreTheInteractiveOverride()
    {
        File.WriteAllText(LocalSettings, """{ "effort": "low" }""");
        using var wire = Answers(3);
        var first = await RunAsync(wire, ["--effort", "TURBO"], "first", "/effort high", "second");
        Assert.True(first.ExitCode == 0, first.Stderr);
        var resumed = await RunAsync(wire, ["--resume", SessionId, "-p", "third"]);

        Assert.True(resumed.ExitCode == 0, resumed.Stderr);
        Assert.Equal(["Turbo", "high", "Low"], Efforts(wire));
        Assert.Equal("low", SettingsLoader.LoadAndValidateSettingsFile(LocalSettings).Effort);
    }

    [Theory]
    [InlineData("fixed", "b", "high")]
    [InlineData("plain", "c", null)]
    public async Task SlashResume_FallsBackOnTheRecordedProfile_AndKeepsTheLivePreference(string profile, string model, string? fallback)
    {
        using var wire = Answers(3);
        var first = await RunAsync(wire, ["--profile", profile, "-p", "first"]);
        Assert.True(first.ExitCode == 0, first.Stderr);
        var id = SessionId;
        var resumed = await RunAsync(wire, [], "/effort turbo", $"/resume {id}", "second", "/profile normal", "third");

        Assert.True(resumed.ExitCode == 0, resumed.Stderr);
        Assert.Contains($"Resumed session {id}", resumed.Stdout);
        Assert.Contains($"Effort 'Turbo' is unavailable here; using {fallback ?? "the provider default"}.", resumed.Stdout);
        var request = wire.Requests[1].Json();
        Assert.Equal(model, request.GetProperty("model").GetString());
        Assert.Equal(fallback is not null, request.TryGetProperty("reasoning_effort", out var effort));
        if (fallback is not null) Assert.Equal(fallback, effort.GetString());
        Assert.Equal("Turbo", wire.Requests[2].Json().GetProperty("reasoning_effort").GetString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StartupResume_RejectsAnEffortSupportedOnlyByTheDefaultProfile_NotTheRecordedOne(bool interactive)
    {
        using var wire = Answers(1);
        var first = await RunAsync(wire, ["--profile", "fixed", "-p", "first"]);
        Assert.True(first.ExitCode == 0, first.Stderr);
        var resumed = interactive
            ? await RunAsync(wire, ["--resume", SessionId, "--effort", "low"], "/exit")
            : await RunAsync(wire, ["--resume", SessionId, "--effort", "low", "-p", "second"]);

        Assert.Equal(2, resumed.ExitCode);
        Assert.Contains("Unsupported effort 'low' for profile 'fixed'", resumed.Stderr);
        Assert.Single(wire.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnsupportedStartupPreference_FromSettingsOrFlag_ExitsBeforeAnyRequest(bool flag)
    {
        if (!flag) File.WriteAllText(LocalSettings, """{ "effort": "max" }""");
        using var wire = Answers(0);
        var result = await RunAsync(wire, flag ? ["--effort", "max", "-p", "go"] : ["-p", "go"]);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("Unsupported effort 'max' for profile 'normal'", result.Stderr);
        Assert.Contains("Available efforts: high, Low, Turbo", result.Stderr);
        Assert.Empty(wire.Requests);
    }

    [Theory]
    [InlineData(" ")]
    [InlineData("high|low")]
    public async Task EffortFlag_RequiresOneNonblankLevel(string value)
    {
        using var wire = Answers(0);
        var result = await RunAsync(wire, ["--effort", value, "-p", "go"]);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("--effort requires one", result.Stderr);
        Assert.Empty(wire.Requests);
    }

    [Fact]
    public async Task ConfigEffort_SetAndUnsetApplyOnlyAtTheNextStart()
    {
        using var wire = Answers(3);
        var set = await RunAsync(wire, [], "/config effort low", "first");
        Assert.True(set.ExitCode == 0, set.Stderr);
        Assert.Contains("Applies from the next start", set.Stdout);
        var unset = await RunAsync(wire, [], "/config effort --unset", "second");
        Assert.True(unset.ExitCode == 0, unset.Stderr);
        Assert.Contains("Removed effort", unset.Stdout);
        var next = await RunAsync(wire, ["-p", "third"]);

        Assert.True(next.ExitCode == 0, next.Stderr);
        Assert.Equal(["high", "Low", "high"], Efforts(wire));
    }

    [Theory]
    [InlineData("Low", "LOW")]
    [InlineData("Turbo", "high")]
    public async Task AgentRequest_MatchesTheLivePreferenceAgainstTheChildList_OrUsesItsFirstOption(string selected, string child)
    {
        using var wire = ResponsesHandler.Streams(
            Stream(FakeChatSse.ToolCall("Agent", new { description = "delegate", prompt = "work", model = "worker" })),
            Stream(FakeChatSse.Text("child answer")), Stream(FakeChatSse.Text("parent answer")));
        var result = await RunAsync(wire, [], $"/effort {selected}", "go");

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Equal(["a", "d", "a"], wire.Requests.Select(r => r.Json().GetProperty("model").GetString()));
        Assert.Equal([selected, child, selected], Efforts(wire));
    }

    private void ConfigureProtocol(string protocol, string extras = "{}")
    {
        File.WriteAllText(ProjectSettings, $$"""
            { "defaultProfile": "p",
              "providers": { "test": { "endpoint": "https://test.example/v1", "apiKey": "k", "protocol": "{{protocol}}" } },
              "profiles": [ { "name": "p", "type": "main", "provider": "test", "model": "m", "effort": "high|max", "extras": {{extras}} } ] }
            """);
    }

    [Theory]
    [InlineData("responses", "reasoning")]
    [InlineData("anthropic", "output_config")]
    public async Task LiveEffort_ChangesNestedEffort_AndKeepsTheResponsesCacheKey(string protocol, string field)
    {
        ConfigureProtocol(protocol);
        var answer = protocol == "responses" ? ResponsesFixtures.Read("answer") : AnthropicFixtures.Read("answer");
        using var wire = ResponsesHandler.Streams(answer, answer);
        var result = await ProgramHarness.RunAsync(["--effort", "MAX"], ["first", "/effort high", "second"],
            profile => Repl.CreateDefaultClient(profile, new HashSet<string>(), wire), userRoot: UserRoot);

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Equal(["max", "high"], wire.Requests.Select(r => r.Json().GetProperty(field).GetProperty("effort").GetString()));
        if (protocol == "responses")
        {
            var sessionId = wire.Requests[0].Headers["session-id"];
            Assert.Equal(sessionId, wire.Requests[1].Headers["session-id"]);
            Assert.Equal([sessionId, sessionId], wire.Requests.Select(r => r.Json().GetProperty("prompt_cache_key").GetString()));
        }
    }

    [Theory]
    [InlineData("chat-completions", "reasoning_effort")]
    [InlineData("responses", "reasoning")]
    [InlineData("anthropic", "output_config")]
    public async Task LiveEffort_WarnsWhenAnExtraReplacesTheSelectedLevel(string protocol, string field)
    {
        var extra = protocol == "chat-completions" ? "\"low\"" : """{"effort":"low"}""";
        ConfigureProtocol(protocol, $$"""{ "{{field}}": {{extra}} }""");
        using var wire = ResponsesHandler.Streams(protocol switch
        {
            "responses" => ResponsesFixtures.Read("answer"),
            "anthropic" => AnthropicFixtures.Read("answer"),
            _ => Stream(FakeChatSse.Text("ok"))
        });
        var result = await ProgramHarness.RunAsync([], ["/effort max", "go"],
            profile => Repl.CreateDefaultClient(profile, new HashSet<string>(), wire), userRoot: UserRoot);

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Contains($"warning: extras.{field} overrides", result.Stderr);
        var value = Assert.Single(wire.Requests).Json().GetProperty(field);
        Assert.Equal("low", (protocol == "chat-completions" ? value : value.GetProperty("effort")).GetString());
    }
}
