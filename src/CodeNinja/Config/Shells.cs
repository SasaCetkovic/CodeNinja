namespace CodeNinja.Config;

/// <summary>
///     <c>tools.shell</c> values: the session's one shell tool. Unset, it is <c>powershell</c> on Windows and <c>bash</c>
///     elsewhere.
/// </summary>
public static class Shells
{
    public const string Bash = "bash";
    public const string PowerShell = "powershell";

    /// <summary>The value an unset <c>tools.shell</c> stands for on this platform.</summary>
    public static string PlatformDefault()
    {
        return OperatingSystem.IsWindows() ? PowerShell : Bash;
    }
}
