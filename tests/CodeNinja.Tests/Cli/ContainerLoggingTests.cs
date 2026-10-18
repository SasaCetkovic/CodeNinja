using System.Text.Json;
using CodeNinja.Config;
using CodeNinja.Tests.Config;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// The composition root's logging: an <see cref="ILoggerProvider"/> registered in the container through
/// <see cref="Program.RunAsync"/>'s <c>configureServices</c> receives the session's diagnostics events, named by their
/// kind and with the fields the session log writes, those of a session and those recorded before it exists, while the
/// session log itself is unchanged. Runs through <see cref="ProgramHarness"/>.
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
            "profiles": {
                "mock": {
                    "modelId": "mock-model",
                    "provider": { "endpoint": "https://mock.example.com", "apiKey": "mock-key" }
                }
            }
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
        var recorder = new DiagnosticsLoggerProviderTests.RecordingProvider();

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
    public async Task AContainerProvider_ReceivesAnEarlySettingsWarning_AndTheSessionLogHoldsItsLine()
    {
        File.WriteAllText(Path.Combine(_projectRoot, ".codeninja", "settings.json"), """
        {
            "defaultProfile": "mock",
            "jev": { "enabled": true },
            "profiles": {
                "mock": {
                    "modelId": "mock-model",
                    "provider": { "endpoint": "https://mock.example.com", "apiKey": "mock-key" }
                }
            }
        }
        """);
        var recorder = new DiagnosticsLoggerProviderTests.RecordingProvider();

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
