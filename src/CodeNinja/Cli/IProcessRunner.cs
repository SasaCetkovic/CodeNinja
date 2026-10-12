namespace CodeNinja.Cli;

/// <summary>Runs one startup probe, such as <c>git rev-parse</c> or a <c>--version</c> check.</summary>
public interface IProcessRunner
{
    /// <summary>
    ///     Runs <paramref name="fileName" /> with <paramref name="arguments" /> in <paramref name="workingDirectory" /> (the
    ///     current directory when null). A probe that cannot start, fails or times out is a result, not an exception; only a
    ///     cancellation of <paramref name="cancellationToken" /> throws.
    /// </summary>
    Task<ProcessResult> RunAsync(string fileName, string arguments, string? workingDirectory, CancellationToken cancellationToken);
}

public record ProcessResult(int ExitCode, string StandardOutput, string StandardError);
