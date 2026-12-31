using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace CodeNinja.Search;

// Capped output can end mid-record even when the exit code is zero.
public sealed record RipgrepResult(int ExitCode, string StandardOutput, string StandardError, bool OutputCapped = false)
{
    internal string[] ErrorLines => StandardError.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    // Only actual file errors are recoverable. A crashed backend can fail without writing a diagnostic.
    internal bool HasOnlyTraversalErrors => ErrorLines is { Length: > 0 } errors && errors.All(error => error.Contains("(os error ", StringComparison.Ordinal));

    // Keep ripgrep's backend-specific prefix out of model-facing errors.
    public string FirstErrorLine
    {
        get
        {
            var line = ErrorLines.FirstOrDefault() ?? $"search failed with exit code {ExitCode}";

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

    // CreateProcessW accepts 32,767 UTF-16 units including the terminating NUL. Keep the
    // original Unix limits: Grep batches by file count, Search also bounds argument size.
    internal static IEnumerable<IReadOnlyList<string>> BatchArguments(
        IReadOnlyList<string> baseArguments,
        IReadOnlyList<string> files,
        int maxFiles,
        int unixCharacterLimit = int.MaxValue)
    {
        var executable = ExecutablePaths.Find(ExecutablePaths.Ripgrep) ?? ExecutablePaths.Ripgrep;
        var limit = OperatingSystem.IsWindows() ? 32_767 : unixCharacterLimit;
        // ProcessStartInfo quotes the executable unconditionally. Reserve both quotes and the NUL.
        var fixedLength = OperatingSystem.IsWindows() ? executable.Length + 3L : ArgumentLength(executable);
        fixedLength += baseArguments.Sum(ArgumentLength);

        var batch = new List<string>(baseArguments);
        var length = fixedLength;
        foreach (var file in files)
        {
            var fileLength = ArgumentLength(file);
            if (fixedLength + fileLength > limit)
            {
                throw new SearchException("search arguments are too long");
            }

            if (batch.Count - baseArguments.Count == maxFiles || length + fileLength > limit)
            {
                yield return batch;
                batch = new List<string>(baseArguments);
                length = fixedLength;
            }

            batch.Add(file);
            length += fileLength;
        }

        if (batch.Count > baseArguments.Count)
        {
            yield return batch;
        }
    }

    private static long ArgumentLength(string argument)
    {
        return OperatingSystem.IsWindows() ? WindowsArgumentLength(argument) : argument.Length * 2L + 3;
    }

    // Mirror ArgumentList's Windows escaping, including the space before this argument.
    internal static long WindowsArgumentLength(string argument)
    {
        var length = argument.Length + 1L;
        var quote = argument.Length == 0;
        var slashes = 0;
        foreach (var c in argument)
        {
            if (c == '\\')
            {
                slashes++;
                continue;
            }

            if (c == '"')
            {
                // Double any preceding backslashes, then escape the literal quote.
                length += slashes + 1L;
                quote = true;
            }

            quote |= char.IsWhiteSpace(c);
            slashes = 0;
        }

        // Trailing backslashes are doubled only before a closing quote.
        return quote ? length + 2 + slashes : length;
    }

    // Callers must start with BuildBaseArguments to apply the shared ignore rules.
    public static Task<RipgrepResult> RunAsync(
        IReadOnlyList<string> arguments,
        string workingDirectory,
        CancellationToken cancellationToken,
        string? standardInput = null,
        int? maxOutputChars = null)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<RipgrepResult>(cancellationToken);
        }

        ReadOnlyMemory<byte>? input = standardInput is null ? null : Encoding.Default.GetBytes(standardInput);

        return RunWithInputAsync(arguments, workingDirectory, cancellationToken, input, maxOutputChars);
    }

    // ProcessRunner can finish before a pending write, so the input must not be a pooled buffer.
    internal static async Task<RipgrepResult> RunWithInputAsync(
        IReadOnlyList<string> arguments,
        string workingDirectory,
        CancellationToken cancellationToken,
        ReadOnlyMemory<byte>? standardInput,
        int? maxOutputChars = null)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var options = new ProcessRunOptions(
            MaxCapturedChars: maxOutputChars ?? int.MaxValue,
            StandardInput: standardInput,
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
