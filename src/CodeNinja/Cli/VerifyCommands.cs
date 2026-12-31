using System.ComponentModel;
using System.Diagnostics;
using System.Xml;
using static CodeNinja.Cli.VerifyProcess;

namespace CodeNinja.Cli;

internal sealed partial class VerifyCommands(string root, VerifyRecipeSettings recipe, Action<string>? progress = null) : IVerifyRunner
{
    internal string? LiveRoot { get; init; }
    internal Func<string?> SearchPath { get; init; } = () => Environment.GetEnvironmentVariable("PATH");
    internal Func<ProcessStartInfo, ProcessRunOptions, CancellationToken, Task<ProcessRunResult>> Run { get; init; } = ProcessRunner.RunAsync;

    public Task<VerifyExecution> BuildAsync(CancellationToken cancellationToken) => ExecuteAsync(recipe.Build, false, cancellationToken);

    public Task<VerifyExecution> TestAsync(string? filter, CancellationToken cancellationToken)
    {
        if (recipe.Test is null) return Task.FromResult(new VerifyExecution(false, "no test command configured"));
        if (filter is null) return ExecuteAsync(recipe.Test, true, cancellationToken);
        if (recipe.FilterArgs is not { } filterArgs || filterArgs.Count(arg => arg == VerifyRecipeSettings.FilterArgument) != 1)
            return Task.FromResult(new VerifyExecution(false, "command recipe does not configure test filters"));
        if (!VerifyRecipeSettings.IsTestFilter(filter)) return Task.FromResult(new VerifyExecution(false, "invalid command recipe test filter"));
        return ExecuteAsync([.. recipe.Test, .. filterArgs.Select(arg => arg == VerifyRecipeSettings.FilterArgument ? filter : arg)], true, cancellationToken);
    }

    private async Task<VerifyExecution> ExecuteAsync(IReadOnlyList<string> argv, bool test, CancellationToken cancellationToken)
    {
        var phase = test ? "test" : "build";
        VerifyMirror? scratch = null;
        string? cleanupFailure = null;
        var unsafeOutputs = false;
        VerifyExecution result;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ProjectTrust.Canonical(root, LiveRoot) != root || TurnNode.Inspect(root) is not { Directory: true })
                throw new IOException("expected a private, unlinked working directory");
            var parent = TempParent();
            scratch = VerifyMirror.Create(LiveRoot ?? root);
            if (Path.GetDirectoryName(scratch.Root) != parent) throw new IOException("recipe scratch parent changed");
            result = await RunInScratchAsync(scratch);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            result = new(false, $"{phase} command canceled", unsafeOutputs, Canceled: true);
        }
        catch (Exception ex) when (InspectionFailure(ex) || ex is Win32Exception or InvalidOperationException)
        {
            result = new(false, $"{phase} command could not be verified: {Detail(ex.Message)}", unsafeOutputs);
        }
        finally
        {
            // Do not reclaim potentially active outputs, or a missing, replaced or deprivatized scratch path.
            if (scratch is not null && !unsafeOutputs)
            {
                try { scratch.Delete(requirePresent: true); }
                catch (Exception ex) when (InspectionFailure(ex)) { cleanupFailure = Detail(ex.Message); }
            }
        }
        return cleanupFailure is null ? result : result with
        {
            Passed = false,
            BuildFailed = false,
            UnsafeOutputs = true,
            Output = $"{phase} command scratch cleanup incomplete: {cleanupFailure}\n{result.Output}"
        };

        async Task<VerifyExecution> RunInScratchAsync(VerifyMirror storage)
        {
            var expected = _lastIdentity;
            var environment = CaptureEnvironment();
            var command = ResolveCommand(argv, environment);
            // The very same resolution and environment are used for the proof and the launch.
            var planned = test ? null : await ObserveBuildAsync(cancellationToken, environment, command);
            if (!test && expected is not null && planned != expected.Key) throw new IOException("recipe identity changed before launch");
            var testDigest = test && recipe.Reuse ? await ExecutableDigestAsync(command, cancellationToken) : null;
            storage.Check();
            var report = test && command.Argv.Contains(VerifyRecipeSettings.ReportArgument) ? Path.Combine(storage.Root, "junit.xml") : null;
            if (report is not null && TurnNode.Inspect(report) is not null) throw new IOException("expected an unused report path");
            var start = Command(command, environment, storage.Root, report);
            if (!LaunchUnchanged(command)) throw new IOException("recipe executable changed before launch");

            // A cleanup receipt is required even on cancellation.
            unsafeOutputs = true;
            var separateStreams = test && report is null;
            var run = await new VerifyProcess(progress, TimeProvider.System, Run).RunAsync(start, test, cancellationToken, separateStreams);
            unsafeOutputs = run.CleanupIncomplete;
            if (run.StartFailure is not null) return new(false, $"cannot start {phase} command: {Detail(run.StartFailure)}", unsafeOutputs);
            if (unsafeOutputs || run.Canceled || run.TimedOut)
            {
                var reason = run.Canceled ? "canceled" : run.TimedOut ? "timed out after 600s" : "stopped";
                var cleanup = unsafeOutputs ? "; process cleanup incomplete" : string.Empty;
                return new(false, $"{phase} command {reason}{cleanup}" + Diagnostics(run, separateStreams), unsafeOutputs, run.Canceled);
            }
            if (!LaunchUnchanged(command)) throw new IOException("recipe identity changed during execution");
            // The coordinator checks build identity around tests. Check the actual test executable
            // separately here; it may be an artifact and never participates in the build cache key.
            if (test ? testDigest is not null && !await TestUnchangedAsync(command, environment, testDigest, cancellationToken)
                : await ObserveBuildAsync(cancellationToken) != planned)
                throw new IOException("recipe identity changed during execution");
            storage.Check();
            if (test) return await EvaluateAsync(run, report, storage.DirectoryId, cancellationToken);
            return run.ExitCode == 0 ? new(true, "build command succeeded") :
                new(false, $"build command failed (exit code: {run.ExitCode})" + Diagnostics(run)) { BuildFailed = run.ExitCode.HasValue };
        }
    }

    private static bool SameDirectory(string path, string id)
    {
        try { return TurnNode.Inspect(path) is { Directory: true } node && node.Id == id && ProjectTrust.Canonical(path) == path; }
        catch (Exception ex) when (InspectionFailure(ex)) { return false; }
    }

    private static bool InspectionFailure(Exception ex) => AtomicFile.IsFileSystemFailure(ex) || ex is ArgumentException or DllNotFoundException or EntryPointNotFoundException;

    private static async Task<VerifyExecution> EvaluateAsync(ProcessRunResult run, string? report, string directoryId, CancellationToken cancellationToken)
    {
        try
        {
            var counts = report is null ? Summary(LastStdoutLine(run)) : await JUnitAsync(report, directoryId, cancellationToken);
            var failed = counts.Failures + counts.Errors;
            var text = $"{counts.Passed} passed, {failed} failed, {counts.Skipped} skipped";
            if (run.ExitCode == 0 && counts.Passed > 0 && failed == 0) return new(true, text);
            if (counts.Passed == 0 && failed == 0) text = "no tests executed · " + text;
            return new(false, $"{text} · exit code: {run.ExitCode}" + Diagnostics(run, report is null));
        }
        catch (Exception ex) when (InspectionFailure(ex) || ex is InvalidDataException or XmlException)
        {
            var format = report is null ? "final stdout summary" : "JUnit report";
            return new(false, $"invalid or missing {format} (exit code: {run.ExitCode}): {Detail(ex.Message)}" + Diagnostics(run, report is null));
        }
    }
}
