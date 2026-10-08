namespace CodeNinja.Config;

/// <summary>
///     Where the prompt files live (FR23, FR24): the user folder <c>$XDG_CONFIG_HOME/codeninja/prompts</c> (fallback
///     <c>~/.config/codeninja/prompts</c>), next to the user settings file, and the project folder
///     <c>&lt;project root&gt;/.codeninja/prompts</c>.
/// </summary>
public static class PromptPaths
{
    /// <summary>
    ///     The user prompt folder, derived from the user settings path the same way the native skill folder is, or null when
    ///     that path is not absolute (no usable home or XDG folder).
    /// </summary>
    public static string? UserDirectory(string? xdgConfigHomeOverride = null, string? userHomeOverride = null)
    {
        var configDirectory = Path.GetDirectoryName(SettingsLoader.ResolveUserConfigPath(xdgConfigHomeOverride, userHomeOverride))!;
        var directory = Path.Combine(configDirectory, "prompts");

        return Path.IsPathFullyQualified(directory) ? directory : null;
    }

    /// <summary>The project prompt folder: <c>&lt;project root&gt;/.codeninja/prompts</c>.</summary>
    public static string ProjectDirectory(string projectRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);

        return Path.Combine(projectRoot, ".codeninja", "prompts");
    }
}