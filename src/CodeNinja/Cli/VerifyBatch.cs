using System.Text.RegularExpressions;

namespace CodeNinja.Cli;

internal sealed record VerifyObservation(string BuildId, VerifyManifest Source, long Generation, bool Passed, string Output, IReadOnlySet<string> Requesters)
{
    internal IReadOnlyDictionary<string, string>? Claims { get; init; }
    internal string? Mirror { get; init; }
    private int _approved;

    // The coordinator admits at most one request per agent in a build group. An absent
    // or rejected policy callback leaves the observation private to the original callers.
    internal bool Approve() => Interlocked.Increment(ref _approved) == Requesters.Count;
}

/// <summary>One room's fixed target. The coordinator serializes groups; only live mode leases the checkout.</summary>
internal sealed partial class VerifyBatch
{
    private static readonly TimeSpan _quiet = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan _maxWait = TimeSpan.FromSeconds(2);
    private readonly string _root;
    private readonly string _solution;
    private readonly SensitiveFiles _sensitive;
    private readonly MutationRoom _mutations;
    private int _buildId;
    private int _testId;

    internal Func<CancellationToken, Task<VerifyExecution>> Build { get; init; }
    internal Func<string?, CancellationToken, Task<VerifyExecution>> Test { get; init; }
    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    internal VerifySnapshot? Snapshot { get; init; }
    internal Func<IReadOnlyList<VerifyWork>, Func<IReadOnlyList<VerifyWork>>>? CaptureFollowers { get; set; }

    internal VerifyBatch(string root, string solution, SensitiveFiles sensitive, MutationRoom mutations)
        : this(root, new VerifyToolSettings(VerifyToolSettings.Live, solution), sensitive, mutations, null) { }

    internal VerifyBatch(
        string root,
        VerifyToolSettings settings,
        SensitiveFiles sensitive,
        MutationRoom mutations,
        Action<string>? progress)
    {
        _root = ProjectTrust.Canonical(root);
        _solution = settings.Solution ?? string.Empty;
        _sensitive = sensitive;
        _mutations = mutations;
        if (settings.Mode == VerifyToolSettings.Snapshot)
        {
            Snapshot = new VerifySnapshot(_root, settings, sensitive, mutations, progress);
            Build = _ => throw new InvalidOperationException("A snapshot cannot build in the checkout.");
            Test = (_, _) => throw new InvalidOperationException("A snapshot cannot test in the checkout.");
            return;
        }
        var executor = new VerifyDotnet(_root, _solution, progress);
        Build = executor.BuildAsync;
        Test = executor.TestAsync;
    }

    internal Func<IReadOnlyDictionary<string, string>>? SnapshotClaims { get; set; }
    private sealed record Source(VerifyManifest Manifest, long Generation, IReadOnlyDictionary<string, string>? Claims);

    internal async Task<bool> IsStaleAsync(VerifyObservation observation, CancellationToken token) => Snapshot is { } snapshot
        ? await snapshot.FreshnessAsync(observation.Source, token) != "current"
        : await SourceChangedAsync(new Source(observation.Source, observation.Generation, observation.Claims), token);
    private sealed record TestCase(string Id, string? Filter);
    private sealed record Caller(VerifyWork Work, TestCase[] Tests);

    private Caller Prepare(VerifyWork work)
    {
        TestCase Next(string? filter) => new($"T{Interlocked.Increment(ref _testId)}", filter);
        if (!work.Request.Test) return new Caller(work, []);
        return new Caller(work, work.Request.Filters.Count == 0 ? [Next(null)] : work.Request.Filters.Select(Next).ToArray());
    }

