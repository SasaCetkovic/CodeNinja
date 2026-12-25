using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using CodeNinja.Session;

namespace CodeNinja.Cli;

public sealed record SnapshotResult(SnapshotStatus Status, string Text)
{
    public static SnapshotResult NotGit { get; } = new(SnapshotStatus.NotGit, string.Empty);

    public static SnapshotResult Ok(string text)
    {
        return new SnapshotResult(SnapshotStatus.Ok, text);
    }

    public static SnapshotResult Failed(string reason)
    {
        return new SnapshotResult(SnapshotStatus.Failed, reason);
    }
}

public static class WorkingTreeSnapshots
{
    private const string _ObjectStoreName = "baseline-objects";

    private static readonly TimeSpan _gitTimeout = TimeSpan.FromSeconds(30);

    private static readonly UTF8Encoding _utf8 = new(false);

    // Even with a temporary index, Git could write a shared index under .git, start fsmonitor or run hooks.
    // Clean filters such as Git LFS can still write their own data under .git.
    private static readonly string[] _snapshotConfig =
        ["-c", "core.splitIndex=false", "-c", "core.fsmonitor=false", "-c", "core.hooksPath=/dev/null"];

    private static string ObjectStorePath(string sessionFolder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionFolder);

        return Path.GetFullPath(Path.Combine(sessionFolder, _ObjectStoreName));
    }

    public static async Task<SnapshotResult> CheckAsync(string projectRoot, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        var (status, _) = await LocateAsync(projectRoot, _gitTimeout, cancellationToken);

        return status.Status == SnapshotStatus.Ok ? SnapshotResult.Ok(string.Empty) : status;
    }

    public static async Task<SnapshotResult> CaptureAsync(string projectRoot, string sessionFolder, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        var store = ObjectStorePath(sessionFolder);
        var timeout = _gitTimeout;
        var (status, repository) = await LocateAsync(projectRoot, timeout, cancellationToken);

        if (repository == null)
        {
            return status;
        }

        return await WithSnapshotAsync(
            projectRoot,
            store,
            repository,
            (_, tree) => Task.FromResult(SnapshotResult.Ok(tree)),
            timeout,
            cancellationToken);
    }

    // Avoid running configured diff drivers or recursing into submodules. A caching textconv driver can
    // write notes and reflogs under .git even when snapshot objects live elsewhere.
    public static async Task<SnapshotResult> DiffAsync(string projectRoot, string sessionFolder, string baselineTree, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(baselineTree);
        var store = ObjectStorePath(sessionFolder);
        var timeout = _gitTimeout;
        var (status, repository) = await LocateAsync(projectRoot, timeout, cancellationToken);

        if (repository == null)
        {
            return status;
        }

        return await WithSnapshotAsync(
            projectRoot,
            store,
            repository,
            async (environment, current) =>
            {
                var run = await RunGitAsync(
                    projectRoot,
                    "diff",
                    [
                        "--no-pager", "diff", "--no-color", "--no-ext-diff", "--no-textconv", "--submodule=short",
                        baselineTree, current
                    ],
                    environment,
                    timeout,
                    cancellationToken);

                return run.ExitCode == 0 ? SnapshotResult.Ok(run.Stdout) : FailureOf(run, "diff");
            },
            timeout,
            cancellationToken);
    }

    public static async Task<SnapshotResult> ChangedFilesAsync(string projectRoot, string sessionFolder, string baselineTree, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(baselineTree);
        var store = ObjectStorePath(sessionFolder);
        var timeout = _gitTimeout;
        var (status, repository) = await LocateAsync(projectRoot, timeout, cancellationToken);

        if (repository == null)
        {
            return status;
        }

        return await WithSnapshotAsync(
            projectRoot,
            store,
            repository,
            async (environment, current) =>
            {
                var run = await RunGitAsync(
                    projectRoot,
                    "diff",
                    ["--no-pager", "diff", "--name-status", "--no-renames", "-z", baselineTree, current],
                    environment,
                    timeout,
                    cancellationToken);

                if (run.ExitCode != 0)
                {
                    return FailureOf(run, "diff");
                }

                // -z protects paths containing newlines; --no-renames keeps each record to one status and one path.
                var fields = run.Stdout.Split('\0');
                var lines = new List<string>();
                for (var i = 0; i + 1 < fields.Length; i += 2)
                {
                    if (fields[i].Length == 0)
                    {
                        break;
                    }

                    lines.Add(fields[i] + " " + DisplayPath(fields[i + 1]));
                }

                return SnapshotResult.Ok(string.Join('\n', lines));
            },
            timeout,
            cancellationToken);
    }

    private static string DisplayPath(string path)
    {
        return path.Any(c => c < ' ' || c is '\u007f' or '"' or '\\') ? QuoteC(path) : path;
    }

    public static IReadOnlyList<string> DisplayLines(string diffText)
    {
        ArgumentNullException.ThrowIfNull(diffText);
        var lines = new List<string>();
        var start = 0;
        while (start < diffText.Length)
        {
            var newline = diffText.IndexOf('\n', start);
            var line = newline < 0 ? diffText.AsSpan(start) : diffText.AsSpan(start, newline - start);

            // Otherwise a CRLF line ending would show up as a sanitized control character.
            if (line.EndsWith('\r'))
            {
                line = line[..^1];
            }

            lines.Add(UnifiedDiff.Shown(string.Empty, line));

            if (newline < 0)
            {
                break;
            }

            start = newline + 1;
        }

        return lines;
    }

    private static async Task<GitLocation> LocateAsync(string projectRoot, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var run = await RunGitAsync(
            projectRoot,
            "rev-parse",
            ["rev-parse", "--is-inside-work-tree", "--git-path", "index", "--git-path", "objects"],
            null,
            timeout,
            cancellationToken);

        if (run.Failure != null)
        {
            return new GitLocation(SnapshotResult.Failed(run.Failure), null);
        }

        if (run.ExitCode != 0)
        {
            return new GitLocation(SnapshotResult.NotGit, null);
        }

        var lines = run.Stdout.Split('\n').Select(line => line.TrimEnd('\r')).ToArray();

        if (lines.Length < 3 || lines[0] != "true")
        {
            return new GitLocation(SnapshotResult.NotGit, null);
        }

        if (lines[1].Length == 0 || lines[2].Length == 0)
        {
            return new GitLocation(SnapshotResult.Failed("unexpected git rev-parse output"), null);
        }

        var repository = new Repository(Path.GetFullPath(lines[1], projectRoot), Path.GetFullPath(lines[2], projectRoot));

        return new GitLocation(SnapshotResult.Ok(string.Empty), repository);
    }

    // A private index protects staged changes. Using the repository as an alternate object store lets
    // Git reuse existing objects while writing new ones only to the session folder.
    private static async Task<SnapshotResult> WithSnapshotAsync(
        string projectRoot,
        string store,
        Repository repository,
        Func<IReadOnlyDictionary<string, string>, string, Task<SnapshotResult>> then,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var index = Path.Combine(Path.GetTempPath(), "codeninja-index-" + Guid.NewGuid().ToString("N"));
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
            var add = await RunGitAsync(projectRoot, "add", [.. _snapshotConfig, "add", "-A", "--ignore-errors"], environment, timeout, cancellationToken);

            if (add.Failure != null || add.ExitCode is not (0 or 1))
            {
                return FailureOf(add, "add");
            }

            var write = await RunGitAsync(projectRoot, "write-tree", [.. _snapshotConfig, "write-tree"], environment, timeout, cancellationToken);

            if (write.ExitCode != 0)
            {
                return FailureOf(write, "write-tree");
            }

            var tree = write.Stdout.Trim();

            if (!SessionStore.IsTreeId(tree))
            {
                return SnapshotResult.Failed("unexpected git write-tree output");
            }

            return await then(environment, tree);
        }
        finally
        {
            TryDelete(index);
            TryDelete(index + ".lock");
        }
    }

    // Git honors C quotes in GIT_ALTERNATE_OBJECT_DIRECTORIES, so a path separator can't split an entry.
    private static string QuoteC(string path)
    {
        var builder = new StringBuilder(path.Length + 2).Append('"');
        foreach (var c in path)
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

    private static SnapshotResult FailureOf(GitRun run, string command)
    {
        return SnapshotResult.Failed(run.Failure
                                     ?? (FirstLine(run.Stderr) is { Length: > 0 } line
                                         ? line
                                         : $"git {command} exited with code {run.ExitCode.ToString(CultureInfo.InvariantCulture)}"));
    }

    private static string FirstLine(string text)
    {
        return text.Split('\n').Select(line => line.Trim()).FirstOrDefault(line => line.Length > 0) ?? string.Empty;
    }

    private static async Task<GitRun> RunGitAsync(
        string projectRoot,
        string command,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string>? environment,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        try
        {
            // Resolve Git inside the try so a missing executable counts as a startup failure.
            var start = new ProcessStartInfo(ExecutablePaths.Require(ExecutablePaths.Git))
            {
                WorkingDirectory = projectRoot,
                StandardOutputEncoding = _utf8,
                StandardErrorEncoding = _utf8
            };

            foreach (var argument in arguments)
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

            // A diff is read whole: /diff pages it, and the snapshot steps need every byte.
            var run = await ProcessRunner.RunAsync(start, new ProcessRunOptions(timeout, int.MaxValue), cancellationToken);

            return run.TimedOut
                ? new GitRun(-1, string.Empty, string.Empty, $"git {command} timed out after {timeout.TotalSeconds.ToString(CultureInfo.InvariantCulture)} s")
                : new GitRun(run.ExitCode!.Value, run.StandardOutput, run.StandardError);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            return new GitRun(-1, string.Empty, string.Empty, "cannot run git: " + FirstLine(ex.Message));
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

    private sealed record GitRun(int ExitCode, string Stdout, string Stderr, string? Failure = null);

    private sealed record Repository(string IndexPath, string ObjectsPath);

    private sealed record GitLocation(SnapshotResult Status, Repository? Repository);
}
