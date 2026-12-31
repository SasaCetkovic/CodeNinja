namespace CodeNinja.Cli;

internal sealed partial class VerifyBatch
{
    private sealed record Compilation(VerifySnapshot.Workspace Workspace, string Id, VerifySnapshot.Receipt Receipt)
    {
        internal string Label(VerifySnapshot snapshot, int callers, string freshness)
        {
            var evidence = $"snapshot S{Workspace.Source.Manifest.Id} · {freshness}";
            if (snapshot.TestOnly) return $"{evidence} · test-only recipe";
            var reuse = Workspace.Hit is null ? "" : $" · reused {Workspace.Hit.BuildId}";
            return $"{Id} {(callers > 1 ? "shared" : "single")} · {evidence}{reuse} · {snapshot.Target}";
        }
    }

    private async Task ExecuteSnapshotAsync(VerifySnapshot snapshot, IReadOnlyList<VerifyWork> group, CancellationToken token)
    {
        var callers = group.Select(Prepare).ToArray();
        var label = "snapshot";
        try
        {
            var workspace = await snapshot.AcquireAsync(token);
            var id = $"B{Interlocked.Increment(ref _buildId)}";
            label = $"{id} · snapshot S{workspace.Source.Manifest.Id}";
            var claims = SnapshotClaims?.Invoke();
            var result = await BuildSnapshotAsync(snapshot, workspace, callers[0].Work, token);
            if (result.UnsafeOutputs || result.Canceled || !(result.Passed || result.BuildFailed))
            {
                StopBuild(callers, label, result);
                return;
            }

            // Freeze the set *before* rechecking the checkout. Later arrivals cannot join based on an older digest.
            var take = CaptureFollowers?.Invoke(group);
            var receipt = await ValidateBuildAsync(snapshot, workspace, id, result, token);
            var freshness = await snapshot.FreshnessAsync(workspace.Source.Manifest, token);
            if (take != null && freshness == "current" && _mutations.State == (workspace.Source.Generation, 0))
                callers = [.. callers, .. take().Select(Prepare)];
            token.ThrowIfCancellationRequested();
            if (!snapshot.TestOnly && freshness == "current" && workspace.Hit == null)
                Observe(callers, id, new Source(workspace.Source.Manifest, workspace.Source.Generation, claims), result, workspace.Root);
            if (receipt == null)
            {
                StopBuild(callers, $"{label} · {freshness}", result);
                return;
            }

            var build = new Compilation(workspace, id, receipt);
            label = build.Label(snapshot, callers.Length, freshness);
            foreach (var caller in callers.Where(c => c.Tests.Length == 0)) caller.Work.Complete($"passed {label} · {Elapsed(caller)}");
            var halt = await RunSnapshotTestsAsync(snapshot, build, callers, token);
            if (halt == null && !token.IsCancellationRequested && callers.Any(c => !c.Work.Abandoned)) snapshot.Retain(receipt);
        }
        catch (IOException ex)
        {
            foreach (var caller in callers.Where(c => !c.Work.Settled)) Block(caller, label, Detail(ex));
        }
        finally
        {
            // A runner that never returned a cleanup receipt may still own the directory.
            if (!callers.Any(c => c.Work.UnsafeOutputs)) snapshot.DropUnretained();
        }
    }

    private static async Task<VerifyExecution> BuildSnapshotAsync(VerifySnapshot snapshot, VerifySnapshot.Workspace workspace, VerifyWork owner, CancellationToken token)
    {
        if (snapshot.TestOnly) return new VerifyExecution(true, "test only");
        if (workspace.Hit != null) return new VerifyExecution(true, "build reused");
        token.ThrowIfCancellationRequested();
        owner.UnsafeOutputs = true;
        var result = await workspace.Runner.BuildAsync(token);
        owner.UnsafeOutputs = result.UnsafeOutputs;
        return result;
    }

    private static async Task<VerifySnapshot.Receipt?> ValidateBuildAsync(
        VerifySnapshot snapshot,
        VerifySnapshot.Workspace workspace,
        string id,
        VerifyExecution result,
        CancellationToken token)
    {
        if (result.Passed) return workspace.Hit ?? await snapshot.PinAsync(workspace, id, token);
        await snapshot.CheckSourceAsync(workspace, token);
        return null;
    }

    private async Task<string?> RunSnapshotTestsAsync(VerifySnapshot snapshot, Compilation build, Caller[] callers, CancellationToken token)
    {
        string? halt = null;
        foreach (var caller in callers.Where(c => c.Tests.Length > 0 && !c.Work.Settled))
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(caller.Work.CancellationToken, token);
            var results = new List<(TestCase Test, VerifyExecution Result, bool Inconclusive)>();
            foreach (var test in caller.Tests)
            {
                if (halt != null || stop.IsCancellationRequested) break;
                halt = await IntegrityFailureAsync(snapshot, build, token);
                if (halt != null || stop.IsCancellationRequested) break;
                caller.Work.UnsafeOutputs = true;
                var result = await build.Workspace.Runner.TestAsync(test.Filter, stop.Token);
                caller.Work.UnsafeOutputs = result.UnsafeOutputs;
                halt = result.UnsafeOutputs ? "private process cleanup incomplete" : await IntegrityFailureAsync(snapshot, build, token);
                results.Add((test, result, halt != null));
            }
            // Checkout freshness is separate from the integrity of the bytes under test.
            var freshness = await snapshot.FreshnessAsync(build.Workspace.Source.Manifest, token);
            var label = build.Label(snapshot, callers.Length, freshness);
            if (results.Count != 0) Report(caller, label, results, halt);
            else if (halt != null) Block(caller, label, halt);
        }
        return halt;
    }

    private static async Task<string?> IntegrityFailureAsync(VerifySnapshot snapshot, Compilation build, CancellationToken token)
    {
        try
        {
            await snapshot.CheckAsync(build.Workspace, build.Receipt, token);
            return null;
        }
        catch (IOException ex) { return Detail(ex); }
    }
}
