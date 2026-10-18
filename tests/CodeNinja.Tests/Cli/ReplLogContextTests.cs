using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Session;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// Who closes a REPL's root log context: a context the caller gives (the session action's) stays the caller's, and the
/// first session's log still drains what the caller logged into it before the REPL bound it.
/// </summary>
public sealed class ReplLogContextTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-repl-log-context-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Project => Path.Combine(_root, "project");
    private string Sessions => Path.Combine(_root, "sessions");

    [Fact]
    public async Task AGivenContext_IsBoundButNotDisposed_ByTheRepl()
    {
        Directory.CreateDirectory(Project);
        var settings = new Settings(
            DefaultProfile: "p",
            Profiles: new Dictionary<string, Profile>(StringComparer.OrdinalIgnoreCase)
            {
                ["p"] = new(ModelId: "m", Provider: new ProviderSettings("https://p.example.com", "k"))
            },
            Jev: new JevSettings(ApiKey: ""));
        using var context = new SessionLogContext();
        context.Write("startup-note", new System.Text.Json.Nodes.JsonObject { ["message"] = "before" });

        await using (var repl = await TestRepl.CreateAsync(Project, settings, settings.Profiles!["p"], new OneShotTerminal(new StringWriter(), new StringWriter()),
                         new ReplOptions
                         {
                             LogContext = context,
                             SessionFolder = Sessions,
                             ClientFactory = _ => new NoRequests(),
                             UserHomeOverride = Path.Combine(_root, "home"),
                             XdgConfigHomeOverride = Path.Combine(_root, "config")
                         }))
        {
            Assert.NotNull(context.SessionId);
        }

        Assert.False(context.IsDisposed);
        Assert.Contains("\"kind\":\"startup-note\"", File.ReadAllText(context.FilePath!));
    }

    private sealed class NoRequests : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
