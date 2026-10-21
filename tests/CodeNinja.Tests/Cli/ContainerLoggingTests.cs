using System.Text.Json;
using CodeNinja.Config;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// The composition root's logging, through <see cref="ProgramHarness"/>: an <see cref="ILoggerProvider"/> registered in the
/// container through <see cref="Program.RunAsync"/>'s <c>configureServices</c> receives the session's diagnostics events,
/// named by their kind and with the fields the session log writes, those of a session and those recorded before it exists,
/// while the session log itself is unchanged. The user settings' <c>logging.file</c> turns the operator log on without
/// changing stdout or stderr; a project's <c>logging</c> section is ignored with a warning; an unknown level is a
/// settings error.
/// </summary>
[Collection("SequentialCli")]
public sealed class ContainerLoggingTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-container-logging-").FullName;
    private readonly string _projectRoot;
    private readonly string _stateHome;
    private readonly string? _originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");

    public ContainerLoggingTests()
    {
        _projectRoot = Path.Combine(_root, "project");
        _stateHome = Path.Combine(_root, "state");
        Directory.CreateDirectory(Path.Combine(_projectRoot, ".codeninja"));
        File.WriteAllText(Path.Combine(_projectRoot, ".codeninja", "settings.json"), """
        {
            "defaultProfile": "mock",
            "providers": {
                "mock": {"endpoint": "https://mock.example.com", "apiKey": "mock-key"}
            },
            "profiles": [
                {"name": "mock", "type": "main", "provider": "mock", "model": "mock-model"}
            ]
        }
        """);

        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _projectRoot);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _originalProjectRoot);
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch
        {
        }
    }

    [Fact]
    public async Task AContainerProvider_ReceivesTheProviderEvent_AndTheSessionLogHoldsItsOneLine()
    {
        var recorder = new RecordingLoggerProvider();

        var result = await ProgramHarness.RunAsync(["-p", "Say hi"], clientFactory: _ => new AnsweringClient("hi"), stateHome: _stateHome,
            configureServices: services => services.AddSingleton<ILoggerProvider>(recorder));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("hi", result.Stdout.Trim());

        var entry = Assert.Single(recorder.Entries, e => e.EventId.Name == "provider");
        var record = Assert.IsAssignableFrom<IDiagnosticFields>(Assert.Single(entry.Pairs, p => p.Key != "{OriginalFormat}").Value);

        var log = Assert.Single(Directory.GetFiles(SessionPaths.GetSessionFolder(_projectRoot, _stateHome), "*.log.jsonl"));
        var line = Assert.Single(File.ReadAllLines(log).Select(l => JsonDocument.Parse(l).RootElement), l => l.GetProperty("kind").GetString() == "provider");
        Assert.Equal(record.ToJsonObject().Select(p => p.Key), line.EnumerateObject().Select(p => p.Name).Skip(3));
    }

    [Fact]
    public async Task UserLoggingSettings_WriteTheToolCallAndProviderEvents_WithTheSession_AndChangeNoOutput()
    {
        File.WriteAllText(Path.Combine(_projectRoot, ".mcp.json"), """{ "mcpServers": { } }""");
        Directory.CreateDirectory(Path.Combine(_projectRoot, ".claude"));
        File.WriteAllText(Path.Combine(_projectRoot, ".claude", "settings.json"), "{ }");
        var plain = await RunOneToolCallAsync("plain", """{ }""");
        var logged = await RunOneToolCallAsync("logged", """{ "logging": { "file": "~/cn.log", "logLevel": { "default": "Debug" } } }""");

        Assert.Equal(0, logged.Result.ExitCode);
        Assert.Equal("The final answer.", logged.Result.Stdout.Trim());
        Assert.Equal(plain.Result.Stdout, logged.Result.Stdout);
        Assert.Equal(plain.Result.Stderr, logged.Result.Stderr);
        Assert.False(File.Exists(Path.Combine(plain.UserRoot, "home", "cn.log")));

        var sessionId = Path.GetFileName(Assert.Single(Directory.GetFiles(logged.Sessions, "*.log.jsonl")))[..^".log.jsonl".Length];
        var lines = File.ReadAllLines(Path.Combine(logged.UserRoot, "home", "cn.log")).Select(l => JsonDocument.Parse(l).RootElement).ToArray();
        var toolCall = Assert.Single(lines, l => l.GetProperty("event").GetString() == "tool-call-finished");
        Assert.Equal("Debug", toolCall.GetProperty("level").GetString());
        Assert.Equal("Glob", toolCall.GetProperty("fields").GetProperty("tool").GetString());
        Assert.Equal("succeeded", toolCall.GetProperty("fields").GetProperty("outcome").GetString());
        Assert.Equal(sessionId, toolCall.GetProperty("session").GetString());
        var providers = lines.Where(l => l.GetProperty("event").GetString() == "provider").ToArray();
        Assert.Equal(2, providers.Length);
        Assert.All(providers, p => Assert.Equal(sessionId, p.GetProperty("session").GetString()));
        Assert.Contains(lines, l => l.GetProperty("event").GetString() == "session-log-bound");
        Assert.Contains(lines, l => l.GetProperty("event").GetString() == "settings-file-loaded" && l.GetProperty("session").ValueKind == JsonValueKind.Null);

        var bound = Assert.Single(lines, l => l.GetProperty("event").GetString() == "session-log-bound");
        Assert.Equal(sessionId, bound.GetProperty("fields").GetProperty("sessionId").GetString());
        Assert.EndsWith(sessionId + ".log.jsonl", bound.GetProperty("fields").GetProperty("file").GetString());
        var loaded = lines.Where(l => l.GetProperty("event").GetString() == "settings-file-loaded")
            .Select(l => l.GetProperty("fields").GetProperty("path").GetString()!).ToArray();
        Assert.Contains(loaded, p => p.EndsWith(Path.Combine(".codeninja", "settings.json"), StringComparison.Ordinal));
        Assert.Contains(loaded, p => p.EndsWith(".mcp.json", StringComparison.Ordinal));
        Assert.Contains(loaded, p => p.EndsWith(Path.Combine(".claude", "settings.json"), StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheOperatorLog_HasTheChildFinishedEvent_InTheChildsSession_AndAGatedCallsOutcome()
    {
        var userRoot = UserRoot("child", """{ "logging": { "file": "~/cn.log", "logLevel": { "default": "Debug" } } }""");
        var stateHome = Path.Combine(userRoot, "state");

        var result = await ProgramHarness.RunAsync(["-p", "Delegate"], clientFactory: _ => new DelegatingClient(Path.Combine(_projectRoot, "x.txt")),
            stateHome: stateHome, userRoot: userRoot);

        Assert.Equal(0, result.ExitCode);
        var parent = Path.GetFileName(Assert.Single(Directory.GetFiles(SessionPaths.GetSessionFolder(_projectRoot, stateHome), "*.log.jsonl"),
            f => !Path.GetFileName(f).Contains(".1.", StringComparison.Ordinal)))[..^".log.jsonl".Length];
        var lines = File.ReadAllLines(Path.Combine(userRoot, "home", "cn.log")).Select(l => JsonDocument.Parse(l).RootElement).ToArray();

        var finished = Assert.Single(lines, l => l.GetProperty("event").GetString() == "child-finished");
        Assert.Equal(parent + ".1", finished.GetProperty("session").GetString());
        Assert.Equal(parent + ".1", finished.GetProperty("fields").GetProperty("childId").GetString());
        Assert.Equal("completed", finished.GetProperty("fields").GetProperty("outcome").GetString());

        var write = Assert.Single(lines, l => l.GetProperty("event").GetString() == "tool-call-finished"
                                              && l.GetProperty("fields").GetProperty("tool").GetString() == "Write");
        Assert.Equal("blockedByGate", write.GetProperty("fields").GetProperty("outcome").GetString());
        Assert.Equal(parent, write.GetProperty("session").GetString());
        Assert.False(File.Exists(Path.Combine(_projectRoot, "x.txt")));
    }

    [Fact]
    public async Task ALogFileThatCannotBeUsed_PrintsOneWarning_AndTheRunGoesOn()
    {
        var name = "cn-relative-" + Guid.NewGuid().ToString("N") + ".log";
        var userRoot = UserRoot("relative", $$"""{ "logging": { "file": "{{name}}" } }""");

        var result = await ProgramHarness.RunAsync(["-p", "Say hi"], clientFactory: _ => new AnsweringClient("hi"), stateHome: _stateHome,
            userRoot: userRoot);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("hi", result.Stdout.Trim());
        Assert.Contains($"warning: logging.file '{name}': not an absolute path or one starting with ~/; not writing a log file", result.Stderr);
        Assert.False(File.Exists(Path.Combine(Environment.CurrentDirectory, name)));
        Assert.False(File.Exists(Path.Combine(_projectRoot, name)));
    }

    [Fact]
    public async Task TheProfileListing_AlsoWritesTheLogFile()
    {
        var userRoot = UserRoot("profiles", """{ "logging": { "file": "~/cn.log", "logLevel": { "default": "Debug" } } }""");

        var result = await ProgramHarness.RunAsync(["profiles", "list"], stateHome: _stateHome, userRoot: userRoot);

        Assert.Equal(0, result.ExitCode);
        var lines = File.ReadAllLines(Path.Combine(userRoot, "home", "cn.log")).Select(l => JsonDocument.Parse(l).RootElement).ToArray();
        Assert.Contains(lines, l => l.GetProperty("event").GetString() == "settings-file-loaded"
                                    && l.GetProperty("fields").GetProperty("path").GetString()!.EndsWith(Path.Combine(".codeninja", "settings.json"), StringComparison.Ordinal));
    }

    [Fact]
    public async Task AProjectLogFile_IsIgnored_WithAWarning_AndASettingsWarningLine()
    {
        var file = Path.Combine(_root, "project.log");
        File.WriteAllText(Path.Combine(_projectRoot, ".codeninja", "settings.json"), $$"""
        {
            "defaultProfile": "mock",
            "logging": { "file": {{JsonSerializer.Serialize(file, TestJson.Options)}} },
            "providers": {
                "mock": {"endpoint": "https://mock.example.com", "apiKey": "mock-key"}
            },
            "profiles": [
                {"name": "mock", "type": "main", "provider": "mock", "model": "mock-model"}
            ]
        }
        """);

        var result = await ProgramHarness.RunAsync(["-p", "Say hi"], clientFactory: _ => new AnsweringClient("hi"), stateHome: _stateHome);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("warning: ignoring 'logging.file' in '", result.Stderr);
        Assert.Contains("only user settings can set the log file", result.Stderr);
        Assert.DoesNotContain(file, result.Stderr);
        Assert.False(File.Exists(file));
        var log = Assert.Single(Directory.GetFiles(SessionPaths.GetSessionFolder(_projectRoot, _stateHome), "*.log.jsonl"));
        var line = Assert.Single(File.ReadAllLines(log).Select(l => JsonDocument.Parse(l).RootElement),
            l => l.GetProperty("kind").GetString() == "settings-warning");
        Assert.Equal("logging.file", line.GetProperty("key").GetString());
        Assert.Equal("user-settings-only", line.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task AProjectLogLevel_IsIgnored_WithAWarning_AndTheUsersOperatorLogIsWritten()
    {
        var projectFile = Path.Combine(_projectRoot, ".codeninja", "settings.json");
        File.WriteAllText(projectFile, """
        {
            "defaultProfile": "mock",
            "logging": { "logLevel": { "default": "None" } },
            "providers": {
                "mock": {"endpoint": "https://mock.example.com", "apiKey": "mock-key"}
            },
            "profiles": [
                {"name": "mock", "type": "main", "provider": "mock", "model": "mock-model"}
            ]
        }
        """);
        var userRoot = UserRoot("project-level", """{ "logging": { "file": "~/cn.log" } }""");
        var stateHome = Path.Combine(userRoot, "state");

        var result = await ProgramHarness.RunAsync(["-p", "Say hi"], clientFactory: _ => new AnsweringClient("hi"), stateHome: stateHome, userRoot: userRoot);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("hi", result.Stdout.Trim());
        Assert.Equal($"warning: ignoring 'logging.logLevel' in '{projectFile}': only user settings can set the operator log",
            Assert.Single(result.Stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries), l => l.StartsWith("warning:", StringComparison.Ordinal)));
        var lines = File.ReadAllLines(Path.Combine(userRoot, "home", "cn.log")).Select(l => JsonDocument.Parse(l).RootElement).ToArray();
        Assert.Contains(lines, l => l.GetProperty("event").GetString() == "provider");
        var log = Assert.Single(Directory.GetFiles(SessionPaths.GetSessionFolder(_projectRoot, stateHome), "*.log.jsonl"));
        var line = Assert.Single(File.ReadAllLines(log).Select(l => JsonDocument.Parse(l).RootElement),
            l => l.GetProperty("kind").GetString() == "settings-warning");
        Assert.Equal("logging.logLevel", line.GetProperty("key").GetString());
        Assert.Equal("user-settings-only", line.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task AnUnknownLevel_IsASettingsError()
    {
        var userRoot = UserRoot("bad-level", """{ "logging": { "logLevel": { "default": "Loud" } } }""");

        var result = await ProgramHarness.RunAsync(["-p", "Say hi"], clientFactory: _ => new AnsweringClient("hi"), stateHome: _stateHome,
            userRoot: userRoot);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("logging.logLevel.default", result.Stderr);
        Assert.Contains("'Information'", result.Stderr);
    }

    /// <summary>A user root whose user settings file holds <paramref name="userSettings"/>.</summary>
    private string UserRoot(string name, string userSettings)
    {
        var userRoot = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.Combine(userRoot, "config", "codeninja"));
        File.WriteAllText(Path.Combine(userRoot, "config", "codeninja", "settings.json"), userSettings);

        return userRoot;
    }

    /// <summary>A one-shot run with one Glob call, its own user settings and its own sessions.</summary>
    private async Task<(ProgramHarness.Result Result, string UserRoot, string Sessions)> RunOneToolCallAsync(string name, string userSettings)
    {
        var userRoot = UserRoot(name, userSettings);
        var stateHome = Path.Combine(userRoot, "state");
        var result = await ProgramHarness.RunAsync(["-p", "Find the files"], clientFactory: _ => new GlobThenAnswerClient(), stateHome: stateHome,
            userRoot: userRoot);

        return (result, userRoot, SessionPaths.GetSessionFolder(_projectRoot, stateHome));
    }

    [Fact]
    public async Task AContainerProvider_ReceivesAnEarlySettingsWarning_AndTheSessionLogHoldsItsLine()
    {
        File.WriteAllText(Path.Combine(_projectRoot, ".codeninja", "settings.json"), """
        {
            "defaultProfile": "mock",
            "jev": { "enabled": true },
            "providers": {
                "mock": {"endpoint": "https://mock.example.com", "apiKey": "mock-key"}
            },
            "profiles": [
                {"name": "mock", "type": "main", "provider": "mock", "model": "mock-model"}
            ]
        }
        """);
        var recorder = new RecordingLoggerProvider();

        var result = await ProgramHarness.RunAsync(["-p", "Say hi"], clientFactory: _ => new AnsweringClient("hi"), stateHome: _stateHome,
            configureServices: services => services.AddSingleton<ILoggerProvider>(recorder));

        Assert.Equal(0, result.ExitCode);
        var entry = Assert.Single(recorder.Entries, e => e.EventId.Name == "settings-warning");
        Assert.Equal("jev.enabled", Assert.Single(entry.Pairs, p => p.Key == "key").Value);

        var log = Assert.Single(Directory.GetFiles(SessionPaths.GetSessionFolder(_projectRoot, _stateHome), "*.log.jsonl"));
        var line = Assert.Single(File.ReadAllLines(log).Select(l => JsonDocument.Parse(l).RootElement),
            l => l.GetProperty("kind").GetString() == "settings-warning");
        Assert.Equal("jev.enabled", line.GetProperty("key").GetString());
    }

    /// <summary>
    /// The parent calls Write (which ask mode refuses) and Agent first, then answers once their results are in; the child,
    /// whose system prompt is the fresh sub-agent's, answers at once.
    /// </summary>
    private sealed class DelegatingClient(string writeTarget) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotImplementedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            var list = messages.ToList();
            if (list.Any(m => m.Text.Contains("fresh sub-agent", StringComparison.Ordinal)))
            {
                yield return new ChatResponseUpdate { Contents = [new TextContent("child done")], Role = ChatRole.Assistant };
                yield break;
            }

            if (!list.Any(m => m.Role == ChatRole.Tool))
            {
                yield return new ChatResponseUpdate
                {
                    Role = ChatRole.Assistant,
                    Contents =
                    [
                        new FunctionCallContent("call_w", "Write", new Dictionary<string, object?> { ["file_path"] = writeTarget, ["content"] = "x" }),
                        new FunctionCallContent("call_a", "Agent", new Dictionary<string, object?> { ["description"] = "delegate", ["prompt"] = "Say done." })
                    ]
                };
                yield break;
            }

            yield return new ChatResponseUpdate { Contents = [new TextContent("The final answer.")], Role = ChatRole.Assistant };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    /// <summary>A Glob call first, then the final answer once the call's result is in.</summary>
    private sealed class GlobThenAnswerClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotImplementedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            if (!messages.Any(m => m.Role == ChatRole.Tool))
            {
                yield return new ChatResponseUpdate
                {
                    Role = ChatRole.Assistant,
                    Contents = [new FunctionCallContent("call_1", "Glob", new Dictionary<string, object?> { ["pattern"] = "*.md" })]
                };
                yield break;
            }

            yield return new ChatResponseUpdate { Contents = [new TextContent("The final answer.")], Role = ChatRole.Assistant };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class AnsweringClient(string text) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotImplementedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate { Contents = [new TextContent(text)], Role = ChatRole.Assistant };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
