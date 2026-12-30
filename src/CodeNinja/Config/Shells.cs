namespace CodeNinja.Config;

public static class Shells
{
    public const string Bash = "bash";
    public const string Zsh = "zsh";
    public const string PowerShell = "powershell";

    internal static bool IsTool(string name) => name is "Bash" or "Zsh" or "PowerShell";

    internal static string ToolName(ToolSettings? tools) => (tools?.Shell ?? PlatformDefault()) switch
    {
        PowerShell => "PowerShell",
        Zsh => "Zsh",
        _ => "Bash"
    };

    public static string PlatformDefault()
    {
        if (OperatingSystem.IsWindows()) return PowerShell;
        return OperatingSystem.IsMacOS() ? Zsh : Bash;
    }
}
