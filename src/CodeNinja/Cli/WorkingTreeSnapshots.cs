using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using CodeNinja.Session;

namespace CodeNinja.Cli;

/// <summary>What a working tree operation found: a result, a project outside any git work tree, or a failure.</summary>
public enum SnapshotStatus
{
    Ok,
    NotGit,
    Failed
}

/// <summary>
/// The outcome of a <see cref="WorkingTreeSnapshots"/> operation. <see cref="Text"/> holds the operation's result when
/// <see cref="Status"/> is <see cref="SnapshotStatus.Ok"/> (empty for the check, a tree id for a capture, git's diff text
/// for a diff), the first line of the reason when it is <see cref="SnapshotStatus.Failed"/>, and is empty otherwise.
/// </summary>
public sealed record SnapshotResult(SnapshotStatus Status, string Text)
{
    public static SnapshotResult NotGit { get; } = new(SnapshotStatus.NotGit, string.Empty);

    public static SnapshotResult Ok(string text) => new(SnapshotStatus.Ok, text);

    public static SnapshotResult Failed(string reason) => new(SnapshotStatus.Failed, reason);
}

/// <summary>
/// Working tree snapshots for <c>/diff</c> (FR22): the one place that runs git for the session baseline. A snapshot is
/// a git tree object of the working tree, untracked files included and ignored files left out, written to a
/// CodeNinja-owned object store, <c>&lt;session folder&gt;/baseline-objects</c>, never to the repository.
/// </summary>
/// <remarks>
/// Each snapshot runs <c>git add -A --ignore-errors</c>, then <c>git write-tree</c>, with <c>GIT_INDEX_FILE</c> set to a
/// temporary copy of the repository's index (no file, which git reads as an empty index, when the repository has none),
/// <c>GIT_OBJECT_DIRECTORY</c> set to the store and <c>GIT_ALTERNATE_OBJECT_DIRECTORIES</c> set to the repository's
/// object directory, double-quoted C-style, so only new or changed content is copied into the store and git itself
/// writes nothing under <c>.git</c>: no objects, index, refs or lock files. Both commands also run with
/// <c>core.splitIndex=false</c>, so no shared index file is written next to the repository's index,
/// <c>core.fsmonitor=false</c>, so no file system monitor daemon is started in the repository, and
/// <c>core.hooksPath=/dev/null</c>, so the repository's hooks do not run. Clean filters the repository configures, such
/// as Git LFS's, still run on new and changed files and may write their own data under <c>.git</c>. A path git cannot
/// index (an unreadable file, a nested repository without a commit) makes <c>git add</c> exit with 1; it is left out of
/// the snapshot, and any other non-zero exit fails the snapshot. The temporary index is deleted afterwards. A diff runs
/// <c>git --no-pager diff --no-color --no-ext-diff --no-textconv --submodule=short</c> between two snapshot trees with
/// the same environment, so neither external diff tools nor textconv drivers from git config run: a file with a
/// textconv driver diffs on its stored content, or as git's <c>Binary files … differ</c> line when git treats it as
/// binary (binary content, or <c>diff.&lt;driver&gt;.binary</c>), and a caching driver
/// (<c>diff.&lt;driver&gt;.cachetextconv</c>) writes no notes ref or reflog under <c>.git</c>. A submodule is always
/// shown as <c>Subproject commit</c> lines, whatever <c>diff.submodule</c> says, and no diff runs inside it. Git runs
/// in the project root with an argument list; stdout and stderr are read concurrently, and each process has a timeout
/// (<see cref="GitTimeout"/> by default) and the caller's cancellation token. A timeout or cancellation kills the
/// process tree; a timeout is a failure and a cancellation throws.
/// </remarks>
public static class WorkingTreeSnapshots
{
    /// <summary>The folder name of the object store inside the session folder.</summary>
    public const string ObjectStoreName = "baseline-objects";

    /// <summary>How long one git process may run.</summary>
    public static readonly TimeSpan GitTimeout = TimeSpan.FromSeconds(30);

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    // Keep a snapshot's index operations out of the repository's .git directory, and its hooks from running (see the remarks).
    private static readonly string[] SnapshotConfig =
        ["-c", "core.splitIndex=false", "-c", "core.fsmonitor=false", "-c", "core.hooksPath=/dev/null"];

    // Failure is set when git could not be started or timed out.
    private sealed record GitRun(int ExitCode, string Stdout, string Stderr, string? Failure = null);

    private sealed record Repository(string IndexPath, string ObjectsPath);

