using System.Text.RegularExpressions;
using CodeNinja.Session;
using CodeNinja.Tools;

namespace CodeNinja.Cli;

/// <summary>Room-local policy and delivery. A job never inherits a caller's permission to publish diagnostics.</summary>
internal sealed partial class VerifySession : IAsyncDisposable
{
    private readonly ChatRoom _room;
    private readonly string _root;
    private readonly VerifyBatch _batch;
    private readonly VerifyCoordinator _coordinator;
    private readonly Action<string, string?, long?, string?> _log;
    private readonly CancellationTokenSource _stop = new();
    private readonly HashSet<string> _native = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private Task _delivery = Task.CompletedTask;
    private int _latest;
    private bool _failed;

    internal VerifySession(
        ChatRoom room,
        string root,
        string sessionFolder,
        VerifyBatch batch,
        Action<string, string?, long?, string?> log)
    {
        _room = room;
        _root = ProjectTrust.Canonical(root);
        _log = log;
        _batch = batch;
        _batch.SnapshotClaims = room.Claims.Snapshot;
        _coordinator = new VerifyCoordinator(_root, sessionFolder, _batch.ExecuteAsync, snapshot: batch.Snapshot != null);
        _batch.CaptureFollowers = _coordinator.CaptureFollowers;
    }

    internal void RegisterNative(string agent)
    {
        lock (_gate) _native.Add(agent);
    }

    internal Task<string> SubmitAsync(VerifyRequest request, CancellationToken token)
    {
        VerifyObservation? observation = null;
        ToolInvoker.AfterPolicy(allowed =>
        {
            if (observation is not { } result) return;
            if (!allowed) _log("verifySuppressed", request.Agent, null, result.BuildId);
            else if (result.Approve()) Schedule(result);
        });
        return _coordinator.SubmitAsync(request with { Observed = value => observation = value }, token);
    }

    private void Schedule(VerifyObservation observation)
    {
        // A slow post-hook for an older group can finish after a subsequent verification.
        if (!int.TryParse(observation.BuildId.AsSpan(1), out var number)) return;
        lock (_gate)
        {
            if (number <= _latest || _stop.IsCancellationRequested) return;
            _latest = number;
            var previous = _delivery;
            _delivery = Task.Run(() => DeliverAsync(previous, observation, number));
        }
    }

    private async Task DeliverAsync(Task previous, VerifyObservation result, int number)
    {
        try
        {
            await previous;
            if (_stop.IsCancellationRequested || result.Passed && !_failed) return;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            if (await _batch.IsStaleAsync(result, timeout.Token) || number != Volatile.Read(ref _latest)) return;
            if (result.Passed)
            {
                _failed = false;
                Post(result, null, "Build passed after the prior failure. Resubmit blocked tests if still needed.");
                return;
            }
            var groups = Locations(result).Distinct().GroupBy(item => item.Owner);
            foreach (var group in groups)
            {
                var locations = group.Take(4).Select(item => item.Location);
                var more = group.Count() > 4 ? $" (+{group.Count() - 4} more)" : "";
                _failed |= Post(result, group.Key, "Build failed: " + string.Join("; ", locations) + more);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            // Notification failure must not invalidate a build or prevent the next delivery.
            _log("verifyNoticeFailed", null, null, ex.GetType().Name);
        }
    }

    private bool Post(VerifyObservation result, string? owner, string detail)
    {
        if (_stop.IsCancellationRequested || _room.CoordinatedFiles?.State != (result.Generation, 0)) return false;
        var mode = result.Mirror == null ? "live " : "snapshot S";
        var text = $"{result.BuildId} ({mode}{result.Source.Id[..12]}) {detail}";
        if (owner is not null)
        {
            var hint = $". This message automatically notifies {owner}. No manual dispatch needed.";
            if (text.Length + hint.Length <= _room.Chat.MaxMessageChars) text += hint;
        }
        var posted = _room.Chat.Post("verify", text, owner is null ? [] : [owner]);
        _log(posted.Message is null ? "verifyNoticeFailed" : "verifyNotice", owner, posted.Message?.Id, result.BuildId);
        return posted.Message is not null;
    }

    // Parse only the location and diagnostic ID. A compiler's prose is not a trusted chat message.
    [GeneratedRegex(@"^(?<file>.+?)(?:\((?<line>[0-9]{1,9}),(?<column>[0-9]{1,9})\)|:(?<line>[0-9]{1,9}):(?<column>[0-9]{1,9})):\s*error(?:\s+(?<code>[A-Za-z]{1,12}[0-9]{1,9})\b|:)", RegexOptions.CultureInvariant)]
    private static partial Regex Diagnostic();

    private IEnumerable<(string? Owner, string Location)> Locations(VerifyObservation result)
    {
        foreach (var line in result.Output.Split('\n'))
        {
            var match = Diagnostic().Match(DisplayText.OneLine(line).Trim());
            if (!match.Success) continue;
            var path = Resolve(match.Groups["file"].Value, line, result);
            if (path == null || path.Length > 320) continue;
            var claim = result.Claims?.GetValueOrDefault(path);
            if (_room.Claims.Owner(path) != claim) continue;
            var writer = claim ?? _room.CoordinatedFiles?.MatchingWriter(path, result.Source.Files[path]);
            if (writer != null && result.Requesters.Contains(writer)) continue;
            string? recipient;
            lock (_gate) recipient = writer != null && _native.Contains(writer) ? writer : null;
            var location = $"{path}({match.Groups["line"].Value},{match.Groups["column"].Value})";
            yield return (recipient, match.Groups["code"].Success ? location + " " + match.Groups["code"].Value : location);
        }
    }

    private string? Resolve(string file, string line, VerifyObservation result)
    {
        // A private diagnostic can refer to an absolute path in a mirror already reclaimed.
        // Translate only by lexical containment and the captured input list, without opening it.
        var root = result.Mirror ?? _root;
        var source = result.Source;
        try
        {
            var candidates = new HashSet<string>(ProjectPaths.Comparer);
            void Add(string parent)
            {
                var absolute = Path.GetFullPath(file, parent);
                if (ProjectPaths.TryRelative(root, absolute) is { } path && source.Files.ContainsKey(path)) candidates.Add(path);
            }
            Add(root);
            var start = line.LastIndexOf('[');
            if (!Path.IsPathRooted(file) && start >= 0 && line.TrimEnd().EndsWith(']'))
            {
                var project = Path.GetFullPath(line.TrimEnd()[(start + 1)..^1], root);
                if (ProjectPaths.TryRelative(root, project) is { } name && source.Files.ContainsKey(name)) Add(Path.GetDirectoryName(project)!);
            }
            return candidates.Count == 1 ? candidates.Single() : null;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return null; }
    }

    internal void Close()
    {
        _stop.Cancel();
        _coordinator.Close();
    }

    internal Task PendingDelivery
    {
        get { lock (_gate) return _delivery; }
    }

    public async ValueTask DisposeAsync()
    {
        Close();
        await _coordinator.DisposeAsync();
        await PendingDelivery;
        if (!_coordinator.UnsafeOutputs) _batch.Snapshot?.Clear();
    }
}
