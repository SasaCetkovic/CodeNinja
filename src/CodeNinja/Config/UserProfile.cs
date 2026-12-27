namespace CodeNinja.Config;

internal static class UserProfile
{
    // The test host injects its own home before running any tests. In production keep the OS
    // lookup: HOME is not the Windows profile and must not redirect credentials or hooks.
    internal static Func<string> GetHome { get; set; } =
        static () => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
}
