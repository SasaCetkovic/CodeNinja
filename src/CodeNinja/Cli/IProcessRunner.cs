namespace CodeNinja.Cli;

public interface IProcessRunner
{
    // Startup checks need a failure result even if the probe never starts. Only caller cancellation may throw.
    Task<ProcessResult> RunAsync(string fileName, string arguments, string? workingDirectory, CancellationToken cancellationToken);
}

public record ProcessResult(int ExitCode, string StandardOutput, string StandardError);
