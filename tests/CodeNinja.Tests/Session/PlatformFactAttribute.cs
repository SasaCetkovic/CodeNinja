using CodeNinja.Config;

namespace CodeNinja.Tests.Session;

/// <summary>What a <see cref="PlatformFactAttribute" /> test needs from the host.</summary>
[Flags]
public enum Needs
{
    /// <summary>Unix file modes: not Windows.</summary>
    Unix = 1,

    /// <summary>Linux or Windows, where .NET and Python support the same byte-range locks.</summary>
    ByteRangeLocks = 2,

    /// <summary><c>python3</c> on PATH, for a second process.</summary>
    Python3 = 4,

    /// <summary>A process that is not root, so a read-only folder refuses it.</summary>
    Unprivileged = 8
}

/// <summary>
/// A <see cref="FactAttribute"/> that skips its test, naming the unmet precondition, when the host lacks what the test
/// <see cref="Needs"/>, so it is reported as skipped rather than as passed without asserting. xunit 2.9.3 has no dynamic
/// skip, so the decision is made when the test is discovered, as <c>PwshFactAttribute</c> does.
/// </summary>
public sealed class PlatformFactAttribute : FactAttribute
{
    private static readonly bool _hasPython3 = ExecutableSearch.FindOnPath(OperatingSystem.IsWindows() ? "python3.exe" : "python3") is not null;

    public PlatformFactAttribute(Needs needs)
    {
        if (needs.HasFlag(Needs.Unix) && OperatingSystem.IsWindows())
        {
            Skip = "needs Unix filesystem semantics or utilities (the host is Windows)";
        }
        else if (needs.HasFlag(Needs.ByteRangeLocks) && !OperatingSystem.IsLinux() && !OperatingSystem.IsWindows())
        {
            Skip = "needs .NET and Python byte-range locks (Linux or Windows)";
        }
        else if (needs.HasFlag(Needs.Python3) && !_hasPython3)
        {
            Skip = "needs python3 on PATH, for a second process";
        }
        else if (needs.HasFlag(Needs.Unprivileged) && !OperatingSystem.IsWindows() && Environment.IsPrivilegedProcess)
        {
            Skip = "needs a process that is not root, which a read-only folder refuses";
        }
    }
}
