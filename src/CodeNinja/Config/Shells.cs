namespace CodeNinja.Config;

public static class Shells
{
    public const string Bash = "bash";
    public const string PowerShell = "powershell";

    public static string PlatformDefault()
    {
        return OperatingSystem.IsWindows() ? PowerShell : Bash;
    }
}