    internal async Task ExecuteAsync(IReadOnlyList<VerifyWork> group, CancellationToken cancellationToken)
    {
        if (Snapshot is { } snapshot)
        {
            await ExecuteSnapshotAsync(snapshot, group, cancellationToken);
            return;
        }
        var callers = group.Select(Prepare).ToArray();
        var previous = string.Empty;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            Source source;
            try { source = await CaptureAsync(cancellationToken); }
            catch (IOException ex)
            {
                foreach (var caller in callers) caller.Work.Complete($"error: live verification unavailable · {Detail(ex)}{previous}");
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();
            callers = callers.Where(c => !c.Work.Settled).ToArray();
            if (callers.Length == 0) return;
            var number = Interlocked.Increment(ref _buildId);
            var id = $"B{number}";
            var label = $"{id} {(callers.Length > 1 ? "shared" : "single")} · live observation L{number} ({source.Manifest.Id[..12]}, generation {source.Generation}) · {DisplayText.Safe(_solution)} Debug -warnaserror{previous}";
            var result = await Build(cancellationToken);
            if (result.UnsafeOutputs || result.Canceled || !(result.Passed || result.BuildFailed))
            {
                StopBuild(callers, label, result);
                return;
            }

            var outputs = result.Passed ? await PinOutputsAsync(callers, source, cancellationToken) : null;
            if (await SourceChangedAsync(source, cancellationToken))
            {
                callers = SplitFollowers(callers, label, attempt == 0);
                if (callers.Length == 0) return;
                previous = $" · superseded during build: {id} / L{number}";
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();
            Observe(callers, id, source, result);
            if (outputs == null) StopBuild(callers, label, result);
            else await ReleaseTestsAsync(callers, label, outputs, cancellationToken);
            return;
        }
    }

    private Caller[] SplitFollowers(Caller[] callers, string label, bool canFollow)
    {
        var followers = new List<Caller>();
        foreach (var caller in callers)
        {
            if (caller.Work.Settled) continue;
            if (canFollow && caller.Work.Request.FollowEdits) followers.Add(caller);
            else if (caller.Tests.Length == 0) caller.Work.Complete($"error: superseded during build {label} · {Elapsed(caller)}; resubmit for current sources");
            else Block(caller, label, "superseded during build; resubmit for current sources");
        }
        return followers.ToArray();
    }

    private async Task<Source> CaptureAsync(CancellationToken cancellationToken)
    {
        // State has a generation, not a timestamp. An unchanged, idle sample pair establishes quiet.
        var deadline = VerifyQueueClock.Now(Clock) + _maxWait;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var state = _mutations.State;
            while (true)
            {
                var remaining = deadline - VerifyQueueClock.Now(Clock);
                if (remaining <= TimeSpan.Zero) break;
                await Task.Delay(remaining < _quiet ? remaining : _quiet, Clock, cancellationToken);
                var latest = _mutations.State;
                if (latest.Active == 0 && latest == state) break;
                state = latest;
            }
            if (state.Active != 0) continue;
            try
            {
                var manifest = await VerifyManifest.CaptureAsync(_root, _solution, _sensitive, cancellationToken);
                if (state == _mutations.State) return new Source(manifest, state.Generation, SnapshotClaims?.Invoke());
            }
            catch (IOException ex) when (attempt == 2) { throw new IOException($"workspace changing or unsupported: {Detail(ex)}", ex); }
            catch (IOException) { /* A non-native edit can also race the scan. */ }
        }
        throw new IOException("workspace changing; retry after edits settle");
    }

    private async Task<bool> SourceChangedAsync(Source source, CancellationToken cancellationToken)
    {
        if (_mutations.State != (source.Generation, 0)) return true;
        try
        {
            var current = await VerifyManifest.CaptureAsync(_root, _solution, _sensitive, cancellationToken);
            return current.Id != source.Manifest.Id || _mutations.State != (source.Generation, 0);
        }
        catch (IOException) { return true; }
    }

    private static void Observe(Caller[] callers, string id, Source source, VerifyExecution result, string? mirror = null)
    {
        // Only a shape check. The routing layer resolves locations against the manifest and rechecks freshness.
        if (!result.Passed && !Regex.IsMatch(result.Output, @"[^\r\n](?:\([0-9]+,[0-9]+\)|:[0-9]+:[0-9]+):\s*error(?:\s+[A-Za-z]+[0-9]+|:)", RegexOptions.NonBacktracking)) return;
        var requesters = callers.Select(c => c.Work.Request.Agent).ToHashSet(StringComparer.Ordinal);
        var observation = new VerifyObservation(id, source.Manifest, source.Generation, result.Passed, result.Output, requesters) { Claims = source.Claims, Mirror = mirror };
        foreach (var caller in callers)
        {
            try { caller.Work.Request.Observed?.Invoke(observation); }
            catch (Exception) { /* Missing policy approval suppresses a notice, not the execution result. */ }
        }
    }

    private void StopBuild(Caller[] callers, string label, VerifyExecution result)
    {
        foreach (var caller in callers)
        {
            if (result.UnsafeOutputs) caller.Work.UnsafeOutputs = true;
            Block(caller, label, result.UnsafeOutputs ? "output lane unsafe; process cleanup incomplete\n" + result.Output : result.Output);
        }
    }

    private void Block(Caller caller, string label, string reason)
    {
        var summary = caller.Tests.Length == 0 ? $"failed {label}" : $"blocked {string.Join(", ", caller.Tests.Select(t => t.Id))} · build {label} · 0 tests started";
        caller.Work.Complete($"error: {summary} · {Elapsed(caller)}\n{reason}");
    }

