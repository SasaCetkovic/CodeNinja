using System.Diagnostics;
using System.Text.RegularExpressions;
using CodeNinja.Config;

namespace CodeNinja.Tests.Lsp;

/// <summary>
/// A <see cref="FactAttribute"/> that skips its test when one of the named binaries is not on PATH (for <c>tsc</c>, when it
/// is older than TypeScript 7, which has no <c>--lsp</c>). xunit 2.9.3 has no dynamic skip, so the decision is made when
/// the test is discovered. Run <c>. ~/.local/lsp/env.sh</c> first to put the default servers on PATH.
/// </summary>
public sealed class LspServerFactAttribute : FactAttribute
{
    public LspServerFactAttribute(params string[] binaries)
    {
        foreach (string binary in binaries)
        {
            if (ExecutableSearch.FindOnPath(binary, true) is not { } path)
            {
                Skip = $"{binary} is not on PATH";
                return;
            }
            if (binary == "tsc" && TscMajorVersion(path) is not >= 7)
            {
                Skip = "tsc on PATH is older than TypeScript 7 (no --lsp)";
                return;
            }
        }
    }

    private static int? TscMajorVersion(string path)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(path, "--version") { RedirectStandardOutput = true, RedirectStandardError = true })!;
            string output = process.StandardOutput.ReadToEnd();
            process.WaitForExit(10_000);
            var match = Regex.Match(output, @"Version (\d+)\.");
            return match.Success ? int.Parse(match.Groups[1].Value) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
