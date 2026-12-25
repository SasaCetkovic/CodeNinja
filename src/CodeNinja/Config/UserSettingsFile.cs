using System.Text.Json;

namespace CodeNinja.Config;

/// <summary>
///     Writes the user settings file (<see cref="SettingsLoader.ResolveUserConfigPath" />) with the shipped profiles and the
///     built-in defaults when it is missing, so a new user has a file that holds the profiles and shows which settings exist
///     and what they default to. It runs before every <see cref="SettingsLoader.Load" /> of a CLI run that loads settings,
///     and never inside <c>Load</c> itself.
///     The file is create-only: an existing file, valid or not, is never read or changed, and the write is atomic (a
///     temporary file in the target folder, published only while the target is still absent). It holds the shipped
///     profiles (<see cref="DefaultProfiles" />) as <c>profiles</c>, and every default except <c>defaultProfile</c>,
///     <c>effort</c>, <c>tools.maxIterations</c> (unlimited), <c>providers</c> (the shipped definitions stay the defaults
///     layer), <c>mcp.servers</c>, <c>lsp.servers</c>, the hook event lists, <c>agents.runners</c>,
///     <c>agents.routing.deniedProviders</c> and <c>tools.shell</c> (whose default depends on the OS), with the
///     constant-backed values (<c>tools.bash.*</c>, <c>tools.powershell.*</c>, <c>tools.read.maxFullChars</c>, <c>tools.maxRepairs</c>,
///     <c>context.warnPercent</c>, <c>handoff.testCommands</c>, <c>mcp.connectTimeout</c>, <c>lsp.timeout</c>,
///     <c>editor.variable</c>, <c>tmux.enabled</c>, <c>tmux.statusPane</c>, <c>chat.*</c>, <c>herdr.enabled</c>,
///     <c>agents.routing.policy</c>, <c>agents.claude.*</c>, <c>agents.questions.*</c>)
///     spelled out, so loading it over the defaults adds the profiles and changes nothing else. The profiles are the user's
///     from then on: a later release's shipped tuning reaches an existing file only through
///     <c>codeninja profiles defaults</c>.
/// </summary>
public static class UserSettingsFile
{
    /// <summary>
    ///     Writes the default user settings file when none exists. It never throws for a file-system failure: a folder or
    ///     file that cannot be written prints one <c>warning: cannot write user settings file '&lt;path&gt;': &lt;reason&gt;</c> line to
    ///     <paramref name="stderr" /> and the run continues on the built-in defaults. A path that is not fully qualified
    ///     (no home or XDG folder to resolve against) is skipped silently. A file that appears meanwhile is left as is.
    /// </summary>
    /// <returns>Whether this call created the file.</returns>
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

    /// <summary>
    ///     The text of the default user settings file: camelCase JSON, 2-space indent, trailing newline. It is the
    ///     built-in default tree (<see cref="DefaultSettings.Get" />) with the shipped profiles and the constant-backed
    ///     defaults made explicit, and passes <see cref="SettingsLoader.LoadAndValidateSettingsFile" />. Secrets appear only
    ///     as <c>${ENV}</c> references, as the shipped profiles' providers hold them.
    /// </summary>
    internal static string DefaultContent()
    {
        var defaults = DefaultSettings.Get();
        var settings = defaults with
        {
            DefaultProfile = null,
            Profiles = [.. DefaultProfiles.Load()],

            // providers stays unwritten, as lsp.servers does: the shipped definitions are the defaults layer.
            Providers = null,
            Tools = (defaults.Tools ?? new ToolSettings()) with
            {
                MaxRepairs = ToolSettings.DefaultMaxRepairs,
                Bash = new BashToolSettings(
                    BashToolSettings.DefaultTimeoutSeconds,
                    BashToolSettings.DefaultReadOnlyPrefixes),

                // tools.shell stays unwritten: its default depends on the OS.
                PowerShell = new PowerShellToolSettings(
                    PowerShellToolSettings.DefaultTimeoutSeconds,
                    PowerShellToolSettings.DefaultReadOnlyPrefixes),
                Read = new ReadToolSettings(ReadToolSettings.DefaultMaxFullChars)
            },
            Jev = (defaults.Jev ?? new JevSettings()) with { Enabled = false },
            Mcp = new McpSettings(ConnectTimeout: McpSettings.DefaultConnectTimeout),

            // lsp.servers stays unwritten, as mcp.servers does: the built-in server table is the default.
            Lsp = new LspSettings(Timeout: LspSettings.DefaultTimeout),
            Context = new ContextSettings(
                ContextSettings.DefaultWarnPercent,
                ContextSettings.DefaultHandoffPercent,
                ContextSettings.DefaultMaxHandoffs),
            Handoff = new HandoffSettings(HandoffSettings.DefaultTestCommands),
            Editor = new EditorSettings(EditorSettings.DefaultVariable),
            Agents = new AgentsSettings(
                Routing: new RoutingSettings(RoutingSettings.DefaultPolicy),
                Claude: new ClaudeRunnerSettings(ClaudeRunnerSettings.DefaultInteractive, ClaudeRunnerSettings.DefaultIdleMinutes),
                Questions: new QuestionSettings(QuestionSettings.DefaultTimeoutMinutes, QuestionSettings.DefaultMaxPerWindow)),
            Tmux = new TmuxSettings(false, false),
            Chat = new ChatSettings(
                ChatSettings.DefaultMaxMessageChars,
                ChatSettings.DefaultMaxMessages,
                ChatSettings.DefaultMaxDeliveryMessages,
                ChatSettings.DefaultMaxWakeRuns),
            Herdr = new HerdrSettings(true)
        };

        return JsonSerializer.Serialize(settings, SettingsJsonContext.Write.Settings) + "\n";
    }

    /// <summary>
    ///     Writes <paramref name="bytes" /> to a temporary file beside <paramref name="target" /> and publishes it without
    ///     ever overwriting. The temporary file never stays.
    /// </summary>
    /// <returns>False when a file appeared at the target meanwhile, which is kept.</returns>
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
