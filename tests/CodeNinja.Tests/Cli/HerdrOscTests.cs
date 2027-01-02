using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Enums;
using CodeNinja.Providers;

namespace CodeNinja.Tests.Cli;

public sealed class HerdrOscTests : IDisposable
{
    private const string Token = "dummy-token-replace-me";
    private const string Working = "\u001b]7501;state=working:app=codeninja\u001b\\";
    private const string Idle = "\u001b]7501;state=idle:app=codeninja\u001b\\";
    private const string Blocked = "\u001b]7501;state=blocked:kind=question:app=codeninja\u001b\\";
    private const string Clear = "\u001b]7501;state=clear\u001b\\";

    private readonly string _root = Directory.CreateTempSubdirectory("cn-osc-").FullName;
    private string Project => Path.Combine(_root, "project ⚡");
    private string Sessions => Path.Combine(_root, "sessions");

    public void Dispose() => Directory.Delete(_root, true);

    // Opt into a separate control channel; the usual redirected ConsoleTerminal deliberately has none.
    private sealed class Terminal(string input) : ConsoleTerminal(new StringReader(input), TextWriter.Null, TextWriter.Null), ITerminal
    {
        public List<string> Frames { get; } = [];
        public bool Interactive { get; init; } = true;
        public bool Lost { get; set; }
        public bool FailWrites { get; init; }
        bool ITerminal.IsInteractive => Interactive;
        Action<string>? ITerminal.OscWriter => Lost ? null : WriteFrame;

        private void WriteFrame(string frame)
        {
            if (FailWrites) throw new IOException(frame);
            Frames.Add(frame);
        }
    }

    private Task<Repl> CreateAsync(
        ITerminal terminal,
        ScriptedProvider provider,
        string? token = Token,
        string? worktree = null,
        string mode = "default",
        AgentMode initial = AgentMode.Ask)
    {
        Directory.CreateDirectory(Project);
        var settings = new Settings(
            DefaultProfile: "test",
            Profiles: [new("test", Model: "test-model", Endpoint: "https://example.com/v1", ApiKey: "key", PromptVariant: "glm")],
            Jev: new JevSettings(ApiKey: ""),
            Herdr: mode switch
            {
                "disabled" => new HerdrSettings(Enabled: false),
                "core-disabled" => new HerdrSettings(Core: false),
                _ => null
            }) { Restricted = mode == "restricted" };
        return TestRepl.CreateAsync(Project, settings, settings.ProfileNamed("test"), terminal, new ReplOptions
        {
            ClientFactory = profile => new ChatCompletionsClient(new HttpClient(provider, disposeHandler: false), profile),
            ProfileName = "test",
            InitialMode = initial,
            SessionFolder = Sessions,
            UserHomeOverride = Directory.CreateDirectory(Path.Combine(_root, "home")).FullName,
            XdgConfigHomeOverride = Directory.CreateDirectory(Path.Combine(_root, "config")).FullName,
            ResolveExecutable = name => name == "codeninja" && mode != "not-on-path" ? Path.Combine(_root, name) : null,
            WorktreeName = worktree,
            HerdrEnvironment = name => name switch
            {
                "HC_TERMINAL_ID" => mode switch { "outside" => null, "invalid" => "t1\n", _ => "t1" },
                "OSC7577_TOKEN" => token,
                _ => null
            }
        });
    }

    [Fact]
    public void ResumeAndClearMatchCoresPublishedOsc7577Vectors()
    {
        Assert.Equal("\u001b]7577;pid=90412:time=1795543200:argv=cmVzdW1lLXdyYXA=,c3No,ZGV2Ym94:mac=e76149d0ba54a83570ffab0583867dacdfa23928ba9d18604f0badea88b62b65\u001b\\",
            HerdrOsc.ResumeFrame(Token, 90412, 1795543200, ["resume-wrap", "ssh", "devbox"]));
        Assert.Equal("\u001b]7577;pid=74877:time=1795543200:clear=1:mac=c30603369f98fef581a4098be889175b0c74f0641e49f8b25f4326cb38f97c93\u001b\\",
            HerdrOsc.ResumeFrame(Token, 74877, 1795543200, null));
        Assert.Null(HerdrOsc.ResumeFrame(Token, 1, 1, ["codeninja"], "relative"));
        Assert.Null(HerdrOsc.ResumeFrame(Token, 1, 1, ["codeninja", "bad\u001b"]));
        Assert.Null(HerdrOsc.ResumeFrame(Token, 1, 1, ["codeninja", new string('a', 8192)]));
    }

