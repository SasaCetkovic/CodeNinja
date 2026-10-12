using System.Diagnostics;
using System.Globalization;
using CodeNinja.Config;

namespace CodeNinja.Cli;

/// <summary>
///     The runner for startup probes (<c>git rev-parse</c>, <c>--version</c> checks), on
///     <see cref="ProcessRunner" />: both output streams are read together, so a probe that fills its stderr pipe first
///     cannot deadlock, and one that hangs past its timeout (<see cref="DefaultTimeout" /> unless set) is killed and fails
///     like any other.
/// </summary>
public class DefaultProcessRunner(TimeSpan? timeout = null) : IProcessRunner
{
    /// <summary>How long a probe may run unless the constructor says otherwise.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    private readonly TimeSpan _timeout = timeout ?? DefaultTimeout;

    public async Task<ProcessResult> RunAsync(string fileName, string arguments, string? workingDirectory,
        CancellationToken cancellationToken)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                WorkingDirectory = workingDirectory ?? Directory.GetCurrentDirectory(),
                CreateNoWindow = true
            };

            var run = await ProcessRunner.RunAsync(psi, new ProcessRunOptions(_timeout), cancellationToken);

            return run.TimedOut
                ? new ProcessResult(-1, string.Empty,
                    $"{fileName} timed out after {_timeout.TotalSeconds.ToString(CultureInfo.InvariantCulture)} seconds")
                : new ProcessResult(run.ExitCode!.Value, run.StandardOutput, run.StandardError);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return new ProcessResult(-1, string.Empty, ex.Message);
        }
    }
}
