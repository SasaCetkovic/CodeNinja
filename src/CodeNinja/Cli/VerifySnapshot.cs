namespace CodeNinja.Cli;

/// <summary>One room, one recipe and at most one retained build. The coordinator leases the whole
/// workspace to one group until all its consumers finish. No path is shared with a different room.</summary>
internal sealed class VerifySnapshot
{
    private readonly string _root;
    private readonly VerifySnapshotFiles _files;
    private readonly MutationRoom _mutations;
    private VerifyMirror? _mirror;
    private Receipt? _retained;

    internal sealed record Inputs(VerifyManifest Manifest, long Generation);
    internal sealed record Workspace(Inputs Source, string Root, IVerifyRunner Runner, string? Identity, Receipt? Hit);
    internal sealed record Receipt(string BuildId, string SourceId, string Artifacts, string? Identity);
    internal Func<string, IVerifyRunner> CreateRunner { get; init; }
    internal string Target { get; }
    internal bool TestOnly { get; }

    internal VerifySnapshot(
        string root,
        VerifyToolSettings settings,
        SensitiveFiles sensitive,
        MutationRoom mutations,
        Action<string>? progress)
    {
        _root = ProjectTrust.Canonical(root);
        _files = new VerifySnapshotFiles(_root, settings, sensitive);
        _mutations = mutations;
        TestOnly = settings.Recipe?.TestOnly == true;
        Target = settings.Recipe is not null ? "command recipe" : $"{DisplayText.Safe(settings.Solution!)} Debug -warnaserror";
        CreateRunner = path => settings.Recipe is { } recipe
            ? new VerifyCommands(path, recipe, progress) { LiveRoot = _root }
            : new VerifyDotnet(path, settings.Solution!, progress);
    }

    // Only the active group can hold a receipt. Re-publish it at the end, never in a finally:
    // cancellation, incomplete cleanup and exceptions must not promote a workspace to a cache hit.
    internal async Task<Workspace> AcquireAsync(CancellationToken token)
    {
        for (var attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (_mutations.State.Active != 0) throw new IOException("workspace changing; retry after edits settle");
                if (_retained is { } candidate && await ReuseAsync(candidate, token) is { } hit)
                {
                    _retained = null;
                    return hit;
                }
                return await MaterializeAsync(token);
            }
            catch (IOException) when (attempt < 2)
            {
                await Task.Delay(100, token);
            }
        }
    }

    private async Task<Workspace?> ReuseAsync(Receipt candidate, CancellationToken token)
    {
        if (_mirror is null || candidate.Identity == null) return null;
        var generation = _mutations.State;
        var source = await _files.CaptureAsync(null, token);
        if (_mutations.State != generation || generation.Active != 0) throw new IOException("workspace changing; retry after edits settle");
        if (source.Id != candidate.SourceId) return null;
        var workspace = new Workspace(new Inputs(source, generation.Generation), _mirror.Root, CreateRunner(_mirror.Root), candidate.Identity, candidate);
        try { await CheckAsync(workspace, candidate, token); }
        catch (IOException) { return null; } // A corrupted retained output is a miss, never a partial hit.
        if (_mutations.State != generation) throw new IOException("workspace changed while verifying a cached build");
        return workspace;
    }

    private async Task<Workspace> MaterializeAsync(CancellationToken token)
    {
        var generation = _mutations.State;
        if (generation.Active != 0) throw new IOException("workspace changing; retry after edits settle");
        Clear();
        _mirror = VerifyMirror.Create(_root);
        var source = await _files.CaptureAsync(_mirror.Root, token);
        var inputs = new Inputs(source, generation.Generation);
        var runner = CreateRunner(_mirror.Root);
        var identity = await runner.IdentityAsync(token);
        var workspace = new Workspace(inputs, _mirror.Root, runner, identity, null);
        await CheckSourceAsync(workspace, token);
        if ((await _files.CaptureAsync(null, token)).Id != source.Id || _mutations.State != generation)
            throw new IOException("workspace changed during snapshot capture");
        return workspace;
    }

    internal async Task<string> FreshnessAsync(VerifyManifest source, CancellationToken token)
    {
        var state = _mutations.State;
        if (state.Active != 0) return "unknown";
        try
        {
            var current = await _files.CaptureAsync(null, token);
            if (_mutations.State != state) return "unknown";
            return current.Id == source.Id ? "current" : "superseded";
        }
        catch (IOException) { return "unknown"; }
    }

    internal async Task CheckSourceAsync(Workspace workspace, CancellationToken token)
    {
        _mirror!.Check();
        if ((await _files.InspectAsync(workspace.Root, token)).Id != workspace.Source.Manifest.Id)
            throw new IOException("private snapshot inputs changed");
    }

    internal async Task<Receipt> PinAsync(Workspace workspace, string buildId, CancellationToken token)
    {
        var artifacts = await _files.ArtifactsAsync(workspace.Root, token);
        var identity = await workspace.Runner.IdentityAsync(token);
        if (identity != workspace.Identity) throw new IOException("recipe identity changed during compilation");
        await CheckSourceAsync(workspace, token);
        return new Receipt(buildId, workspace.Source.Manifest.Id, artifacts, identity);
    }

    internal async Task CheckAsync(Workspace workspace, Receipt receipt, CancellationToken token)
    {
        _mirror!.Check();
        if (receipt.Identity != null && await workspace.Runner.IdentityAsync(token) != receipt.Identity)
            throw new IOException("build identity changed");
        await CheckSourceAsync(workspace, token);
        if (await _files.ArtifactsAsync(workspace.Root, token) != receipt.Artifacts)
            throw new IOException("private build artifacts changed");
        _mirror!.Check();
    }

    internal void Retain(Receipt receipt)
    {
        // A successful check that produced no files can feed this group's tests, but
        // there's no build artifact for a later group to verify and reuse.
        if (!TestOnly && receipt.Identity != null && receipt.Artifacts.Length != 0) _retained = receipt;
    }

    internal void DropUnretained()
    {
        if (_retained == null) Clear();
    }

    internal void Clear()
    {
        _retained = null;
        _mirror?.Delete();
        _mirror = null;
    }
}