    private sealed record Outputs(Source Source, string? Artifacts = null, string? Error = null);

    // Pin the first output fingerprint before any observer or build-only caller can act on success.
    private async Task<Outputs> PinOutputsAsync(Caller[] callers, Source source, CancellationToken cancellationToken)
    {
        if (!callers.Any(c => c.Tests.Length > 0 && !c.Work.Settled)) return new Outputs(source);
        try { return new Outputs(source, await VerifyManifest.ArtifactsAsync(_root, _solution, cancellationToken)); }
        catch (IOException ex) { return new Outputs(source, Error: $"cannot verify build artifacts: {Detail(ex)}"); }
    }

    private async Task ReleaseTestsAsync(Caller[] callers, string label, Outputs outputs, CancellationToken cancellationToken)
    {
        foreach (var caller in callers.Where(c => c.Tests.Length == 0)) caller.Work.Complete($"passed {label} · {Elapsed(caller)}");
        var halt = outputs.Error;
        foreach (var caller in callers.Where(c => c.Tests.Length > 0 && !c.Work.Settled))
        {
            if (halt != null) Block(caller, label, halt);
            else halt = await RunTestsAsync(caller, label, outputs, cancellationToken);
        }
    }

    private async Task<string?> DriftAsync(Outputs outputs, CancellationToken cancellationToken)
    {
        try
        {
            if (await VerifyManifest.ArtifactsAsync(_root, _solution, cancellationToken) != outputs.Artifacts) return "build artifacts changed";
        }
        catch (IOException ex) { return $"cannot verify build artifacts: {Detail(ex)}"; }
        return await SourceChangedAsync(outputs.Source, cancellationToken) ? "checkout changed or could not be verified" : null;
    }

    private async Task<string?> RunTestsAsync(Caller caller, string label, Outputs outputs, CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(caller.Work.CancellationToken, cancellationToken);
        var results = new List<(TestCase Test, VerifyExecution Result, bool Inconclusive)>();
        string? halt = null;
        foreach (var test in caller.Tests)
        {
            if (stop.IsCancellationRequested) return null;
            halt = await DriftAsync(outputs, cancellationToken);
            if (halt != null || stop.IsCancellationRequested) break;
            VerifyExecution result;
            try { result = await Test(test.Filter, stop.Token); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return await DriftAsync(outputs, cancellationToken); }
            if (result.UnsafeOutputs)
            {
                caller.Work.UnsafeOutputs = true;
                halt = "output lane unsafe; process cleanup incomplete";
            }
            else halt = await DriftAsync(outputs, cancellationToken);
            results.Add((test, result, halt != null));
            if (halt != null) break;
        }

        if (results.Count != 0) Report(caller, label, results, halt);
        else if (halt != null) Block(caller, label, halt);
        return halt;
    }

    private void Report(Caller caller, string label, List<(TestCase Test, VerifyExecution Result, bool Inconclusive)> results, string? halt)
    {
        var summaries = new List<string>();
        var diagnostics = new List<string>();
        var passed = true;
        foreach (var (test, result, inconclusive) in results)
        {
            var success = result.Passed && !result.Canceled;
            passed &= success;
            var outcome = inconclusive ? "inconclusive" : success ? "passed" : "failed";
            var lines = result.Output.Split('\n', 2);
            summaries.Add($"{test.Id} {test.Filter ?? "all"} · {outcome} · {lines[0]}");
            if (lines.Length > 1) diagnostics.Add($"{test.Id}: {lines[1]}");
        }
        var status = halt != null ? "error: inconclusive" : passed ? "passed" : "error: failed";
        var prefix = Snapshot?.TestOnly == true ? "" : "build ";
        var header = $"{status} {caller.Tests[0].Id} · {prefix}{label} · {Elapsed(caller)}";
        if (halt != null)
        {
            header += $" · {halt}; resubmit for current sources";
            foreach (var deferred in caller.Tests.Skip(summaries.Count)) summaries.Add($"{deferred.Id} {deferred.Filter ?? "all"} · deferred");
        }
        caller.Work.Complete(header + "\n" + string.Join('\n', summaries.Concat(diagnostics)));
    }

    private string Elapsed(Caller caller) => $"{(VerifyQueueClock.Now(Clock) - caller.Work.QueuedAt).TotalSeconds:F1}s elapsed";
    private static string Detail(IOException ex) => DisplayText.Safe(ex.Message.Length > 512 ? ex.Message[..512] + "…" : ex.Message);
}
