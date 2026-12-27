using System.Diagnostics;
using CodeNinja.Config;

namespace CodeNinja.Tests;

internal static class TestScripts
{
    /// <summary>Writes a fake CLI script and returns its executable path (with .exe on Windows).</summary>
    public static string WriteExecutable(string path, string text)
    {
        if (OperatingSystem.IsWindows())
        {
            // CreateProcess needs a real executable. Each named apphost runs its own .sh
            // sidecar; several fakes in one test directory can share the managed files.
            const string host = "CodeNinja.TestScriptHost";
            string executable = path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? path : path + ".exe";
            foreach (string name in new[] { host + ".dll", host + ".deps.json", host + ".runtimeconfig.json" })
            {
                string target = Path.Combine(Path.GetDirectoryName(executable)!, name);
                if (!File.Exists(target)) File.Copy(Path.Combine(AppContext.BaseDirectory, name), target);
            }

            string bash = ExecutablePaths.Require(ExecutablePaths.Bash);
            File.WriteAllText(executable + ".sh", $"#!{bash}\n" + text.Replace("\r\n", "\n", StringComparison.Ordinal));
            File.Copy(Path.Combine(AppContext.BaseDirectory, host + ".exe"), executable, overwrite: true);
            return executable;
        }

        // Avoid ETXTBSY when a concurrent fork inherits a write descriptor until exec:
        // only cp, not the test process, opens the file that runs for writing.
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
        return path;
    }
}
