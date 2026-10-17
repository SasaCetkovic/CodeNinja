using System.Reflection;

namespace CodeNinja.Tests;

/// <summary>
/// The csproj <c>Version</c> the product assembly was built with: its informational version without the <c>+commit</c>
/// suffix the SDK appends. It does not come from the product's generated <c>BuildInfo.Version</c>, so comparing a sent
/// version with it checks that constant too.
/// </summary>
internal static class ProductVersion
{
    public static string Current { get; } = Read();

    private static string Read()
    {
        var informational = typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
        var plus = informational.IndexOf('+');

        return plus < 0 ? informational : informational[..plus];
    }
}
