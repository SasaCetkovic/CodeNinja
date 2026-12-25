using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace CodeNinja.Search;

// Capped output can end mid-record even when the exit code is zero.
public sealed record RipgrepResult(int ExitCode, string StandardOutput, string StandardError, bool OutputCapped = false)
{
    // Keep ripgrep's backend-specific prefix out of model-facing errors.
    public string FirstErrorLine
    {
        get
        {
            var line = StandardError
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .FirstOrDefault() ?? $"search failed with exit code {ExitCode}";

            return line.StartsWith("rg: ", StringComparison.Ordinal) ? line[4..] : line;
        }
    }
}

public static class RipgrepRunner
{
    // rg counts bytes, so Grep can truncate non-ASCII lines sooner than Search, which counts UTF-16 units.
    public const int MaxLineColumns = 500;

    // Keep Search previews consistent with rg --max-columns-preview.
    public const string OmittedLineMarker = " [... omitted end of long line]";

    public static List<string> BuildBaseArguments(bool respectIgnore)
    {
        return
        [
            "--no-config",
            "--sort=path",
            "--hidden",
            "--glob",
            "!.git/",
            respectIgnore ? "--no-ignore-global" : "--no-ignore"
        ];
    }

    // The last matching glob wins, so a caller's * could otherwise re-include .git.
    public static void AddGlob(List<string> argv, string glob)
    {
        argv.Add("--glob");
        argv.Add(glob);
        argv.Add("--glob");
        argv.Add("!.git/");
    }

    // Callers must start with BuildBaseArguments to apply the shared ignore rules.
    public static async Task<RipgrepResult> RunAsync(
        IReadOnlyList<string> arguments,
        string workingDirectory,
        CancellationToken cancellationToken,
        string? standardInput = null,
        int? maxOutputChars = null)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var options = new ProcessRunOptions(
            MaxCapturedChars: maxOutputChars ?? int.MaxValue,
            StandardInput: standardInput is null ? null : Encoding.Default.GetBytes(standardInput),
            KillWhenCapped: maxOutputChars is not null);

        ProcessRunResult run;
        try
        {
            // Inside the try: an rg that is not on PATH is a backend that cannot start.
            var startInfo = new ProcessStartInfo
            {
                FileName = ExecutablePaths.Require(ExecutablePaths.Ripgrep),
                WorkingDirectory = workingDirectory,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.Default,
                StandardErrorEncoding = Encoding.Default
            };

            foreach (var arg in arguments)
            {
                startInfo.ArgumentList.Add(arg);
            }

            run = await ProcessRunner.RunAsync(startInfo, options, cancellationToken);
        }
        catch (Win32Exception)
        {
            throw new InvalidOperationException("the search backend is not available on this system");
        }

        // Killed at the cap: hits were found, so the stop is no failure.
        return run.StdoutCapped
            ? new RipgrepResult(0, run.StandardOutput, run.StandardError, OutputCapped: true)
            : new RipgrepResult(run.ExitCode ?? -1, run.StandardOutput, run.StandardError);
    }
}
