namespace CodeNinja.Config;

public static class Shells
{
    public const string Bash = "bash";
    public const string PowerShell = "powershell";

    internal static string ToolName(ToolSettings? tools) => (tools?.Shell ?? PlatformDefault()) == PowerShell ? "PowerShell" : "Bash";

    public static string PlatformDefault()
    {
        return OperatingSystem.IsWindows() ? PowerShell : Bash;
    }
}
