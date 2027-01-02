using System.Text.Json;

namespace CodeNinja.Config;

// Once seeded, profiles belong to the user. Upgrades must never replace them with new defaults.
public static class UserSettingsFile
{
    public static bool Seed(TextWriter stderr, string? xdgConfigHomeOverride = null, string? userHomeOverride = null)
    {
        ArgumentNullException.ThrowIfNull(stderr);
        var path = SettingsLoader.ResolveUserConfigPath(xdgConfigHomeOverride, userHomeOverride);

        if (!Path.IsPathFullyQualified(path) || File.Exists(path))
        {
            return false;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);

            return CreateNew(path, AtomicFile.Utf8NoBom.GetBytes(DefaultContent()));
        }
        catch (Exception ex) when (AtomicFile.IsFileSystemFailure(ex))
        {
            stderr.WriteLine(DisplayText.Safe($"warning: cannot write user settings file '{path}': {ex.Message}"));

            return false;
        }
    }

    // Spell out defaults so new users can see what to edit. Never expand secret references here.
    internal static string DefaultContent()
    {
        var defaults = DefaultSettings.Get();
        var settings = defaults with
        {
            DefaultProfile = null,
            Profiles = [.. DefaultProfiles.Load()],

            // Leave provider and LSP definitions unset so future releases can update the defaults.
            Providers = null,
            Tools = (defaults.Tools ?? new ToolSettings()) with
            {
                MaxRepairs = ToolSettings.DefaultMaxRepairs,
                Bash = new BashToolSettings(
                    BashToolSettings.DefaultTimeoutSeconds,
                    BashToolSettings.DefaultReadOnlyPrefixes),
                Zsh = new ZshToolSettings(
                    ZshToolSettings.DefaultTimeoutSeconds,
                    ZshToolSettings.DefaultReadOnlyPrefixes),

                // tools.shell stays unwritten: its default depends on the OS.
                PowerShell = new PowerShellToolSettings(
                    PowerShellToolSettings.DefaultTimeoutSeconds,
                    PowerShellToolSettings.DefaultReadOnlyPrefixes),
                Read = new ReadToolSettings(ReadToolSettings.DefaultMaxFullChars),
                Verify = new VerifyToolSettings(Mode: VerifyToolSettings.Off)
            },
            Jev = (defaults.Jev ?? new JevSettings()) with { Enabled = false },
            Mcp = new McpSettings(ConnectTimeout: McpSettings.DefaultConnectTimeout),

            Lsp = new LspSettings(Timeout: LspSettings.DefaultTimeout),
            Context = new ContextSettings(
                ContextSettings.DefaultWarnPercent,
                ContextSettings.DefaultHandoffPercent,
                ContextSettings.DefaultMaxHandoffs,
                ModelMeter: false,
                Archive: false),
            Handoff = new HandoffSettings(HandoffSettings.DefaultTestCommands),
            Editor = new EditorSettings(EditorSettings.DefaultVariable),
            Agents = new AgentsSettings(
                Routing: new RoutingSettings(RoutingSettings.DefaultPolicy),
                Claude: new ClaudeRunnerSettings(ClaudeRunnerSettings.DefaultInteractive, ClaudeRunnerSettings.DefaultIdleMinutes),
                Agy: new AgyRunnerSettings(AgyRunnerSettings.DefaultInteractive, AgyRunnerSettings.DefaultIdleMinutes),
                Questions: new QuestionSettings(QuestionSettings.DefaultTimeoutMinutes, QuestionSettings.DefaultMaxPerWindow)),
            Tmux = new TmuxSettings(false, false),
            Chat = new ChatSettings(
                ChatSettings.DefaultMaxMessageChars,
                ChatSettings.DefaultMaxMessages,
                ChatSettings.DefaultMaxDeliveryMessages,
                ChatSettings.DefaultMaxWakeRuns),
            // Leave panel unset so enabling panes also enables the installed App chat.
            Herdr = new HerdrSettings(Enabled: true, Metadata: false, Panes: false, Core: true)
        };

        return JsonSerializer.Serialize(settings, SettingsJsonContext.Write.Settings) + "\n";
    }

    // Another process may have created the file since Seed checked for it.
    private static bool CreateNew(string target, byte[] bytes)
    {
        var temp = AtomicFile.TempPathBeside(target);
        try
        {
            AtomicFile.WriteNew(temp, bytes);

            return AtomicFile.PublishNew(temp, target);
        }
        finally
        {
            // Gone already after a rename; still there after a hard link, a kept target or a failure.
            AtomicFile.TryDelete(temp);
        }
    }
}
