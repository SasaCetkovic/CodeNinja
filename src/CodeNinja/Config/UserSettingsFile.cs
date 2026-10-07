using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodeNinja.Config;

/// <summary>
/// Writes the user settings file (<see cref="SettingsLoader.ResolveUserConfigPath"/>) with the built-in defaults when
/// it is missing, so a new user has a file that shows which settings exist and what they default to. It runs before
/// every <see cref="SettingsLoader.Load"/> of a CLI run that loads settings, and never inside <c>Load</c> itself.
/// The file is create-only: an existing file, valid or not, is never read or changed, and the write is atomic (a
/// temporary file in the target folder, published only while the target is still absent). It lists every default
/// except <c>profiles</c>, <c>defaultProfile</c>, <c>mcp.servers</c>, the hook event lists and <c>tools.shell</c> (whose
/// default depends on the OS), with the constant-backed values (<c>tools.bash.*</c>, <c>tools.powershell.*</c>,
/// <c>providers.maxRepairs</c>, <c>context.warnPercent</c>, <c>handoff.testCommands</c>, <c>mcp.connectTimeout</c>) spelled
/// out, so loading it over the defaults changes no behaviour. Built-in profiles stay built in so tuning updates keep
/// reaching the user.
/// </summary>
public static class UserSettingsFile
{
    private const int EEXIST = 17;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        IndentSize = 2,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>
    /// Test seam: when set, <see cref="Seed"/> calls it with the target path after the temporary file is written and
    /// before the create-only publication, so a test can put a file at the target at that moment. Unset in production.
    /// </summary>
    public static Action<string>? BeforePublish { get; set; }

    /// <summary>
    /// Writes the default user settings file when none exists. It never throws for a file-system failure: a folder or
    /// file that cannot be written prints one <c>warning: cannot write user settings file '&lt;path&gt;': &lt;reason&gt;</c> line to
    /// <paramref name="stderr"/> and the run continues on the built-in defaults. A path that is not fully qualified
    /// (no home or XDG folder to resolve against) is skipped silently. A file that appears meanwhile is left as is.
    /// </summary>
    /// <returns>Whether this call created the file.</returns>
    public static bool Seed(TextWriter stderr, string? xdgConfigHomeOverride = null, string? userHomeOverride = null)
    {
        ArgumentNullException.ThrowIfNull(stderr);
        string path = SettingsLoader.ResolveUserConfigPath(xdgConfigHomeOverride, userHomeOverride);
        if (!Path.IsPathFullyQualified(path) || File.Exists(path)) return false;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            return CreateNew(path, Utf8NoBom.GetBytes(DefaultContent()));
        }
        catch (Exception ex) when (IsFileSystemFailure(ex))
        {
            stderr.WriteLine(DisplayText.Safe($"warning: cannot write user settings file '{path}': {ex.Message}"));
            return false;
        }
    }

    /// <summary>
    /// The text of the default user settings file: camelCase JSON, 2-space indent, trailing newline. It is the
    /// built-in default tree (<see cref="BuiltInProfiles.GetDefaultSettings"/>) without <c>profiles</c>, with the
    /// constant-backed defaults made explicit, and passes <see cref="SettingsLoader.LoadAndValidateSettingsFile"/>.
    /// Secrets appear only as <c>${ENV}</c> references, as the defaults hold them.
    /// </summary>
    public static string DefaultContent()
    {
        var defaults = BuiltInProfiles.GetDefaultSettings();
        var settings = defaults with
        {
            DefaultProfile = null,
            Profiles = null,
            Providers = new ProvidersSettings(MaxRepairs: ProvidersSettings.DefaultMaxRepairs),
            Tools = (defaults.Tools ?? new ToolSettings()) with
            {
                Bash = new BashToolSettings(
                    Timeout: BashToolSettings.DefaultTimeoutSeconds,
                    ReadOnlyPrefixes: BashToolSettings.DefaultReadOnlyPrefixes),
                // tools.shell stays unwritten: its default depends on the OS.
                PowerShell = new PowerShellToolSettings(
                    Timeout: PowerShellToolSettings.DefaultTimeoutSeconds,
                    ReadOnlyPrefixes: PowerShellToolSettings.DefaultReadOnlyPrefixes)
            },
            Jev = (defaults.Jev ?? new JevSettings()) with { Enabled = false },
            Mcp = new McpSettings(ConnectTimeout: McpSettings.DefaultConnectTimeout),
            Context = new ContextSettings(
                WarnPercent: ContextSettings.DefaultWarnPercent,
                HandoffPercent: ContextSettings.DefaultHandoffPercent,
                MaxHandoffs: ContextSettings.DefaultMaxHandoffs),
            Handoff = new HandoffSettings(TestCommands: HandoffSettings.DefaultTestCommands)
        };
        return JsonSerializer.Serialize(settings, WriteOptions) + "\n";
    }

    /// <summary>
    /// Writes <paramref name="bytes"/> to a temporary file beside <paramref name="target"/> and publishes it without
    /// ever overwriting. The temporary file never stays.
    /// </summary>
    /// <returns>False when a file appeared at the target meanwhile, which is kept.</returns>
    private static bool CreateNew(string target, byte[] bytes)
    {
        string directory = Path.GetDirectoryName(Path.GetFullPath(target))!;
        string temp = Path.Combine(directory, $".{Path.GetFileName(target)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            BeforePublish?.Invoke(target);
            return PublishNew(temp, target);
        }
        finally
        {
            // Gone already after a rename; still there after a hard link, a kept target or a failure.
            try { File.Delete(temp); }
            catch (Exception ex) when (IsFileSystemFailure(ex)) { }
        }
    }

    /// <summary>
    /// A hard link fails when anything has the name, and the content is complete from the first instant. Where hard
    /// links are unavailable (the file system, Windows, a missing entry point), <see cref="File.Move(string, string, bool)"/>
    /// without overwrite stands in.
    /// </summary>
    private static bool PublishNew(string temp, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                if (Link(temp, target) == 0) return true;
                if (Marshal.GetLastPInvokeError() == EEXIST)
                {
                    return Directory.Exists(target) ? throw new IOException("a folder is at that path") : false;
                }
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
            }
        }

        try
        {
            File.Move(temp, target, overwrite: false);
            return true;
        }
        catch (IOException) when (File.Exists(target))
        {
            return false;
        }
    }

    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int Link(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string oldPath,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string newPath);

    private static bool IsFileSystemFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or NotSupportedException or SecurityException;
}