    [Fact]
    public async Task ReportsThePlanOfferWithoutItsText_AndClearsStatusWithoutNeedingAToken()
    {
        var plan = Path.Combine(Project, ".agents", "plans", "plan.md");
        using var provider = new ScriptedProvider(FakeChatSse.ToolCall("Write", new { file_path = plan, content = "# Plan\n" }), FakeChatSse.Text("planned"));
        using var terminal = new Terminal("make a private plan\nn\n/exit\n");
        await using (var repl = await CreateAsync(terminal, provider, token: null, initial: AgentMode.Plan))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.Equal([Working, Idle, Working, Blocked, Working, Idle, Working, Clear], terminal.Frames);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("feature-x")]
    public async Task ArmsAtFirstCommit_ClearsOnSessionReset_RearmsAndClearsOnExit(string? worktree)
    {
        using var terminal = new Terminal("private prompt\n/clear\nsecond prompt\n/exit\n");
        var commits = new List<(string Id, string Frame)>();
        using var provider = new ScriptedProvider((_, _, _) =>
        {
            commits.Add((SessionFiles.IdOf(SessionFiles.Latest(Sessions)), terminal.Frames[^1]));
            return Task.FromResult(FakeChatSse.Text("private answer"));
        });
        await using (var repl = await CreateAsync(terminal, provider, worktree: worktree))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.Equal(2, commits.Count);
        Assert.NotEqual(commits[0].Id, commits[1].Id);
        var resume = terminal.Frames.Where(frame => frame.StartsWith("\u001b]7577;", StringComparison.Ordinal)).ToArray();
        Assert.Equal(4, resume.Length);
        for (var i = 0; i < commits.Count; i++)
        {
            var (id, frame) = commits[i];
            Assert.Equal(frame, resume[2 * i]);
            string[] args = worktree is null ? ["codeninja", "--resume", id] : ["codeninja", "-w", worktree, "--resume", id];
            var cwd = worktree is null ? ":cwd=" + Encode(Project) : "";
            Assert.Equal("argv=" + string.Join(',', args.Select(Encode)) + cwd, SignedAction(frame));
            Assert.Equal("clear=1", SignedAction(resume[2 * i + 1]));
        }

        Assert.Equal(Clear, terminal.Frames[^1]);
        Assert.All(terminal.Frames, frame => Assert.DoesNotContain(Token, frame));
        foreach (var file in Directory.GetFiles(Sessions, "*.jsonl"))
        {
            var data = File.ReadAllText(file);
            Assert.DoesNotContain(Token, data);
            Assert.DoesNotContain("]7577;", data);
        }

        static string Encode(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
    }

    private static string SignedAction(string frame)
    {
        Assert.StartsWith("\u001b]7577;", frame);
        Assert.EndsWith("\u001b\\", frame);
        var fields = frame[7..^2].Split(":mac=");
        Assert.Equal(2, fields.Length);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(fields[0] + ":" + Token))), fields[1]);
        var parts = fields[0].Split(':', 3);
        Assert.Equal(FormattableString.Invariant($"pid={Environment.ProcessId}"), parts[0]);
        Assert.StartsWith("time=", parts[1]);
        var seconds = long.Parse(parts[1][5..], CultureInfo.InvariantCulture);
        Assert.InRange(Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - seconds), 0, 60);
        return parts[2];
    }

    [Fact]
    public async Task OneShotIsSilent_ResumedSessionArmsImmediately_AndPtyLossDoesNotClear()
    {
        using var provider = new ScriptedProvider();
        using var first = new Terminal("");
        await using (var repl = await CreateAsync(first, provider))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("previous prompt"));
        }
        Assert.Empty(first.Frames);
        var id = SessionFiles.IdOf(SessionFiles.Single(Sessions));
        using var terminal = new Terminal("/resume " + id + "\n");
        await using (var repl = await CreateAsync(terminal, provider))
        {
            Assert.Equal(0, await repl.RunAsync());
            terminal.Lost = true;
        }
        var arm = Assert.Single(terminal.Frames, frame => frame.StartsWith("\u001b]7577;", StringComparison.Ordinal));
        Assert.Contains(Convert.ToBase64String(Encoding.UTF8.GetBytes(id)), SignedAction(arm));
        Assert.DoesNotContain(Clear, terminal.Frames);
    }

    [Theory]
    [InlineData("outside")]
    [InlineData("invalid")]
    [InlineData("noninteractive")]
    [InlineData("disabled")]
    [InlineData("core-disabled")]
    [InlineData("restricted")]
    [InlineData("failed-write")]
    public async Task IneligibleOrBrokenOutputsNeverInterruptTheRepl(string mode)
    {
        using var provider = new ScriptedProvider();
        using var terminal = new Terminal("/exit\n") { Interactive = mode != "noninteractive", FailWrites = mode == "failed-write" };
        await using (var repl = await CreateAsync(terminal, provider, mode: mode))
        {
            Assert.Equal(0, await repl.RunAsync());
        }
        Assert.Empty(terminal.Frames);
    }

    [Fact]
    public async Task MissingExecutableSuppressesOnlyResume()
    {
        using var provider = new ScriptedProvider();
        using var terminal = new Terminal("hello\n/exit\n");
        await using (var repl = await CreateAsync(terminal, provider, mode: "not-on-path"))
        {
            Assert.Equal(0, await repl.RunAsync());
        }
        Assert.Equal([Working, Idle, Working, Idle, Working, Clear], terminal.Frames);
    }

    [Fact]
    public void RedirectedConsoleCannotReceiveOscEvenWithTheEditorEnabled()
    {
        using var terminal = new ConsoleTerminal(new StringReader(""), TextWriter.Null, TextWriter.Null, readKey: () => default);
        Assert.True(terminal.IsInteractive);
        Assert.Null(((ITerminal)terminal).OscWriter);
    }
}
