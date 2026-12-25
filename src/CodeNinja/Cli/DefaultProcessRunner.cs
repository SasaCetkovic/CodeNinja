using System.Diagnostics;
using System.Globalization;

namespace CodeNinja.Cli;

public class DefaultProcessRunner(TimeSpan? timeout = null) : IProcessRunner
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    private readonly TimeSpan _timeout = timeout ?? DefaultTimeout;

    public async Task<ProcessResult> RunAsync(string fileName, string arguments, string? workingDirectory, CancellationToken cancellationToken)
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                WorkingDirectory = workingDirectory ?? Directory.GetCurrentDirectory(),
                CreateNoWindow = true
            };

            // ProcessRunner drains both pipes concurrently so a probe that fills stderr first cannot deadlock.
            var run = await ProcessRunner.RunAsync(startInfo, new ProcessRunOptions(_timeout), cancellationToken);

            return run.TimedOut
                ? new ProcessResult(-1, string.Empty, $"{fileName} timed out after {_timeout.TotalSeconds.ToString(CultureInfo.InvariantCulture)} seconds")
                : new ProcessResult(run.ExitCode!.Value, run.StandardOutput, run.StandardError);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return new ProcessResult(-1, string.Empty, ex.Message);
        }
    }
}
