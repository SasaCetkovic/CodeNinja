using System.Runtime.CompilerServices;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Providers.ChatGpt;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// The REPL falls back to the process's services when <see cref="ReplOptions"/> leaves them unset: the injected
/// <see cref="IChatClientFactory"/> gets the REPL's ChatGPT sign-in for a chatgpt-auth profile only, and the injected
/// <see cref="IExecutableResolver"/> decides which runner types are offered. Each test builds its own provider over
/// <see cref="CodeNinjaServices.AddCodeNinja"/> with its overrides.
/// </summary>
public sealed class ReplServicesTests : IDisposable
{
    private const string ChatGpt = "chatgpt/gpt-6.3-astra";

    private readonly string _root = Directory.CreateTempSubdirectory("cn-repl-services-").FullName;
    private ServiceProvider? _provider;

    public ReplServicesTests() => Directory.CreateDirectory(Project);

    public void Dispose()
    {
        _provider?.Dispose();
        Directory.Delete(_root, true);
    }

    private string Project => Path.Combine(_root, "project");

    private static Settings Settings() => new(
        DefaultProfile: "plain",
        Profiles: [
            new("plain", Model: "plain-model", Endpoint: "https://example.com/v1", ApiKey: "key", PromptVariant: "glm"),
            TestProfiles.Shipped(ChatGpt)
        ],
        Jev: new JevSettings(ApiKey: ""));

    private ChatGptSignIn SignIn() => new(new ChatGptCredentialStore(Path.Combine(_root, "state", "auth.json")),
        Path.Combine(_root, "codex"), new ChatGptOAuth(new HttpClient()));

    private async Task<Repl> CreateAsync(Action<IServiceCollection> overrides, string profile, Settings? settings = null, ChatGptSignIn? signIn = null)
    {
        // No test finds a real claude or agy on PATH; a test that needs a runner registers its own resolver.
        var services = new ServiceCollection().AddCodeNinja().AddTransient<IExecutableResolver, FindsNothing>();
        overrides(services);
        _provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        settings ??= Settings();
        return await _provider.GetRequiredService<ReplFactory>().CreateAsync(Project, settings, settings.ProfileNamed(profile),
            new OneShotTerminal(new StringWriter(), new StringWriter()),
            new ReplOptions
            {
                ProfileName = profile, ChatGptSignIn = signIn, SessionFolder = Path.Combine(_root, "sessions"),
                UserHomeOverride = Path.Combine(_root, "home"), XdgConfigHomeOverride = Path.Combine(_root, "config"),
                RepoMap = CodeNinja.CodeIntel.RepoMapSnapshot.Empty
            });
    }

    [Theory]
    [InlineData(ChatGpt, true)]
    [InlineData("plain", false)]
    public async Task TheInjectedClientFactory_GetsTheReplsSignIn_ForAChatGptProfileOnly(string profile, bool signs)
    {
        var factory = new RecordingClients();
        var signIn = SignIn();

        await using (await CreateAsync(services => services.AddSingleton<IChatClientFactory>(factory), profile, signIn: signIn))
        {
            var (created, passed) = Assert.Single(factory.Calls);
            Assert.Equal(Settings().ProfileNamed(profile).Model, created.Model);
            if (signs) Assert.Same(signIn, passed);
            else Assert.Null(passed);
        }
    }

    /// <summary>
    /// The injected resolver decides which harness profiles the <c>Agent</c> tool lists: the one whose CLI it finds, not
    /// the other.
    /// </summary>
    [Fact]
    public async Task TheInjectedResolver_DecidesWhichHarnessProfilesTheAgentToolLists()
    {
        var factory = new RecordingClients();
        await using var repl = await CreateAsync(services =>
        {
            services.AddSingleton<IChatClientFactory>(factory);
            services.AddTransient<IExecutableResolver, FindsClaude>();
        }, "plain", Settings() with { Profiles = [.. Settings().Profiles!, TestProfiles.Shipped("claude"), TestProfiles.Shipped("agy")] });

        Assert.Equal(0, await repl.RunOneShotAsync("hi"));

        var agent = Assert.Single(factory.Tools!, t => t.Name == "Agent");
        Assert.Contains("- \"claude\": type sub; provider claude;", agent.Description, StringComparison.Ordinal);
        Assert.DoesNotContain("- \"agy\":", agent.Description, StringComparison.Ordinal);
    }

    [Fact]
    public void CreateDefaultClient_RequiresASignIn_ForAChatGptProfile()
    {
        var profile = Settings().ProfileNamed(ChatGpt);

        var failure = Assert.Throws<ArgumentNullException>(() =>
            Repl.CreateDefaultClient(profile, new HashSet<string>(StringComparer.Ordinal)));

        Assert.Equal("chatGptSignIn", failure.ParamName);
    }

    /// <summary>Records each client request and the tools of the last request; answers every request with <c>ok</c>.</summary>
    private sealed class RecordingClients : IChatClientFactory
    {
        public List<(Profile Profile, ChatGptSignIn? SignIn)> Calls { get; } = [];

        public IList<AITool>? Tools { get; private set; }

        public IChatClient Create(Profile profile, ISet<string> sessionCallIds, ChatGptSignIn? chatGptSignIn)
        {
            Calls.Add((profile, chatGptSignIn));
            return new AnsweringClient(this);
        }

        private sealed class AnsweringClient(RecordingClients owner) : IChatClient
        {
            public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
                CancellationToken cancellationToken = default) => throw new NotSupportedException();

            public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
                ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
            {
                owner.Tools = options?.Tools;
                await Task.Yield();
                yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("ok")] };
            }

            public object? GetService(Type serviceType, object? serviceKey = null) => null;

            public void Dispose()
            {
            }
        }
    }

    private sealed class FindsNothing : IExecutableResolver
    {
        public string? Resolve(string name) => null;
    }

    private sealed class FindsClaude : IExecutableResolver
    {
        public string? Resolve(string name) => name == "claude" ? "/fake/bin/claude" : null;
    }
}
