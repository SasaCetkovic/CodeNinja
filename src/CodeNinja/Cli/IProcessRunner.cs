namespace CodeNinja.Cli;

public interface IProcessRunner
{
    ProcessResult Run(string fileName, string arguments, string? workingDirectory = null);
}

public record ProcessResult(int ExitCode, string StandardOutput, string StandardError);
