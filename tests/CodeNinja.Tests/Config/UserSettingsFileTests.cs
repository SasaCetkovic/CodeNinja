using System.Text.Json;
using CodeNinja.Config;

namespace CodeNinja.Tests.Config;

/// <summary>
/// <see cref="UserSettingsFile.Seed"/> against a temp XDG folder: the I/O matrix of the user settings seeding spec.
/// Every test passes its own <c>xdgConfigHomeOverride</c>, so none touches the developer's real user file.
/// </summary>
public class UserSettingsFileTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-user-settings-").FullName;

    private string ConfigHome => Path.Combine(_root, "config");
    private string SettingsPath => Path.Combine(ConfigHome, "codeninja", "settings.json");

    public void Dispose()
    {
        try
        {
            MakeWritable(Path.Combine(ConfigHome, "codeninja"));
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public void Seed_FolderAndFileAbsent_CreatesBoth_AndWritesNoWarning()
    {
        using var stderr = new StringWriter();

        bool written = UserSettingsFile.Seed(stderr, ConfigHome);

        Assert.True(written);
        Assert.True(File.Exists(SettingsPath));
        Assert.Equal(UserSettingsFile.DefaultContent(), File.ReadAllText(SettingsPath));
        Assert.Equal(string.Empty, stderr.ToString());
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(SettingsPath)!, ".*.tmp"));
    }

    [Fact]
    public void Seed_FileDeleted_RecreatesIt()
    {
        using var stderr = new StringWriter();
        UserSettingsFile.Seed(stderr, ConfigHome);
        File.Delete(SettingsPath);

        bool written = UserSettingsFile.Seed(stderr, ConfigHome);

        Assert.True(written);
        Assert.Equal(UserSettingsFile.DefaultContent(), File.ReadAllText(SettingsPath));
        Assert.Equal(string.Empty, stderr.ToString());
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
    public void Seed_ReadOnlyFolder_WarnsOnce_AndReturnsFalse()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root") return;
        string folder = Path.Combine(ConfigHome, "codeninja");
        Directory.CreateDirectory(folder);
        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        using var stderr = new StringWriter();

        bool written = UserSettingsFile.Seed(stderr, ConfigHome);

        Assert.False(written);
        Assert.False(File.Exists(SettingsPath));
        string[] lines = stderr.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Single(lines);
        Assert.StartsWith($"warning: cannot write user settings file '{SettingsPath}': ", lines[0]);
    }

    [Fact]
    public void Seed_FolderPathIsAFile_WarnsOnce_AndReturnsFalse()
    {
        Directory.CreateDirectory(ConfigHome);
        File.WriteAllText(Path.Combine(ConfigHome, "codeninja"), "not a folder");
        using var stderr = new StringWriter();

        bool written = UserSettingsFile.Seed(stderr, ConfigHome);

        Assert.False(written);
        string[] lines = stderr.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Single(lines);
        Assert.StartsWith($"warning: cannot write user settings file '{SettingsPath}': ", lines[0]);
    }

    [Fact]
    public void Seed_TargetPathIsAFolder_WarnsOnce_LeavesNoTemp_AndReturnsFalse()
    {
        Directory.CreateDirectory(SettingsPath);
        using var stderr = new StringWriter();

        bool written = UserSettingsFile.Seed(stderr, ConfigHome);

        Assert.False(written);
        Assert.True(Directory.Exists(SettingsPath));
        string[] lines = stderr.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Single(lines);
        Assert.StartsWith($"warning: cannot write user settings file '{SettingsPath}': ", lines[0]);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(SettingsPath)!, ".*.tmp"));
    }

    [Fact]
    public void Seed_WarningPath_GoesThroughDisplayTextSafe()
    {
        string configHome = Path.Combine(_root, "con\nfig");
        Directory.CreateDirectory(configHome);
        File.WriteAllText(Path.Combine(configHome, "codeninja"), "not a folder");
        using var stderr = new StringWriter();

        UserSettingsFile.Seed(stderr, configHome);

        string[] lines = stderr.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Single(lines);
        Assert.Contains("con fig", lines[0]);
    }

    [Fact]
    public void Seed_FileAppearsBeforePublish_KeepsTheOtherFile_RemovesTemp_NoWarning()
    {
        const string other = "{ \"tools\": { \"maxIterations\": 7 } }";
        using var stderr = new StringWriter();
        var previous = UserSettingsFile.BeforePublish;
        UserSettingsFile.BeforePublish = target =>
        {
            if (target == SettingsPath) File.WriteAllText(target, other);
        };
        bool written;
        try
        {
            written = UserSettingsFile.Seed(stderr, ConfigHome);
        }
        finally
        {
            UserSettingsFile.BeforePublish = previous;
        }

        Assert.False(written);
        Assert.Equal(other, File.ReadAllText(SettingsPath));
        Assert.Equal(string.Empty, stderr.ToString());
        Assert.Single(Directory.GetFileSystemEntries(Path.GetDirectoryName(SettingsPath)!));
    }

    [Fact]
    public void Seed_NotFullyQualifiedPath_IsSkippedSilently()
    {
        using var stderr = new StringWriter();
        string cwd = Directory.GetCurrentDirectory();

        bool written = UserSettingsFile.Seed(stderr, xdgConfigHomeOverride: null, userHomeOverride: "relative-home");

        Assert.False(written);
        Assert.Equal(string.Empty, stderr.ToString());
        Assert.False(Directory.Exists(Path.Combine(cwd, "relative-home")));
    }

    // DW-193: a relative XDG config home is ignored, so the file is seeded under the home folder, not the current one.
    [Fact]
    public void Seed_RelativeXdgConfigHome_WritesUnderHomeConfig_AndNothingUnderCurrentFolder()
    {
        using var stderr = new StringWriter();
        string cwd = Directory.GetCurrentDirectory();
        string relative = "relative-xdg-" + Guid.NewGuid().ToString("N");
        string home = Path.Combine(_root, "home");

        bool written = UserSettingsFile.Seed(stderr, xdgConfigHomeOverride: relative, userHomeOverride: home);

        Assert.True(written);
        string seeded = Path.Combine(home, ".config", "codeninja", "settings.json");
        Assert.Equal(UserSettingsFile.DefaultContent(), File.ReadAllText(seeded));
        Assert.Equal(string.Empty, stderr.ToString());
        Assert.False(Directory.Exists(Path.Combine(cwd, relative)));
    }

    // DW-193: with a relative XDG config home, user settings are loaded from the home folder's .config.
    [Fact]
    public void Load_RelativeXdgConfigHome_ReadsUserSettingsFromHomeConfig()
    {
        string project = Path.Combine(_root, "project");
        Directory.CreateDirectory(project);
        string home = Path.Combine(_root, "home");
        string folder = Path.Combine(home, ".config", "codeninja");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "settings.json"), """{ "tools": { "maxIterations": 7 } }""");

        var loaded = SettingsLoader.Load(project, xdgConfigHomeOverride: "relative/config", userHomeOverride: home);

        Assert.Equal(7, loaded.Tools!.MaxIterations);
    }

    [Fact]
    public void DefaultContent_IsCamelCase_TwoSpaceIndented_WithTrailingNewline_AndNoProfiles()
    {
        string content = UserSettingsFile.DefaultContent();

        Assert.EndsWith("}\n", content);
        Assert.DoesNotContain("\r", content);
        Assert.Contains("\n  \"tools\": {\n    \"maxResultChars\": 10000,", content);
        using var doc = JsonDocument.Parse(content);
        var keys = doc.RootElement.EnumerateObject().Select(p => p.Name).ToList();
        Assert.DoesNotContain("profiles", keys);
        Assert.DoesNotContain("defaultProfile", keys);
        Assert.Equal(
            ["providers", "tools", "hooks", "jev", "mcp", "codeIntel", "search", "claude", "context", "handoff"],
            keys);
        Assert.False(doc.RootElement.GetProperty("mcp").TryGetProperty("servers", out _));
        Assert.False(doc.RootElement.GetProperty("hooks").TryGetProperty("preToolUse", out _));
        Assert.Equal("${TYPESAFE_API_KEY}", doc.RootElement.GetProperty("jev").GetProperty("apiKey").GetString());
        Assert.False(doc.RootElement.GetProperty("jev").GetProperty("enabled").GetBoolean());
        Assert.Equal(600, doc.RootElement.GetProperty("tools").GetProperty("bash").GetProperty("timeout").GetInt32());
        var powerShell = doc.RootElement.GetProperty("tools").GetProperty("powershell");
        Assert.Equal(600, powerShell.GetProperty("timeout").GetInt32());
        Assert.Equal(PowerShellToolSettings.DefaultReadOnlyPrefixes,
            powerShell.GetProperty("readOnlyPrefixes").EnumerateArray().Select(e => e.GetString()));
        Assert.False(doc.RootElement.GetProperty("tools").TryGetProperty("shell", out _));
    }

    [Fact]
    public void DefaultContent_PassesStrictValidation()
    {
        using var stderr = new StringWriter();
        UserSettingsFile.Seed(stderr, ConfigHome);

        var loaded = SettingsLoader.LoadAndValidateSettingsFile(SettingsPath);

        Assert.Null(loaded.Profiles);
        Assert.Null(loaded.DefaultProfile);
        Assert.Equal(BashToolSettings.DefaultReadOnlyPrefixes, loaded.Tools!.Bash!.ReadOnlyPrefixes);
        Assert.Equal(PowerShellToolSettings.DefaultReadOnlyPrefixes, loaded.Tools.PowerShell!.ReadOnlyPrefixes);
        Assert.Equal(PowerShellToolSettings.DefaultTimeoutSeconds, loaded.Tools.PowerShell.Timeout);
        // Its default depends on the OS, so the file leaves it to the platform.
        Assert.Null(loaded.Tools.Shell);
    }

    // The seeded file holds the built-in defaults with the constant-backed ones (tools.bash.*, tools.powershell.*, providers.maxRepairs,
    // context.warnPercent, context.handoffPercent, context.maxHandoffs, handoff.testCommands, mcp.connectTimeout,
    // jev.enabled) spelled out; the in-memory default tree leaves those null and every consumer falls back to the same
    // constant. So the loaded tree equals the no-user-file tree with exactly those constants filled in, and nothing
    // else differs.
    [Fact]
    public void Load_WithSeededUserFile_EqualsLoadWithoutOne()
    {
        string project = Path.Combine(_root, "project");
        Directory.CreateDirectory(project);
        string emptyConfigHome = Path.Combine(_root, "empty-config");
        Directory.CreateDirectory(emptyConfigHome);
        using var stderr = new StringWriter();
        UserSettingsFile.Seed(stderr, ConfigHome);

        var seeded = SettingsLoader.Load(project, xdgConfigHomeOverride: ConfigHome, userHomeOverride: _root);
        var bare = SettingsLoader.Load(project, xdgConfigHomeOverride: emptyConfigHome, userHomeOverride: _root);

        var expected = bare with
        {
            Providers = new ProvidersSettings(MaxRepairs: ProvidersSettings.DefaultMaxRepairs),
            Tools = bare.Tools! with
            {
                Bash = new BashToolSettings(
                    Timeout: BashToolSettings.DefaultTimeoutSeconds,
                    ReadOnlyPrefixes: BashToolSettings.DefaultReadOnlyPrefixes),
                PowerShell = new PowerShellToolSettings(
                    Timeout: PowerShellToolSettings.DefaultTimeoutSeconds,
                    ReadOnlyPrefixes: PowerShellToolSettings.DefaultReadOnlyPrefixes)
            },
            Jev = bare.Jev! with { Enabled = false },
            Mcp = new McpSettings(ConnectTimeout: McpSettings.DefaultConnectTimeout),
            Context = new ContextSettings(
                WarnPercent: ContextSettings.DefaultWarnPercent,
                HandoffPercent: ContextSettings.DefaultHandoffPercent,
                MaxHandoffs: ContextSettings.DefaultMaxHandoffs),
            Handoff = new HandoffSettings(TestCommands: HandoffSettings.DefaultTestCommands)
        };
        Assert.Equal(JsonSerializer.Serialize(expected), JsonSerializer.Serialize(seeded));
        Assert.Equal(string.Empty, stderr.ToString());
    }

    private static void MakeWritable(string folder)
    {
        if (OperatingSystem.IsWindows() || !Directory.Exists(folder)) return;
        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
}
