using CodeNinja.Config;

namespace CodeNinja.Tests.Tools;

/// <summary>
/// A <see cref="FactAttribute"/> that skips its test when <c>pwsh</c> is not on PATH. xunit 2.9.3 has no dynamic skip,
/// so the decision is made when the test is discovered.
/// </summary>
public sealed class PwshFactAttribute : FactAttribute
{
    /// <summary>The full path of <c>pwsh</c> on PATH; null when there is none.</summary>
    public static string? Pwsh { get; } = ExecutablePaths.Find(ExecutablePaths.Pwsh);

    public PwshFactAttribute()
    {
        if (Pwsh is null)
        {
            Skip = "pwsh (PowerShell 7.6 or later) is not on PATH";
        }
    }
}
