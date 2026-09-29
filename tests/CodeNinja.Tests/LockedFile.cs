using System.Diagnostics;

namespace CodeNinja.Tests;

/// <summary>
/// Reads a file that a session store holds under its exclusive advisory lock. .NET's own readers take a shared
/// flock and would be refused, so the bytes are read through <c>cat</c>, which takes no lock.
/// </summary>
internal static class LockedFile
{
    public static string Read(string path)
    {
        var psi = new ProcessStartInfo("cat") { RedirectStandardOutput = true, UseShellExecute = false };
        psi.ArgumentList.Add(path);
        using var process = Process.Start(psi)!;
        string content = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0) throw new IOException($"cat {path} exited {process.ExitCode}");
        return content;
    }
}
