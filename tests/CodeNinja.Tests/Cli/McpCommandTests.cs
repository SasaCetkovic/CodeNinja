using System.Runtime.CompilerServices;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Tests.Mcp;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// <c>codeninja mcp [list]</c>, <c>mcp add</c> and <c>mcp remove</c> through <see cref="Program.Main"/>: the I/O matrix,
/// user-file seeding, exit codes, and that nothing starts a session, an MCP server or a model request. Every run
/// isolates <c>HOME</c> and <c>XDG_CONFIG_HOME</c> to one temporary user root that outlives the run.
/// </summary>
[Collection("SequentialCli")]
public sealed class McpCommandTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-mcp-cmd-").FullName;
    private readonly string? _originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");

    private string Project => Path.Combine(_root, "project");
    private string UserRoot => Path.Combine(_root, "user");
    private string UserPath => Path.Combine(UserRoot, "config", "codeninja", "settings.json");
    private string ProjectPath => Path.Combine(Project, ".codeninja", "settings.json");
    private string LocalPath => Path.Combine(Project, ".codeninja", "settings.local.json");
    private string McpJsonPath => Path.Combine(Project, ".mcp.json");
    private string Marker => Path.Combine(_root, "mcp-started");

    public McpCommandTests()
    {
        Directory.CreateDirectory(Project);
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", Project);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _originalProjectRoot);
        Directory.Delete(_root, recursive: true);
    }

    /// <summary>Runs <c>codeninja &lt;args&gt;</c>; a model request fails the test.</summary>
    private async Task<ProgramHarness.Result> RunAsync(params string[] args) =>
        await ProgramHarness.RunAsync(args, clientFactory: _ => throw new InvalidOperationException("no model client may be created"),
            userRoot: UserRoot, stateHome: Path.Combine(_root, "state"));

    /// <summary><see cref="RunAsync"/> with a startup check that finds none of the programs it checks.</summary>
    private async Task<ProgramHarness.Result> RunWithoutToolsAsync(params string[] args) =>
        await ProgramHarness.RunAsync(args, clientFactory: _ => throw new InvalidOperationException("no model client may be created"),
            userRoot: UserRoot, stateHome: Path.Combine(_root, "state"),
            configureServices: services => services.AddTransient(_ =>
                new EnvironmentChecker(new DefaultProcessRunner(), findExecutable: _ => null)));

    private static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private Settings LoadAsNextStart() => SinkLoggers.UnloggedSettings.Load(Project,
        xdgConfigHomeOverride: Path.Combine(UserRoot, "config"), userHomeOverride: Path.Combine(UserRoot, "home"),
        stderr: TextWriter.Null);

    private static string[] Lines(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>A stdio server whose start leaves <see cref="Marker"/> behind.</summary>
    private string MarkerServerJson() => JsonSerializer.Serialize(new
    {
        type = "stdio", command = McpMarker.Command, args = McpMarker.Args(Marker)
    }, TestJson.Options);

    [Fact]
    public async Task Add_WritesHttpAndStdioServers_ToTheUserProjectOrLocalFile_SeedingTheUserFileFirst()
    {
        var http = await RunAsync("mcp", "add", "btt", "--url", "http://127.0.0.1:64832/mcp");
        var stdio = await RunAsync("mcp", "add", "fs", "--env", "T=${TOK}", "--", "npx", "-y", "@scope/pkg", "/tmp");
        var project = await RunAsync("mcp", "add", "a", "--url", "${BASE}/mcp", "--project");
        var local = await RunAsync("mcp", "add", "b", "--local", "--url", "https://h/mcp");

        Assert.All(new[] { http, stdio, project, local }, result => Assert.Equal((0, ""), (result.ExitCode, result.Stderr)));
        Assert.Contains(UserPath, http.Stdout);
        Assert.Contains(ProjectPath, project.Stdout);
        Assert.Contains(LocalPath, local.Stdout);
        var written = SettingsLoader.LoadAndValidateSettingsFile(UserPath);
        // The seeded defaults are kept around the new servers.
        Assert.NotNull(written.Mcp!.ConnectTimeout);
        Assert.NotNull(written.Context!.WarnPercent);
        var btt = written.Mcp.Servers!["btt"];
        Assert.Equal(("http", "http://127.0.0.1:64832/mcp", (string?)null), (btt.Type, btt.Url, btt.Command));
        var fs = written.Mcp.Servers!["fs"];
        Assert.Equal(("stdio", "npx"), (fs.Type, fs.Command));
        Assert.Equal(["-y", "@scope/pkg", "/tmp"], fs.Args!);
        Assert.Equal(new Dictionary<string, string> { ["T"] = "${TOK}" }, fs.Env);
        Assert.Equal("${BASE}/mcp", SettingsLoader.LoadAndValidateSettingsFile(ProjectPath).Mcp!.Servers!["a"].Url);
        Assert.Equal("https://h/mcp", SettingsLoader.LoadAndValidateSettingsFile(LocalPath).Mcp!.Servers!["b"].Url);
        Assert.Equal(["a", "b", "btt", "fs"], LoadAsNextStart().Mcp!.Servers!.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task AnAddedServer_StartsWithTheNextSession()
    {
        Write(ProjectPath, """{ "defaultProfile": "mock", "providers":{"mock":{"endpoint":"https://mock.example.com","apiKey":"mock-key"}},"profiles":[{"name":"mock","type":"main","provider":"mock","model":"mock-model"}] }""");

        var added = await RunAsync(["mcp", "add", "marker", "--", McpMarker.Command, .. McpMarker.Args(Marker)]);
        Assert.Equal(0, added.ExitCode);
        Assert.False(File.Exists(Marker));

        var session = await ProgramHarness.RunAsync([], ["hi"], _ => new AnsweringClient(), userRoot: UserRoot,
            stateHome: Path.Combine(_root, "state"));

        Assert.Equal(0, session.ExitCode);
        Assert.True(File.Exists(Marker));
    }

    [Fact]
    public async Task Remove_DropsTheServerAndTheEmptyServersObject_AndAnAbsentName_Exits1_NamingEachOtherFile()
    {
        Assert.Equal(0, (await RunAsync("mcp", "add", "btt", "--url", "http://h/mcp")).ExitCode);

        var removed = await RunAsync("mcp", "remove", "BTT");

        Assert.Equal(0, removed.ExitCode);
        var mcp = SettingsLoader.LoadAndValidateSettingsFile(UserPath).Mcp!;
        Assert.Null(mcp.Servers);
        Assert.NotNull(mcp.ConnectTimeout);

        Write(ProjectPath, """{ "mcp": { "servers": { "btt": { "url": "http://h" } } } }""");
        Write(McpJsonPath, """{ "mcpServers": { "BTT": { "command": "x" } } }""");
        string userBefore = File.ReadAllText(UserPath);

        var absent = await RunAsync("mcp", "remove", "btt");

        Assert.Equal(1, absent.ExitCode);
        Assert.Equal(string.Empty, absent.Stdout);
        Assert.Contains(ProjectPath, absent.Stderr);
        Assert.Contains(McpJsonPath, absent.Stderr);
        Assert.Single(Lines(absent.Stderr));
        Assert.Equal(userBefore, File.ReadAllText(UserPath));
    }

    [Fact]
    public async Task List_ShowsOneRowPerEffectiveServer_SortedByName_WithItsSource()
    {
        Write(UserPath, """{ "mcp": { "servers": { "zeta": { "url": "https://user/mcp", "headers": { "Authorization": "Bearer user-secret" } }, "shared": { "url": "http://user" } } } }""");
        Write(ProjectPath, """{ "mcp": { "servers": { "Shared": { "command": "node", "args": ["server.js", "a b", "it's", "$HOME"], "env": { "K": "env-secret" } } } } }""");
        Write(LocalPath, """{ "mcp": { "servers": { "local1": { "type": "http", "url": "http://127.0.0.1:1/mcp" } } } }""");
        Write(McpJsonPath, """{ "mcpServers": { "native": { "command": "python3", "args": ["s.py"] } } }""");

        var result = await RunAsync("mcp", "list");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(
        [
            "local1  http   http://127.0.0.1:1/mcp  (local)",
            "native  stdio  python3 s.py  (.mcp.json)",
            "shared  stdio  node server.js 'a b' 'it'\\''s' '$HOME'  (project)",
            "zeta    http   https://user/mcp  (user)"
        ], Lines(result.Stdout));
        Assert.DoesNotContain("secret", result.Stdout + result.Stderr);
    }

    /// <summary>
    /// Bad arguments, from the parser or the command's own checks, exit 2 with nothing written; a header or env value
    /// (<c>secret</c>), even one the shell split off as a stray word, is never echoed.
    /// </summary>
    public static TheoryData<string[]> BadArguments => new()
    {
        { ["mcp", "add", "a", "--url", "http://x", "--", "cmd"] },
        { ["mcp", "add", "a"] },
        { ["mcp", "add", "a", "--header", "X: secret-value", "--", "cmd"] },
        { ["mcp", "add", "a", "--env", "A=secret-value", "--url", "http://x"] },
        { ["mcp", "add", "a.b", "--url", "http://x"] },
        { ["mcp", "add", "a", "--url", "relative/mcp"] },
        { ["mcp", "add", "a", "--url", "http://x", "--header", "Bearer secret-value"] },
        { ["mcp", "add", "a", "--env", "secret-value", "--", "cmd"] },
        { ["mcp", "add", "a", "--url", "http://x", "--header", "X-A: secret-value", "--header", "x-a: secret-value"] },
        { ["mcp", "add", "a", "--url", "http://x", "--project", "--local"] },
        { ["mcp", "add", "a", "--url", "http://x", "--header", "X-Key:", "tok123secret"] },
        { ["mcp", "add", "a", "--", " "] },
        { ["mcp", "bogus"] },
        { ["mcp", "remove"] },
        { ["mcp", "add", "a", "--url"] }
    };

    [Theory]
    [MemberData(nameof(BadArguments))]
    public async Task BadArguments_Exit2_AndWriteNothing(string[] args)
    {
        var result = await RunAsync(args);

        Assert.Equal(2, result.ExitCode);
        Assert.Equal(string.Empty, result.Stdout);
        Assert.NotEqual(string.Empty, result.Stderr);
        Assert.DoesNotContain("secret", result.Stderr);
        Assert.False(File.Exists(UserPath));
        Assert.False(Directory.Exists(Path.Combine(Project, ".codeninja")));
    }

    [Fact]
    public async Task HeaderAndEnvValues_AreNeverPrinted()
    {
        var http = await RunAsync("mcp", "add", "remote", "--url", "https://h/mcp", "--header", "Authorization: Bearer top-secret");
        var stdio = await RunAsync("mcp", "add", "local", "--env", "TOKEN=top-secret", "--", "server");
        var list = await RunAsync("mcp", "list");
        var again = await RunAsync("mcp", "add", "remote", "--url", "https://h/mcp", "--header", "Authorization: Bearer top-secret");

        Assert.All(new[] { http, stdio, list, again }, result =>
            Assert.DoesNotContain("top-secret", result.Stdout + result.Stderr));
        Assert.Equal("Bearer top-secret",
            SettingsLoader.LoadAndValidateSettingsFile(UserPath).Mcp!.Servers!["remote"].Headers!["Authorization"]);
    }

    [Fact]
    public async Task Subcommands_StartNoSessionServerOrModelRequest_AndNeedNoTools()
    {
        Write(ProjectPath, $$"""{ "mcp": { "servers": { "marker": {{MarkerServerJson()}} } } }""");

        // The startup check finds no git, bash or rg, so a subcommand that ran it would exit 2. (The process PATH is
        // left alone: ExecutablePaths resolves each program once per process, so emptying it could hide git from every
        // later test.)
        Assert.Equal(0, (await RunWithoutToolsAsync("mcp")).ExitCode);
        Assert.Equal(0, (await RunWithoutToolsAsync("mcp", "add", "btt", "--url", "http://127.0.0.1:64832/mcp")).ExitCode);
        Assert.Equal(0, (await RunWithoutToolsAsync("mcp", "remove", "btt")).ExitCode);

        Assert.False(File.Exists(Marker));
        Assert.False(Directory.Exists(Path.Combine(_root, "state", "codeninja", "sessions")));
    }

    /// <summary>Answers every request with <c>ok</c>.</summary>
    private sealed class AnsweringClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("ok")] };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
