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
    /// Maximum matched-line length shown by Search and Grep (content mode); longer lines become a
    /// preview followed by <see cref="OmittedLineMarker"/>. Search counts UTF-16 units, while Grep
    /// passes the value to rg, which measures line length in bytes (non-ASCII lines are cut sooner).
    /// </summary>
    public const int MaxLineColumns = 500;

    /// <summary>The omission marker rg's <c>--max-columns-preview</c> appends; Search mirrors it.</summary>
    public const string OmittedLineMarker = " [... omitted end of long line]";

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
    public static async Task<RipgrepResult> RunAsync(IReadOnlyList<string> arguments, string workingDirectory,
        CancellationToken cancellationToken, string? standardInput = null)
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
        using var cancellationRegistration = cancellationToken.Register(() =>
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // Already exited.
            }
        });
        var stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
        var inputTask = WriteInputAsync(process, standardInput, cancellationToken);

        try
        {
            await Task.WhenAll(inputTask, process.WaitForExitAsync(cancellationToken)).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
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

    private static async Task WriteInputAsync(Process process, string? input, CancellationToken cancellationToken)
    {
        try
        {
            if (input is not null)
            {
                await process.StandardInput.WriteAsync(input.AsMemory(), cancellationToken).ConfigureAwait(false);
            }
        }
        catch (IOException)
        {
            // Invalid queries can make the child exit before consuming stdin. Its exit code and
            // stderr still carry the useful error; cancellation continues through WaitForExitAsync.
        }
        finally
        {
            try
            {
                process.StandardInput.Close();
            }
            catch (IOException)
            {
                // A child that rejected its arguments may already have closed its input pipe.
            }
        }
    }
}
