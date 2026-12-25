namespace CodeNinja.Config;

public static class PromptPaths
{
    public static string? UserDirectory(string? xdgConfigHomeOverride = null, string? userHomeOverride = null)
    {
        var configDirectory = Path.GetDirectoryName(SettingsLoader.ResolveUserConfigPath(xdgConfigHomeOverride, userHomeOverride))!;
        var directory = Path.Combine(configDirectory, "prompts");

        return Path.IsPathFullyQualified(directory) ? directory : null;
    }

    public static string ProjectDirectory(string projectRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);

        return Path.Combine(projectRoot, ".codeninja", "prompts");
    }
}