using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace CodeNinja.Search;

/// <summary>
///     Result of one search-backend process run. <paramref name="OutputCapped" /> is true when stdout reached the run's
///     cap and the backend was stopped: the output is its first part, possibly ending in an incomplete record, and the
///     exit code is 0 (hits were found).
/// </summary>
public sealed record RipgrepResult(int ExitCode, string StandardOutput, string StandardError, bool OutputCapped = false)
{
    /// <summary>
    ///     First non-empty stderr line with the backend's own <c>rg: </c> prefix removed, so it never reaches the model.
    /// </summary>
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

/// <summary>
///     The only file walker. The only place that builds the pinned flag prefix every call starts with.
/// </summary>
public static class RipgrepRunner
{
    /// <summary>
    ///     Maximum matched-line length shown by Search and Grep (content mode); longer lines become a
    ///     preview followed by <see cref="OmittedLineMarker" />. Search counts UTF-16 units, while Grep
    ///     passes the value to rg, which measures line length in bytes (non-ASCII lines are cut sooner).
    /// </summary>
    public const int MaxLineColumns = 500;

    /// <summary>The omission marker rg's <c>--max-columns-preview</c> appends; Search mirrors it.</summary>
    public const string OmittedLineMarker = " [... omitted end of long line]";

    /// <summary>
    ///     <c>--no-config --sort=path --hidden --glob !.git/</c> then <c>--no-ignore</c> (default) or <c>--no-ignore-global</c>.
    /// </summary>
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

    /// <summary>
    ///     Appends a caller-supplied glob filter. A later glob takes precedence over earlier ones, so the
    ///     <c>!.git/</c> exclusion is re-appended after it (otherwise e.g. <c>*</c> would re-include <c>.git</c>).
    /// </summary>
    public static void AddGlob(List<string> argv, string glob)
    {
        argv.Add("--glob");
        argv.Add(glob);
        argv.Add("--glob");
        argv.Add("!.git/");
    }

    /// <summary>
    ///     Runs the backend, rg from <c>PATH</c> (<see cref="ExecutablePaths" />), with the given argv (which must
    ///     start with <see cref="BuildBaseArguments" />). On cancellation the whole process tree is killed and
    ///     <see cref="OperationCanceledException" /> is thrown. Output is read whole, unless
    ///     <paramref name="maxOutputChars" /> is set: then the backend is killed as soon as its output reaches that
    ///     many characters, and the result keeps those and is <see cref="RipgrepResult.OutputCapped" />.
    /// </summary>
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
