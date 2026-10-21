namespace CodeNinja.Config;

/// <summary>
///     The built-in defaults every settings load starts from (precedence's last layer), with the shipped provider
///     definitions (<see cref="DefaultProviders" />) as its <c>providers</c>. They hold no profiles: the shipped profiles
///     (<see cref="DefaultProfiles" />) are data that <see cref="UserSettingsFile" /> seeds into a new user settings file. The defaults choose no <c>defaultProfile</c>, so a start without <c>--profile</c> or
///     <c>defaultProfile</c> can be told apart (<see cref="StartProfileChooser" />).
/// </summary>
public static class DefaultSettings
{
    public static Settings Get()
    {
        return new Settings(
            Providers: DefaultProviders.Load(),
            Tools: new ToolSettings(ToolSettings.DefaultMaxResultChars, ToolSettings.DefaultMaxIterations, ToolSettings.DefaultTimeoutSeconds),
            Hooks: new HookSettings(),
            Jev: new JevSettings(),
            Search: new SearchSettings(),
            Claude: new ClaudeSettings(),
            CodeIntel: new CodeIntelSettings()
        );
    }
}
