using System.ComponentModel;
using System.Diagnostics;
using System.Xml;
using static CodeNinja.Cli.VerifyProcess;

namespace CodeNinja.Cli;

internal sealed partial class VerifyDotnet(string root, string solution, Action<string>? progress = null) : IVerifyRunner
{
    internal string? Dotnet { get; init; } = ExecutableSearch.FindOnPath(OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
    internal Func<ProcessStartInfo, ProcessRunOptions, CancellationToken, Task<ProcessRunResult>> Run { get; init; } = ProcessRunner.RunAsync;
    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    public Task<VerifyExecution> BuildAsync(CancellationToken cancellationToken) => ExecuteAsync(false, null, cancellationToken);

    public Task<VerifyExecution> TestAsync(string? filter, CancellationToken cancellationToken) => ExecuteAsync(true, filter, cancellationToken);

    private async Task<VerifyExecution> ExecuteAsync(bool test, string? filter, CancellationToken cancellationToken)
    {
        var phase = test ? "test" : "build";
        DirectoryInfo? results = null;
        var unsafeOutputs = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Dotnet is null)
            {
                return new(false, "dotnet was not found on PATH");
            }

            _ = VerifyToolSettings.ValidateSolution(root, solution, "Verify");
            var assembly = test ? await TestAssemblyAsync(cancellationToken) : null;
            results = test ? Directory.CreateTempSubdirectory("cn-verify-") : null;
            var start = Command(Dotnet, results, filter);
            // Fail closed on unexpected exceptions after launch. A normal cancellation returns a cleanup receipt.
            unsafeOutputs = true;
            var run = await new VerifyProcess(progress, Clock, Run).RunAsync(start, test, cancellationToken);
            unsafeOutputs = run.CleanupIncomplete;
            if (run.StartFailure is not null)
            {
                return new(false, $"cannot start dotnet: {Detail(run.StartFailure)}");
            }
            if (unsafeOutputs || run.Canceled || run.TimedOut)
            {
                var reason = run.Canceled ? "canceled" : run.TimedOut ? "timed out after 600s" : "stopped";
                var cleanup = unsafeOutputs ? "; process cleanup incomplete" : string.Empty;
                return new(false, $"dotnet {phase} {reason}{cleanup}" + Diagnostics(run), unsafeOutputs, run.Canceled);
            }

            if (test)
            {
                return await ReadResultsAsync(results!, assembly!, filter, run, cancellationToken);
            }

            if (run.ExitCode != 0)
                return new(false, $"dotnet build failed (exit code: {run.ExitCode})" + Diagnostics(run)) { BuildFailed = run.ExitCode.HasValue };
            return new(true, "dotnet build succeeded");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new(false, $"dotnet {phase} canceled", unsafeOutputs, Canceled: true);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or SettingsValidationException or XmlException or InvalidOperationException or Win32Exception)
        {
            return new(false, $"dotnet {phase} could not be verified: {Detail(ex.Message)}", unsafeOutputs);
        }
        finally
        {
            if (results is not null && !unsafeOutputs)
            {
                PrivateRuntimeFolder.TryDelete(results.FullName);
            }
        }
    }

    private ProcessStartInfo Command(string executable, DirectoryInfo? results, string? filter)
    {
        var start = new ProcessStartInfo(executable) { WorkingDirectory = root, CreateNoWindow = true };
        var args = start.ArgumentList;
        args.Add(results is null ? "build" : "test");
        // A solution name beginning with a switch or response-file prefix must still be a path.
        args.Add(solution[0] is '-' or '@' ? "./" + solution : solution);
        args.Add("-c");
        args.Add("Debug");
        args.Add("-nr:false");
        if (results is null)
        {
            args.Add("-warnaserror");
            // Inputs are fingerprinted by content; changed source can be older than a stale binary.
            args.Add("--no-incremental");
            args.Add("--disable-build-servers");
        }
        else
        {
            args.Add("--no-build");
            args.Add("--no-restore");
            if (filter is not null)
            {
                args.Add("--filter");
                args.Add(filter);
            }
            args.Add("--logger");
            args.Add("trx");
            args.Add("--results-directory");
            args.Add(results.FullName);
        }
        return start;
    }
}
