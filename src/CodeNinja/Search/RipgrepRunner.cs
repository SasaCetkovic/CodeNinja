using System.Diagnostics;

namespace CodeNinja.Search;

/// <summary>
/// Result of one search-backend process run.
/// </summary>
public sealed record RipgrepResult(int ExitCode, string StandardOutput, string StandardError)
{
    /// <summary>
    /// First non-empty stderr line with the backend's own <c>rg: </c> prefix removed, so it never reaches the model.
    /// </summary>
    public string FirstErrorLine
    {
        get
        {
            string line = StandardError
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault() ?? $"search failed with exit code {ExitCode}";
            return line.StartsWith("rg: ", StringComparison.Ordinal) ? line[4..] : line;
        }
    }
}

/// <summary>
/// The only file walker (AD-11). The only place that builds the pinned flag prefix every call starts with.
/// </summary>
public static class RipgrepRunner
{
    public const string Executable = "rg";

    /// <summary>
    /// <c>--no-config --sort=path --hidden --glob !.git/</c> then <c>--no-ignore</c> (default) or <c>--no-ignore-global</c>.
    /// </summary>
    public static List<string> BuildBaseArguments(bool respectIgnore) =>
    [
        "--no-config",
        "--sort=path",
        "--hidden",
        "--glob",
        "!.git/",
        respectIgnore ? "--no-ignore-global" : "--no-ignore"
    ];

    /// <summary>
    /// Appends a caller-supplied glob filter. A later glob takes precedence over earlier ones, so the
    /// <c>!.git/</c> exclusion is re-appended after it (otherwise e.g. <c>*</c> would re-include <c>.git</c>).
    /// </summary>
    public static void AddGlob(List<string> argv, string glob)
    {
        argv.Add("--glob");
        argv.Add(glob);
        argv.Add("--glob");
        argv.Add("!.git/");
    }

    /// <summary>
    /// Runs the backend with the given argv (which must start with <see cref="BuildBaseArguments"/>).
    /// On cancellation the whole process tree is killed and <see cref="OperationCanceledException"/> is thrown.
    /// </summary>
    public static async Task<RipgrepResult> RunAsync(IReadOnlyList<string> arguments, string workingDirectory, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var psi = new ProcessStartInfo
        {
            FileName = Executable,
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (string arg in arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
        }
        catch (System.ComponentModel.Win32Exception)
        {
            throw new InvalidOperationException("the search backend is not available on this system");
        }
        process.StandardInput.Close();

        var stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);

        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // Already exited.
            }
            throw;
        }

        string stdout = await stdoutTask.ConfigureAwait(false);
        string stderr = await stderrTask.ConfigureAwait(false);
        return new RipgrepResult(process.ExitCode, stdout, stderr);
    }
}