    /// <summary>The object store snapshots of a project with this session folder are written to.</summary>
    public static string ObjectStorePath(string sessionFolder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionFolder);
        return Path.GetFullPath(Path.Combine(sessionFolder, ObjectStoreName));
    }

    /// <summary>
    /// Whether <paramref name="projectRoot"/> is inside a git work tree (<c>git rev-parse --is-inside-work-tree</c>):
    /// <see cref="SnapshotStatus.Ok"/> with empty text, <see cref="SnapshotStatus.NotGit"/>, or a failure when git
    /// cannot be run or times out.
    /// </summary>
    public static async Task<SnapshotResult> CheckAsync(string projectRoot, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        var (status, _) = await LocateAsync(projectRoot, GitTimeout, cancellationToken).ConfigureAwait(false);
        return status.Status == SnapshotStatus.Ok ? SnapshotResult.Ok(string.Empty) : status;
    }

    /// <summary>
    /// Snapshots the working tree of <paramref name="projectRoot"/> into the object store of
    /// <paramref name="sessionFolder"/>: <see cref="SnapshotStatus.Ok"/> with the tree id (40 or 64 lowercase hex
    /// characters), <see cref="SnapshotStatus.NotGit"/>, or a failure with the first line of its reason.
    /// </summary>
    /// <param name="gitTimeout">How long each git process may run; <see cref="GitTimeout"/> when null.</param>
    public static async Task<SnapshotResult> CaptureAsync(string projectRoot, string sessionFolder,
        CancellationToken cancellationToken = default, TimeSpan? gitTimeout = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        string store = ObjectStorePath(sessionFolder);
        TimeSpan timeout = gitTimeout ?? GitTimeout;
        var (status, repository) = await LocateAsync(projectRoot, timeout, cancellationToken).ConfigureAwait(false);
        if (repository == null)
        {
            return status;
        }

        return await WithSnapshotAsync(projectRoot, store, repository, (_, tree) => Task.FromResult(SnapshotResult.Ok(tree)),
            timeout, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Snapshots the working tree as <see cref="CaptureAsync"/> does and returns the output of
    /// <c>git --no-pager diff --no-color --no-ext-diff --no-textconv --submodule=short &lt;baseline&gt;
    /// &lt;current&gt;</c>, run with the same environment: <see cref="SnapshotStatus.Ok"/> with git's diff text (empty
    /// when nothing changed), <see cref="SnapshotStatus.NotGit"/>, or a failure with the first line of its reason (for
    /// example git's message when the baseline tree is no longer in the store). No external diff tool or textconv driver
    /// runs, and no textconv cache is written: a file with a textconv driver diffs on its stored content, or as git's
    /// <c>Binary files … differ</c> line when git treats it as binary (binary content, or
    /// <c>diff.&lt;driver&gt;.binary</c>). A submodule is always shown as <c>Subproject commit</c> lines, and no diff runs
    /// inside it.
    /// </summary>
    /// <param name="gitTimeout">How long each git process may run; <see cref="GitTimeout"/> when null.</param>
    public static async Task<SnapshotResult> DiffAsync(string projectRoot, string sessionFolder, string baselineTree,
        CancellationToken cancellationToken = default, TimeSpan? gitTimeout = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(baselineTree);
        string store = ObjectStorePath(sessionFolder);
        TimeSpan timeout = gitTimeout ?? GitTimeout;
        var (status, repository) = await LocateAsync(projectRoot, timeout, cancellationToken).ConfigureAwait(false);
        if (repository == null)
        {
            return status;
        }

        return await WithSnapshotAsync(projectRoot, store, repository, async (environment, current) =>
        {
            var run = await RunGitAsync(projectRoot, "diff",
                ["--no-pager", "diff", "--no-color", "--no-ext-diff", "--no-textconv", "--submodule=short",
                    baselineTree, current],
                environment, timeout, cancellationToken).ConfigureAwait(false);
            return run.ExitCode == 0 ? SnapshotResult.Ok(run.Stdout) : FailureOf(run, "diff");
        }, timeout, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Snapshots the working tree as <see cref="CaptureAsync"/> does and lists the files that differ from
    /// <paramref name="baselineTree"/>, from <c>git --no-pager diff --name-status --no-renames -z &lt;baseline&gt;
    /// &lt;current&gt;</c> run with the same environment: <see cref="SnapshotStatus.Ok"/> with one line per file,
    /// <c>&lt;status letter&gt; &lt;path&gt;</c> joined by <c>\n</c> (empty when nothing changed), the path relative to the
    /// repository root and C-quoted as git quotes paths when it holds a control character, <c>"</c> or <c>\</c>;
    /// <see cref="SnapshotStatus.NotGit"/>, or a failure with the first line of its reason.
    /// </summary>
    /// <param name="gitTimeout">How long each git process may run; <see cref="GitTimeout"/> when null.</param>
    public static async Task<SnapshotResult> ChangedFilesAsync(string projectRoot, string sessionFolder, string baselineTree,
        CancellationToken cancellationToken = default, TimeSpan? gitTimeout = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(baselineTree);
        string store = ObjectStorePath(sessionFolder);
        TimeSpan timeout = gitTimeout ?? GitTimeout;
        var (status, repository) = await LocateAsync(projectRoot, timeout, cancellationToken).ConfigureAwait(false);
        if (repository == null)
        {
            return status;
        }

        return await WithSnapshotAsync(projectRoot, store, repository, async (environment, current) =>
        {
            var run = await RunGitAsync(projectRoot, "diff",
                ["--no-pager", "diff", "--name-status", "--no-renames", "-z", baselineTree, current],
                environment, timeout, cancellationToken).ConfigureAwait(false);
            if (run.ExitCode != 0)
            {
                return FailureOf(run, "diff");
            }

            // -z: a status field, then its path, each ended by NUL.
            string[] fields = run.Stdout.Split('\0');
            var lines = new List<string>();
            for (int i = 0; i + 1 < fields.Length; i += 2)
            {
                if (fields[i].Length == 0) break;
                lines.Add(fields[i] + " " + DisplayPath(fields[i + 1]));
            }
            return SnapshotResult.Ok(string.Join('\n', lines));
        }, timeout, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A path as shown in a file list: as it is, or C-quoted when it holds a control character, <c>"</c> or <c>\</c>.</summary>
    private static string DisplayPath(string path) =>
        path.Any(c => c < ' ' || c is '\u007f' or '"' or '\\') ? QuoteC(path) : path;

    /// <summary>
    /// The lines of git's diff text as shown: each line whole, without its line break and a trailing <c>\r</c>, and with
    /// every other Control, Format, line separator or paragraph separator character except tab replaced by <c>_</c>
    /// (the <see cref="UnifiedDiff"/> line rule). Lines are never cut.
    /// </summary>
    public static IReadOnlyList<string> DisplayLines(string diffText)
    {
        ArgumentNullException.ThrowIfNull(diffText);
        var lines = new List<string>();
        int start = 0;
        while (start < diffText.Length)
        {
            int newline = diffText.IndexOf('\n', start);
            string line = newline < 0 ? diffText[start..] : diffText[start..newline];
            // With its '\n' back, a trailing '\r' is part of the line break the line rule leaves out.
            lines.Add(UnifiedDiff.Shown(line + "\n"));
            if (newline < 0) break;
            start = newline + 1;
        }
        return lines;
    }

    /// <summary>
    /// <c>git rev-parse --is-inside-work-tree --git-path index --git-path objects</c> in the project root: the
    /// repository's index and object paths (resolved against the project root) inside a work tree, otherwise the status.
    /// A git that exits with an error, or answers <c>false</c>, means the project is not in a git work tree.
    /// </summary>
    private static async Task<(SnapshotResult Status, Repository? Repository)> LocateAsync(string projectRoot,
        TimeSpan timeout, CancellationToken cancellationToken)
    {
        var run = await RunGitAsync(projectRoot, "rev-parse",
            ["rev-parse", "--is-inside-work-tree", "--git-path", "index", "--git-path", "objects"],
            environment: null, timeout, cancellationToken).ConfigureAwait(false);
        if (run.Failure != null)
        {
            return (SnapshotResult.Failed(run.Failure), null);
        }
        if (run.ExitCode != 0)
        {
            return (SnapshotResult.NotGit, null);
        }

        string[] lines = run.Stdout.Split('\n').Select(line => line.TrimEnd('\r')).ToArray();
        if (lines.Length < 3 || lines[0] != "true")
        {
            return (SnapshotResult.NotGit, null);
        }
        if (lines[1].Length == 0 || lines[2].Length == 0)
        {
            return (SnapshotResult.Failed("unexpected git rev-parse output"), null);
        }

        return (SnapshotResult.Ok(string.Empty),
            new Repository(Path.GetFullPath(lines[1], projectRoot), Path.GetFullPath(lines[2], projectRoot)));
    }

    /// <summary>
    /// Writes a snapshot tree with a temporary index, then hands the snapshot environment and the tree id to
    /// <paramref name="then"/>; the temporary index (and any lock git left beside it) is deleted afterwards.
    /// </summary>
    private static async Task<SnapshotResult> WithSnapshotAsync(string projectRoot, string store, Repository repository,
        Func<IReadOnlyDictionary<string, string>, string, Task<SnapshotResult>> then, TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        string index = Path.Combine(Path.GetTempPath(), "codeninja-index-" + Guid.NewGuid().ToString("N"));
        try
        {
            try
            {
                Directory.CreateDirectory(store);
                if (File.Exists(repository.IndexPath))
                {
                    File.Copy(repository.IndexPath, index);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                return SnapshotResult.Failed(FirstLine(ex.Message));
            }

            var environment = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["GIT_INDEX_FILE"] = index,
                ["GIT_OBJECT_DIRECTORY"] = store,
                ["GIT_ALTERNATE_OBJECT_DIRECTORIES"] = QuoteC(repository.ObjectsPath)
            };

            // Exit 1: some paths could not be indexed and are left out; any other failure (128 is fatal and can leave
            // a stale index) fails the snapshot.
            var add = await RunGitAsync(projectRoot, "add", [.. SnapshotConfig, "add", "-A", "--ignore-errors"], environment,
                    timeout, cancellationToken)
                .ConfigureAwait(false);
            if (add.Failure != null || add.ExitCode is not (0 or 1))
            {
                return FailureOf(add, "add");
            }

            var write = await RunGitAsync(projectRoot, "write-tree", [.. SnapshotConfig, "write-tree"], environment,
                    timeout, cancellationToken)
                .ConfigureAwait(false);
            if (write.ExitCode != 0)
            {
                return FailureOf(write, "write-tree");
            }

            string tree = write.Stdout.Trim();
            if (!IsTreeId(tree))
            {
                return SnapshotResult.Failed("unexpected git write-tree output");
            }

            return await then(environment, tree).ConfigureAwait(false);
        }
        finally
        {
            TryDelete(index);
            TryDelete(index + ".lock");
        }
    }

    /// <summary>Whether <paramref name="tree"/> is a SHA-1 or SHA-256 object id: 40 or 64 lowercase hex characters.</summary>
    public static bool IsTreeId(string? tree) => SessionStore.IsTreeId(tree);

    /// <summary>
    /// A path double-quoted C-style, as git reads an entry of <c>GIT_ALTERNATE_OBJECT_DIRECTORIES</c> that starts with a
    /// quote, so a path separator in it does not split it.
    /// </summary>
    internal static string QuoteC(string path)
    {
        var builder = new StringBuilder(path.Length + 2).Append('"');
        foreach (char c in path)
        {
            switch (c)
            {
                case '"': builder.Append("\\\""); break;
                case '\\': builder.Append("\\\\"); break;
                case '\a': builder.Append("\\a"); break;
                case '\b': builder.Append("\\b"); break;
                case '\f': builder.Append("\\f"); break;
                case '\n': builder.Append("\\n"); break;
                case '\r': builder.Append("\\r"); break;
                case '\t': builder.Append("\\t"); break;
                case '\v': builder.Append("\\v"); break;
                default:
                    if (c < ' ' || c == '\u007f')
                    {
                        builder.Append('\\').Append(Convert.ToString(c, 8).PadLeft(3, '0'));
                    }
                    else
                    {
                        builder.Append(c);
                    }
                    break;
            }
        }
        return builder.Append('"').ToString();
    }

    /// <summary>A failed run's reason: why git did not run, else git's first stderr line, else its exit code.</summary>
    private static SnapshotResult FailureOf(GitRun run, string command) =>
        SnapshotResult.Failed(run.Failure
            ?? (FirstLine(run.Stderr) is { Length: > 0 } line ? line
                : $"git {command} exited with code {run.ExitCode.ToString(CultureInfo.InvariantCulture)}"));

    /// <summary>The first line of <paramref name="text"/> that is not blank, trimmed; empty when there is none.</summary>
    private static string FirstLine(string text) =>
        text.Split('\n').Select(line => line.Trim()).FirstOrDefault(line => line.Length > 0) ?? string.Empty;

    /// <param name="command">The git command the arguments run, named in a timeout reason.</param>
    private static async Task<GitRun> RunGitAsync(string projectRoot, string command, IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string>? environment, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = projectRoot,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Utf8,
            StandardErrorEncoding = Utf8
        };
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }
        if (environment != null)
        {
            foreach (var (name, value) in environment)
            {
                start.Environment[name] = value;
            }
        }

        using var process = new Process { StartInfo = start };
        try
        {
            process.Start();
            var stdout = process.StandardOutput.ReadToEndAsync(deadline.Token);
            var stderr = process.StandardError.ReadToEndAsync(deadline.Token);
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            string output = await stdout.ConfigureAwait(false);
            string errors = await stderr.ConfigureAwait(false);
            return new GitRun(process.ExitCode, output, errors);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new GitRun(-1, string.Empty, string.Empty,
                $"git {command} timed out after {timeout.TotalSeconds.ToString(CultureInfo.InvariantCulture)} s");
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            return new GitRun(-1, string.Empty, string.Empty, "cannot run git: " + FirstLine(ex.Message));
        }
        finally
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
            {
                // Never started, or already gone.
            }
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort: a leftover temporary index never affects the repository.
        }
    }
}
