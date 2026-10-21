using System.Diagnostics;
using System.Runtime.Versioning;

namespace CodeNinja.Tests;

/// <summary>
/// Writes fake CLI scripts that a test then runs. A script written in this process can fail to start with ETXTBSY ("Text
/// file busy") when another test starts a process at the same moment: the new child inherits the write descriptor until
/// it execs. So the text is written to a draft, and <c>cp</c>, another process, writes the script itself; no descriptor
/// of this process is ever open on the file that runs.
/// </summary>
[UnsupportedOSPlatform("windows")]
internal static class TestScripts
{
    /// <summary>Writes <paramref name="text"/> to <paramref name="path"/> as an owner-executable file.</summary>
    public static void WriteExecutable(string path, string text)
    {
        string draft = path + ".draft";
        File.WriteAllText(draft, text);
        try
        {
            using var copy = Process.Start(new ProcessStartInfo("cp", [draft, path]) { UseShellExecute = false })!;
            copy.WaitForExit();
            Assert.Equal(0, copy.ExitCode);
        }
        finally
        {
            File.Delete(draft);
        }

        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
}
