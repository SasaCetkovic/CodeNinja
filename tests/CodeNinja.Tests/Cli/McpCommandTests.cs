using System.Runtime.CompilerServices;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using Microsoft.Extensions.AI;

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

    private static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private Settings LoadAsNextStart() => SettingsLoader.Load(Project,
        xdgConfigHomeOverride: Path.Combine(UserRoot, "config"), userHomeOverride: Path.Combine(UserRoot, "home"),
        stderr: TextWriter.Null);

    private static string[] Lines(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>A stdio server whose start leaves <see cref="Marker"/> behind.</summary>
    private string MarkerServerJson() => JsonSerializer.Serialize(new
    {
        type = "stdio", command = "/bin/sh", args = new[] { "-c", $"touch '{Marker}'" }
    });

    [Fact]
    public async Task AddHttp_SeedsTheMissingUserFileFirst_ThenAddsTheServer()
    {
        var result = await RunAsync("mcp", "add", "btt", "--url", "http://127.0.0.1:64832/mcp");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal($"Added MCP server btt to {UserPath}. Applies from the next start.\n", result.Stdout);
        Assert.Equal(string.Empty, result.Stderr);
        var written = SettingsLoader.LoadAndValidateSettingsFile(UserPath);
        // The seeded defaults are kept around the new server.
        Assert.Equal(McpSettings.DefaultConnectTimeout, written.Mcp!.ConnectTimeout);
        Assert.Equal(ContextSettings.DefaultWarnPercent, written.Context!.WarnPercent);
        var server = Assert.Single(written.Mcp.Servers!);
        Assert.Equal(("btt", "http", "http://127.0.0.1:64832/mcp", (string?)null),
            (server.Key, server.Value.Type, server.Value.Url, server.Value.Command));
        Assert.Contains("btt", LoadAsNextStart().Mcp!.Servers!.Keys);
    }

    [Fact]
    public async Task AnAddedServer_StartsWithTheNextSession()
    {
        Write(ProjectPath, """{ "defaultProfile": "mock", "profiles": { "mock": { "modelId": "mock-model", "provider": { "endpoint": "https://mock.example.com", "apiKey": "mock-key" } } } }""");

        var added = await RunAsync("mcp", "add", "marker", "--", "/bin/sh", "-c", $"touch '{Marker}'");
        Assert.Equal(0, added.ExitCode);
        Assert.False(File.Exists(Marker));

        var session = await ProgramHarness.RunAsync([], ["hi"], _ => new AnsweringClient(), userRoot: UserRoot,
            stateHome: Path.Combine(_root, "state"));

        Assert.Equal(0, session.ExitCode);
        Assert.DoesNotContain("Error in settings file", session.Stderr);
        Assert.True(File.Exists(Marker));
    }

    [Fact]
    public async Task AddStdio_WritesCommandArgsAndEnv_AfterTheDoubleDash()
    {
        var result = await RunAsync("mcp", "add", "fs", "--env", "T=${TOK}", "--", "npx", "-y", "@scope/pkg", "/tmp");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal($"Added MCP server fs to {UserPath}. Applies from the next start.\n", result.Stdout);
        var server = SettingsLoader.LoadAndValidateSettingsFile(UserPath).Mcp!.Servers!["fs"];
        Assert.Equal(("stdio", "npx"), (server.Type, server.Command));
        Assert.Equal(["-y", "@scope/pkg", "/tmp"], server.Args!);
        Assert.Equal(new Dictionary<string, string> { ["T"] = "${TOK}" }, server.Env);
        Assert.Contains("\"fs\": {\n        \"type\": \"stdio\",\n        \"command\": \"npx\",", File.ReadAllText(UserPath));
    }

    [Fact]
    public async Task AddWithProjectOrLocal_WritesThatFile_AndAUrlWithAVariableIsKept()
    {
        Assert.Equal(0, (await RunAsync("mcp", "add", "a", "--url", "${BASE}/mcp", "--project")).ExitCode);
        Assert.Equal(0, (await RunAsync("mcp", "add", "b", "--local", "--url", "https://h/mcp")).ExitCode);

        Assert.Equal("${BASE}/mcp", SettingsLoader.LoadAndValidateSettingsFile(ProjectPath).Mcp!.Servers!["a"].Url);
        Assert.Equal("https://h/mcp", SettingsLoader.LoadAndValidateSettingsFile(LocalPath).Mcp!.Servers!["b"].Url);
    }

    [Fact]
    public async Task Remove_DropsTheServerAndTheEmptyServersObject()
    {
        Assert.Equal(0, (await RunAsync("mcp", "add", "btt", "--url", "http://h/mcp")).ExitCode);

        var result = await RunAsync("mcp", "remove", "BTT");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal($"Removed MCP server BTT from {UserPath}. Applies from the next start.\n", result.Stdout);
        var mcp = SettingsLoader.LoadAndValidateSettingsFile(UserPath).Mcp!;
        Assert.Null(mcp.Servers);
        Assert.Equal(McpSettings.DefaultConnectTimeout, mcp.ConnectTimeout);
    }

    [Fact]
    public async Task Remove_NotInTheTarget_Exits1_NamingEachOtherFileThatDefinesIt()
    {
        Write(ProjectPath, """{ "mcp": { "servers": { "btt": { "url": "http://h" } } } }""");
        Write(McpJsonPath, """{ "mcpServers": { "BTT": { "command": "x" } } }""");

        var result = await RunAsync("mcp", "remove", "btt");

        Assert.Equal(1, result.ExitCode);
        Assert.Equal(string.Empty, result.Stdout);
        Assert.Equal($"cannot remove btt: not defined in {UserPath}; defined in {ProjectPath}; defined in {McpJsonPath}\n",
            result.Stderr);
    }

    [Fact]
    public async Task List_WithoutServers_SaysSo_AndBareMcpIsList()
    {
        var bare = await RunAsync("mcp");
        var list = await RunAsync("mcp", "list");

        Assert.Equal((0, "No MCP servers configured.\n"), (bare.ExitCode, bare.Stdout));
        Assert.Equal((0, "No MCP servers configured.\n"), (list.ExitCode, list.Stdout));
        // Like profiles list, the run seeds the user file.
        Assert.True(File.Exists(UserPath));
    }

    [Fact]
    public async Task List_ShowsOneRowPerEffectiveServer_SortedByName_WithItsSource()
    {
        Write(UserPath, """{ "mcp": { "servers": { "zeta": { "url": "https://user/mcp", "headers": { "Authorization": "Bearer user-secret" } }, "shared": { "url": "http://user" } } } }""");
        Write(ProjectPath, """{ "mcp": { "servers": { "Shared": { "command": "node", "args": ["server.js", "a b", "it's"], "env": { "K": "env-secret" } } } } }""");
        Write(LocalPath, """{ "mcp": { "servers": { "local1": { "type": "http", "url": "http://127.0.0.1:1/mcp" } } } }""");
        Write(McpJsonPath, """{ "mcpServers": { "native": { "command": "python3", "args": ["s.py"] } } }""");

        var result = await RunAsync("mcp", "list");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(
        [
            "local1  http   http://127.0.0.1:1/mcp  (local)",
            "native  stdio  python3 s.py  (.mcp.json)",
            "shared  stdio  node server.js 'a b' 'it'\\''s'  (project)",
            "zeta    http   https://user/mcp  (user)"
        ], Lines(result.Stdout));
        Assert.DoesNotContain("secret", result.Stdout + result.Stderr);
    }

    [Fact]
    public async Task List_AnInvalidFile_Exits1_WithTheLoaderMessage()
    {
        Write(LocalPath, """{ "mcp": { "servers": { "a": { "bogus": 1 } } } }""");

        var result = await RunAsync("mcp");

        Assert.Equal(1, result.ExitCode);
        Assert.Equal(string.Empty, result.Stdout);
        Assert.StartsWith($"Error in settings file '{LocalPath}'", result.Stderr);
        Assert.Single(Lines(result.Stderr));
    }

    [Fact]
    public async Task ANameMcpJsonSkips_AddNotesTheSkip_AndListWarnsWithoutARow()
    {
        Write(McpJsonPath, """{ "mcpServers": { "sk": { "command": "x", "otherTool": true } } }""");

        var add = await RunAsync("mcp", "add", "sk", "--url", "http://s/mcp");
        var list = await RunAsync("mcp", "list");

        Assert.Equal(0, add.ExitCode);
        Assert.Equal($"note: {McpJsonPath} skips its own sk for an unknown key, so no sk is configured.\n", add.Stderr);
        Assert.Equal((0, "No MCP servers configured.\n"), (list.ExitCode, list.Stdout));
        Assert.Equal($"warning: MCP server 'sk' in '{McpJsonPath}' has unknown key 'otherTool'; continuing without it\n",
            list.Stderr);
    }

    [Fact]
    public async Task Remove_WhileAnotherFileStillDefinesTheName_NotesThatFile()
    {
        Assert.Equal(0, (await RunAsync("mcp", "add", "both", "--url", "http://u/mcp")).ExitCode);
        Assert.Equal(0, (await RunAsync("mcp", "add", "both", "--url", "http://p/mcp", "--project")).ExitCode);

        var result = await RunAsync("mcp", "remove", "both", "--project");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal($"Removed MCP server both from {ProjectPath}. Applies from the next start.\n", result.Stdout);
        Assert.Equal($"note: {UserPath} also defines both, and its definition applies.\n", result.Stderr);
    }

    [Fact]
    public async Task AStrayWordBeforeTheDoubleDash_IsNotEchoed()
    {
        // An unquoted header value: the shell splits "X-Key: tok123secret" into two words.
        var result = await RunAsync("mcp", "add", "a", "--url", "http://x", "--header", "X-Key:", "tok123secret");

        Assert.Equal(2, result.ExitCode);
        Assert.Equal("unexpected argument before --; put the command and its arguments after --\n", result.Stderr);
        Assert.DoesNotContain("tok123secret", result.Stdout + result.Stderr);
    }

    [Fact]
    public async Task ListAndRemove_LabelControlAndFormatCharacters()
    {
        // File text: \u001b, \u0007 and \u202e are JSON escapes for ESC, BEL and RLO.
        Write(ProjectPath, """
            {
              "mcp": {
                "servers": {
                  "x\u001b]0;t\u0007": { "command": "c\u001b", "args": ["a\u202eb"] },
                  "h\u202e": { "url": "http://e.test/\u0007v1" }
                }
              }
            }
            """);

        var list = await RunAsync("mcp", "list");
        var remove = await RunAsync("mcp", "remove", "r\u001bx\u202e", "--project");

        Assert.Equal(0, list.ExitCode);
        Assert.Equal(["h_       http   http://e.test/_v1  (project)", "x_]0;t_  stdio  c_ a_b  (project)"],
            Lines(list.Stdout));
        Assert.Equal(1, remove.ExitCode);
        Assert.Equal($"cannot remove r_x_: not defined in {ProjectPath}\n", remove.Stderr);
        foreach (string line in Lines(list.Stdout + list.Stderr + remove.Stdout + remove.Stderr))
        {
            CodeNinja.Tests.Config.McpSettingsTests.AssertSafeLabelText(line);
        }
    }

    [Fact]
    public async Task Add_ANameTheTargetHasInAnotherCase_Exits1_AndChangesNothing()
    {
        const string original = """{ "mcp": { "servers": { "BTT": { "url": "http://old" } } } }""";
        Write(UserPath, original);

        var result = await RunAsync("mcp", "add", "btt", "--url", "http://new");

        Assert.Equal(1, result.ExitCode);
        Assert.Equal($"cannot add btt: already defined in {UserPath}; remove it first\n", result.Stderr);
        Assert.Equal(original, File.ReadAllText(UserPath));
    }

    [Fact]
    public async Task AddOrRemove_ShadowedByAHigherLayerOrMcpJson_SavesAndNotes()
    {
        Write(LocalPath, """{ "mcp": { "servers": { "btt": { "url": "http://local" } } } }""");
        Write(McpJsonPath, """{ "mcpServers": { "fs": { "command": "x" } } }""");

        var add = await RunAsync("mcp", "add", "btt", "--url", "http://user", "--project");
        var addNative = await RunAsync("mcp", "add", "fs", "--", "y");
        var remove = await RunAsync("mcp", "remove", "btt", "--project");

        Assert.Equal((0, $"note: {LocalPath} also defines btt, and its definition applies.\n"), (add.ExitCode, add.Stderr));
        Assert.Equal((0, $"note: {McpJsonPath} also defines fs, and its definition applies.\n"),
            (addNative.ExitCode, addNative.Stderr));
        Assert.Equal((0, $"note: {LocalPath} also defines btt, and its definition applies.\n"), (remove.ExitCode, remove.Stderr));
        Assert.Contains("fs", SettingsLoader.LoadAndValidateSettingsFile(UserPath).Mcp!.Servers!.Keys);
    }

    public static TheoryData<string[], string> BadArguments => new()
    {
        { ["mcp", "add", "a", "--url", "http://x", "--", "cmd"], "give --url or a command after --, not both" },
        { ["mcp", "add", "a"], "give --url <url> for an HTTP server, or -- <command> [<arg>...] for a stdio server" },
        { ["mcp", "add", "a", "--"], "give --url <url> for an HTTP server, or -- <command> [<arg>...] for a stdio server" },
        { ["mcp", "add", "a", "--header", "X: 1", "--", "cmd"], "--header needs --url" },
        { ["mcp", "add", "a", "--env", "A=1", "--url", "http://x"], "--env needs a command after --" },
        { ["mcp", "add", "a.b", "--url", "http://x"], "invalid server name 'a.b': use letters, digits, '_' and '-'" },
        // A line ending is replaced with a space in the message.
        { ["mcp", "add", "nl\n", "--url", "http://x"], "invalid server name 'nl ': use letters, digits, '_' and '-'" },
        { ["mcp", "add", "", "--url", "http://x"], "invalid server name '': use letters, digits, '_' and '-'" },
        { ["mcp", "add", "a", "--url", "relative/mcp"], "invalid URL 'relative/mcp': use an absolute http or https URL" },
        { ["mcp", "add", "a", "--url", "ftp://h/mcp"], "invalid URL 'ftp://h/mcp': use an absolute http or https URL" },
        { ["mcp", "add", "a", "--url", "http://x", "--header", "Bearer secret-value"], "invalid --header: use \"<Name>: <value>\"" },
        { ["mcp", "add", "a", "--url", "http://x", "--header", ": secret-value"], "invalid --header: use \"<Name>: <value>\"" },
        { ["mcp", "add", "a", "--env", "secret-value", "--", "cmd"], "invalid --env: use <NAME>=<value>" },
        { ["mcp", "add", "a", "--url", "http://x", "--header", "X-A: secret-value", "--header", "x-a: secret-value"], "repeated header 'x-a'" },
        { ["mcp", "add", "a", "--env", "A=secret-value", "--env", "A=secret-value", "--", "cmd"], "repeated --env name 'A'" },
        { ["mcp", "add", "a", "--url", "http://x", "--project", "--local"], "use --project or --local, not both" },
        { ["mcp", "remove", "a", "--project", "--local"], "use --project or --local, not both" },
        { ["mcp", "add", "a", "stray", "--", "cmd"], "unexpected argument before --; put the command and its arguments after --" },
        { ["mcp", "add", "a", "--bogus", "--", "cmd"], "unexpected argument before --; put the command and its arguments after --" },
        { ["mcp", "add", "--", "npx", "-y", "pkg"], "give the server name before --" },
        { ["mcp", "add", "a", "--", " "], "the command after -- is blank" }
    };

    [Theory]
    [MemberData(nameof(BadArguments))]
    public async Task BadArguments_Exit2_WithOneLineNamingTheProblem_AndWriteNothing(string[] args, string problem)
    {
        var result = await RunAsync(args);

        Assert.Equal(2, result.ExitCode);
        Assert.Equal(string.Empty, result.Stdout);
        Assert.Equal(problem + "\n", result.Stderr);
        Assert.False(File.Exists(UserPath));
        Assert.False(Directory.Exists(Path.Combine(Project, ".codeninja")));
    }

    [Theory]
    [InlineData("mcp", "bogus")]
    [InlineData("mcp", "remove")]
    [InlineData("mcp", "remove", "a", "b")]
    [InlineData("mcp", "list", "--project")]
    [InlineData("mcp", "add", "a", "--url")]
    public async Task ParseErrors_Exit2_AndWriteNothing(params string[] args)
    {
        var result = await RunAsync(args);

        Assert.Equal(2, result.ExitCode);
        Assert.NotEqual(string.Empty, result.Stderr);
        Assert.False(File.Exists(UserPath));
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
        string? originalPath = Environment.GetEnvironmentVariable("PATH");
        try
        {
            // No git, bash or rg on the PATH: the project root falls back to CODENINJA_PROJECT_ROOT.
            Environment.SetEnvironmentVariable("PATH", Path.Combine(_root, "empty-bin"));

            Assert.Equal(0, (await RunAsync("mcp")).ExitCode);
            Assert.Equal(0, (await RunAsync("mcp", "add", "btt", "--url", "http://127.0.0.1:64832/mcp")).ExitCode);
            Assert.Equal(0, (await RunAsync("mcp", "remove", "btt")).ExitCode);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", originalPath);
        }

        Assert.False(File.Exists(Marker));
        Assert.False(Directory.Exists(Path.Combine(_root, "state", "codeninja")));
    }

    [Fact]
    public async Task Help_DescribesTheSubcommands()
    {
        var result = await RunAsync("mcp", "--help");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("add <name>", result.Stdout);
        Assert.Contains("remove <name>", result.Stdout);
        Assert.False(File.Exists(UserPath));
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

/// <summary>The POSIX-shell word splitter <c>/mcp</c> parses its arguments with.</summary>
public sealed class McpCommandSplitWordsTests
{
    [Theory]
    [InlineData("", new string[0])]
    [InlineData("  \t ", new string[0])]
    [InlineData("add btt --url 'http://127.0.0.1:64832/mcp'", new[] { "add", "btt", "--url", "http://127.0.0.1:64832/mcp" })]
    [InlineData("  list  ", new[] { "list" })]
    [InlineData("'a b' \"c d\"", new[] { "a b", "c d" })]
    [InlineData("'it'\\''s'", new[] { "it's" })]
    [InlineData("'single \"double\" \\ $X'", new[] { "single \"double\" \\ $X" })]
    [InlineData("\"say \\\"hi\\\" \\\\ \\n $HOME\"", new[] { "say \"hi\" \\ \\n $HOME" })]
    [InlineData("--env \"T=\\${T}\" -- x", new[] { "--env", "T=${T}", "--", "x" })]
    [InlineData("\"a\\`b\\$\"", new[] { "a`b$" })]
    [InlineData("'a\\$b' \\$c", new[] { "a\\$b", "$c" })]
    [InlineData("a\\ b \\'c\\\"", new[] { "a b", "'c\"" })]
    [InlineData("'' a''b \"\"", new[] { "", "ab", "" })]
    [InlineData("T=${TOK} -- npx -y @scope/pkg", new[] { "T=${TOK}", "--", "npx", "-y", "@scope/pkg" })]
    [InlineData("--header \"Authorization: Bearer x\"", new[] { "--header", "Authorization: Bearer x" })]
    public void Splits_AsAPosixShellDoes(string text, string[] expected)
    {
        Assert.True(McpCommand.TrySplitWords(text, out var words, out string? problem));
        Assert.Null(problem);
        Assert.Equal(expected, words);
    }

    [Theory]
    [InlineData("add a --url \"http://x", "unterminated \" quote")]
    [InlineData("add a 'b", "unterminated ' quote")]
    [InlineData("\"a\\\"", "unterminated \" quote")]
    [InlineData("a\\", "a \\ at the end escapes nothing")]
    public void Fails_OnAnUnterminatedQuoteOrATrailingBackslash(string text, string expected)
    {
        Assert.False(McpCommand.TrySplitWords(text, out _, out string? problem));
        Assert.Equal(expected, problem);
    }
}
