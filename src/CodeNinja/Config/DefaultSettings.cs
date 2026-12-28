namespace CodeNinja.Config;

// Seed profiles only in new user files so removing them sticks. Leave DefaultProfile unset
// so StartProfileChooser can tell when the user made no selection.
public static class DefaultSettings
{
    public static Settings Get()
    {
        return new Settings(
            Providers: DefaultProviders.Load(),
            Tools: new ToolSettings(MaxResultChars: ToolSettings.DefaultMaxResultChars, TimeoutSeconds: ToolSettings.DefaultTimeoutSeconds),
            Hooks: new HookSettings(),
            Jev: new JevSettings(),
            Search: new SearchSettings(SensitiveFiles: SearchSettings.DefaultSensitiveFiles),
            Claude: new ClaudeSettings(),
            CodeIntel: new CodeIntelSettings()
        );
    }
}
