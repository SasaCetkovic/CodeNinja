using System.Text.Json;
using CodeNinja.Config;

namespace CodeNinja.Tests.Config;

/// <summary>
/// <see cref="UserSettingsFile.Seed"/> against a temp XDG folder: a missing file is seeded with the shipped profiles, an
/// existing one is never touched, a seed that cannot be written warns once and leaves no temporary file, and the seeded
/// file loads like no file at all plus the shipped profiles. Every test passes its own <c>xdgConfigHomeOverride</c>, so
/// none touches the developer's real user file.
/// </summary>
public class UserSettingsFileTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-user-settings-").FullName;

    private string ConfigHome => Path.Combine(_root, "config");
    private string SettingsPath => Path.Combine(ConfigHome, "codeninja", "settings.json");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void Seed_FolderAndFileAbsent_CreatesBoth_AndWritesNoWarning()
    {
        using var stderr = new StringWriter();

        bool written = UserSettingsFile.Seed(stderr, ConfigHome);

        Assert.True(written);
        Assert.True(File.Exists(SettingsPath));
        Assert.False(SettingsLoader.LoadAndValidateSettingsFile(SettingsPath).Jev!.Enabled);
        using (var doc = JsonDocument.Parse(File.ReadAllText(SettingsPath)))
        {
            Assert.False(doc.RootElement.GetProperty("tools").TryGetProperty("maxIterations", out _));
            // The editor variable is spelled out: "editor": { "variable": "EDITOR" }.
            var editor = doc.RootElement.GetProperty("editor");
            Assert.Equal(["variable"], editor.EnumerateObject().Select(p => p.Name));
            Assert.Equal("EDITOR", editor.GetProperty("variable").GetString());
            // So are the tmux switches: "tmux": { "enabled": false, "statusPane": false }.
            var tmux = doc.RootElement.GetProperty("tmux");
            Assert.Equal(["enabled", "statusPane"], tmux.EnumerateObject().Select(p => p.Name));
            Assert.Equal(JsonValueKind.False, tmux.GetProperty("enabled").ValueKind);
            Assert.Equal(JsonValueKind.False, tmux.GetProperty("statusPane").ValueKind);
            // Herdr lifecycle reporting is on, metadata and viewer panes are opt-in.
            var herdr = doc.RootElement.GetProperty("herdr");
            Assert.Equal(["enabled", "metadata", "panes", "core"], herdr.EnumerateObject().Select(p => p.Name));
            Assert.True(herdr.GetProperty("core").GetBoolean());
            Assert.True(herdr.GetProperty("enabled").GetBoolean());
            Assert.False(herdr.GetProperty("metadata").GetBoolean());
            Assert.False(herdr.GetProperty("panes").GetBoolean());
            // Spell out routing, interactive runners and questions, but not the runner map.
            var agents = doc.RootElement.GetProperty("agents");
            Assert.Equal(["routing", "claude", "questions", "agy"], agents.EnumerateObject().Select(p => p.Name));
            Assert.Equal(["timeoutMinutes", "maxPerWindow"], agents.GetProperty("questions").EnumerateObject().Select(p => p.Name));
            Assert.Equal(7, agents.GetProperty("questions").GetProperty("timeoutMinutes").GetInt32());
            Assert.Equal(3, agents.GetProperty("questions").GetProperty("maxPerWindow").GetInt32());
            Assert.Equal(["policy"], agents.GetProperty("routing").EnumerateObject().Select(p => p.Name));
            Assert.Equal("balanced", agents.GetProperty("routing").GetProperty("policy").GetString());
            foreach (var runner in new[] { "claude", "agy" })
            {
                var settings = agents.GetProperty(runner);
                Assert.Equal(["interactive", "idleMinutes"], settings.EnumerateObject().Select(p => p.Name));
                Assert.Equal(JsonValueKind.False, settings.GetProperty("interactive").ValueKind);
                Assert.Equal(30, settings.GetProperty("idleMinutes").GetInt32());
            }
        }
        Assert.Equal(string.Empty, stderr.ToString());
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(SettingsPath)!, ".*.tmp"));
    }

    [Fact]
    public void Seed_FilePresent_EvenInvalid_LeavesItByteIdentical()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        byte[] original = "{ not json at all"u8.ToArray();
        File.WriteAllBytes(SettingsPath, original);
        DateTime stamp = new(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(SettingsPath, stamp);
        using var stderr = new StringWriter();

        bool written = UserSettingsFile.Seed(stderr, ConfigHome);

        Assert.False(written);
        Assert.Equal(original, File.ReadAllBytes(SettingsPath));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(SettingsPath));
        Assert.Equal(string.Empty, stderr.ToString());
    }

    [Fact]
    public void Seed_TargetPathIsAFolder_WarnsOnce_LeavesNoTemp_AndReturnsFalse()
    {
        Directory.CreateDirectory(SettingsPath);
        using var stderr = new StringWriter();

        bool written = UserSettingsFile.Seed(stderr, ConfigHome);

        Assert.False(written);
        Assert.True(Directory.Exists(SettingsPath));
        string warning = Assert.Single(stderr.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.StartsWith("warning: ", warning);
        Assert.Contains(SettingsPath, warning);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(SettingsPath)!, ".*.tmp"));
    }

    [Fact]
    public void Seed_FolderPathIsAFile_WarnsOnce_AndReturnsFalse()
    {
        Directory.CreateDirectory(ConfigHome);
        File.WriteAllText(Path.Combine(ConfigHome, "codeninja"), "not a folder");
        using var stderr = new StringWriter();

        bool written = UserSettingsFile.Seed(stderr, ConfigHome);

        Assert.False(written);
        string warning = Assert.Single(stderr.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.StartsWith("warning: ", warning);
        Assert.Contains(SettingsPath, warning);
    }

    // The seeded file holds the shipped profiles and the built-in defaults with the constant-backed ones (tools.bash.*,
    // tools.zsh.*, tools.powershell.*, tools.read.maxFullChars, tools.maxRepairs, context.warnPercent, context.handoffPercent, context.maxHandoffs,
    // handoff.testCommands, mcp.connectTimeout, lsp.timeout, jev.enabled, editor.variable, tmux.enabled, tmux.statusPane,
    // chat.*, herdr.*, agents.routing.policy, agents.claude.*, agents.agy.*, agents.questions.*) spelled out; the in-memory default tree leaves those null and every consumer falls
    // back to the same constant. So the loaded tree equals the no-user-file tree with the shipped profiles added and
    // exactly those constants filled in, and nothing else differs.
    [Fact]
    public void Load_WithSeededUserFile_EqualsLoadWithoutOne_PlusTheShippedProfiles()
    {
        string project = Path.Combine(_root, "project");
        Directory.CreateDirectory(project);
        string emptyConfigHome = Path.Combine(_root, "empty-config");
        Directory.CreateDirectory(emptyConfigHome);
        using var stderr = new StringWriter();
        UserSettingsFile.Seed(stderr, ConfigHome);

        var seeded = SinkLoggers.UnloggedSettings.Load(project, xdgConfigHomeOverride: ConfigHome, userHomeOverride: _root);
        var bare = SinkLoggers.UnloggedSettings.Load(project, xdgConfigHomeOverride: emptyConfigHome, userHomeOverride: _root);

        Assert.Null(bare.Profiles);
        Assert.Null(bare.Tools!.MaxIterations);
        Assert.Equal(int.MaxValue, seeded.Tools!.EffectiveMaxIterations);
        var expected = bare with
        {
            Profiles = [.. DefaultProfiles.Load()],
            Tools = bare.Tools! with
            {
                MaxRepairs = ToolSettings.DefaultMaxRepairs,
                Bash = new BashToolSettings(
                    Timeout: BashToolSettings.DefaultTimeoutSeconds,
                    ReadOnlyPrefixes: BashToolSettings.DefaultReadOnlyPrefixes),
                Zsh = new ZshToolSettings(
                    Timeout: ZshToolSettings.DefaultTimeoutSeconds,
                    ReadOnlyPrefixes: ZshToolSettings.DefaultReadOnlyPrefixes),
                PowerShell = new PowerShellToolSettings(
                    Timeout: PowerShellToolSettings.DefaultTimeoutSeconds,
                    ReadOnlyPrefixes: PowerShellToolSettings.DefaultReadOnlyPrefixes),
                Read = new ReadToolSettings(MaxFullChars: ReadToolSettings.DefaultMaxFullChars),
                Verify = new VerifyToolSettings(Mode: VerifyToolSettings.Off)
            },
            Jev = bare.Jev! with { Enabled = false },
            Mcp = new McpSettings(ConnectTimeout: McpSettings.DefaultConnectTimeout),
            Lsp = new LspSettings(Timeout: LspSettings.DefaultTimeout),
            Context = new ContextSettings(
                WarnPercent: ContextSettings.DefaultWarnPercent,
                HandoffPercent: ContextSettings.DefaultHandoffPercent,
                MaxHandoffs: ContextSettings.DefaultMaxHandoffs,
                ModelMeter: false,
                Archive: false),
            Handoff = new HandoffSettings(TestCommands: HandoffSettings.DefaultTestCommands),
            Editor = new EditorSettings(Variable: EditorSettings.DefaultVariable),
            Tmux = new TmuxSettings(Enabled: false, StatusPane: false),
            Chat = new ChatSettings(
                MaxMessageChars: ChatSettings.DefaultMaxMessageChars,
                MaxMessages: ChatSettings.DefaultMaxMessages,
                MaxDeliveryMessages: ChatSettings.DefaultMaxDeliveryMessages,
                MaxWakeRuns: ChatSettings.DefaultMaxWakeRuns),
            Herdr = new HerdrSettings(Enabled: true, Metadata: false, Panes: false, Core: true),
            Agents = new AgentsSettings(
                Routing: new RoutingSettings(Policy: RoutingSettings.DefaultPolicy),
                Claude: new ClaudeRunnerSettings(Interactive: false, IdleMinutes: ClaudeRunnerSettings.DefaultIdleMinutes),
                Agy: new AgyRunnerSettings(Interactive: false, IdleMinutes: AgyRunnerSettings.DefaultIdleMinutes),
                Questions: new QuestionSettings(TimeoutMinutes: QuestionSettings.DefaultTimeoutMinutes, MaxPerWindow: QuestionSettings.DefaultMaxPerWindow))
        };
        Assert.Equal(JsonSerializer.Serialize(expected, TestJson.Options), JsonSerializer.Serialize(seeded, TestJson.Options));
        Assert.Equal(string.Empty, stderr.ToString());

        // The file alone passes strict validation, with the shipped profiles in order, no default profile or shell.
        var file = SettingsLoader.LoadAndValidateSettingsFile(SettingsPath);
        Assert.Equal(DefaultProfiles.Load().Select(p => p.Name), file.Profiles!.Select(p => p.Name));
        Assert.Equal(SearchSettings.DefaultSensitiveFiles, file.Search!.SensitiveFiles);
        Assert.Equal("GLM 5.4", file.Profiles![0].Name);
        Assert.Null(file.DefaultProfile);
        Assert.Null(file.Tools!.Shell);
        // providers stays unwritten: the shipped definitions are the defaults layer, so a seeded file keeps resolving.
        Assert.Null(file.Providers);
        Assert.Equal(DefaultProviders.Load().Keys, seeded.Providers!.Keys);
    }
}
