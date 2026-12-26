using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using CodeNinja.Session;

namespace CodeNinja.Cli;

// Keep worktrees outside the repository so the main checkout's status, repo map and /diff exclude them.
internal sealed partial class WorktreeSession
{
    private const string _LockFileName = "codeninja.lock";

    // Cleanup needs its own timeout because the action's token may already be canceled.
    private static readonly TimeSpan _leaveTimeout = TimeSpan.FromSeconds(30);

    private readonly string _repositoryRoot;

    private readonly string _name;
    private readonly string _path;

    // A new worktree can reuse an existing branch. Only delete what this run created.
    private readonly bool _created;

    private readonly bool _createdBranch;

    private string? _startCommit;
    private string? _lockPath;
    private FileStream? _lock;

    private WorktreeSession(
        string repositoryRoot,
        string name,
        string path,
        bool created,
        bool createdBranch)
    {
        _repositoryRoot = repositoryRoot;
        _name = name;
        _path = path;
        _created = created;
        _createdBranch = createdBranch;
    }

    public string ProjectRoot { get; private set; } = string.Empty;

    public string Name => _name;

    // The name must work as both a folder name and a Git branch name.
    public static bool IsValidName(string name)
    {
        return ValidName().IsMatch(name) && !name.Contains("..", StringComparison.Ordinal)
                                         && !name.EndsWith(".lock", StringComparison.Ordinal);
    }

    public static string InvalidNameLine(string name)
    {
        return DisplayText.Safe($"invalid worktree name '{name}': use 1-64 letters, digits, '.', '_' or '-', starting and ending with a letter or digit");
    }

    public static async Task<WorktreeEntry> EnterAsync(
        string repositoryRoot,
        string name,
        ProjectRootResolver projectRoots,
        TextWriter stderr,
        CancellationToken cancellationToken,
        Func<string, bool> trustedTarget)
    {
        ArgumentNullException.ThrowIfNull(projectRoots);
        var common = await RunGitAsync(repositoryRoot, ["rev-parse", "--path-format=absolute", "--git-common-dir"], cancellationToken);
        if (common.Failure != null || FirstLine(common.Stdout) is not { Length: > 0 } commonDir)
        {
            return WorktreeEntry.Failed("--worktree needs a git repository");
        }

        // git before 2.31 echoes the unknown --path-format option instead of failing.
        if (!Path.IsPathFullyQualified(commonDir))
        {
            return WorktreeEntry.Failed("--worktree needs git 2.31 or later");
        }

        var path = SessionPaths.GetWorktreeFolder(commonDir, name);
        if (!trustedTarget(path) || new DirectoryInfo(path).LinkTarget is not null)
        {
            return WorktreeEntry.Failed("--worktree requires separate target trust (--trust-worktree) and a non-link target");
        }

        if (Path.Exists(path))
        {
            var existing = new WorktreeSession(repositoryRoot, name, path, created: false, createdBranch: false);

            return await existing.EnterExistingAsync(commonDir, projectRoots, stderr, cancellationToken);
        }

        var branchExists = (await RunGitAsync(repositoryRoot, ["show-ref", "--verify", "--quiet", "refs/heads/" + name], cancellationToken)).Failure == null;
        IReadOnlyList<string> addArguments = branchExists
            ? ["worktree", "add", "--quiet", path, name]
            : ["worktree", "add", "--quiet", "-b", name, path, "HEAD"];
        var add = await RunGitAsync(repositoryRoot, addArguments, cancellationToken);
        if (add.Failure != null)
        {
            return WorktreeEntry.Failed($"cannot create worktree '{name}': {add.Failure}");
        }

        Write(stderr, branchExists ? $"worktree: created {path} on branch {name}" : $"worktree: created {path} on new branch {name}");

        var created = new WorktreeSession(repositoryRoot, name, path, created: true, createdBranch: !branchExists);

        return await created.EnterCreatedAsync(commonDir, projectRoots, stderr, cancellationToken);
    }

    private async Task<WorktreeEntry> EnterExistingAsync(string commonDir, ProjectRootResolver projectRoots, TextWriter stderr, CancellationToken cancellationToken)
    {
        if ((await OpenAsync(commonDir, projectRoots, cancellationToken) ?? Lock()) is { } error)
        {
            return WorktreeEntry.Failed(error);
        }

        Write(stderr, $"worktree: using {_path}");

        return WorktreeEntry.Entered(this);
    }

    // A lock failure can mean another session already owns the new worktree. Don't remove it in that case.
    private async Task<WorktreeEntry> EnterCreatedAsync(string commonDir, ProjectRootResolver projectRoots, TextWriter stderr, CancellationToken cancellationToken)
    {
        string? openError;
        try
        {
            openError = await OpenAsync(commonDir, projectRoots, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            await LeaveAsync(stderr);
            throw;
        }

        if (openError != null)
        {
            await LeaveAsync(stderr);
            return WorktreeEntry.Failed(openError);
        }

        return Lock() is { } lockError ? WorktreeEntry.Failed(lockError) : WorktreeEntry.Entered(this);
    }

    // Hold the lock through the cleanup checks so another session can't start while we decide whether to remove the worktree.
    public async Task LeaveAsync(TextWriter stderr)
    {
        if (!_created)
        {
            ReleaseLock();
            Write(stderr, $"worktree: kept {_path}");

            return;
        }

        using var timeout = new CancellationTokenSource(_leaveTimeout);
        Removal removal;
        try
        {
            removal = await RemoveIfUnchangedAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            removal = Removal.Kept($"git did not finish within {_leaveTimeout.TotalSeconds.ToString(CultureInfo.InvariantCulture)} s");
        }
        finally
        {
            ReleaseLock();
        }

        Write(stderr, removal switch
        {
            { Removed: true, Reason: { } reason } => $"worktree: removed {_path} (no changes); kept branch {_name} ({reason})",
            { Removed: true } => $"worktree: removed {_path} (no changes)",
            { Reason: { } reason } => $"worktree: kept {_path} ({reason})",
            _ => $"worktree: kept {_path}"
        });
    }

    private async Task<string?> OpenAsync(string commonDir, ProjectRootResolver projectRoots, CancellationToken cancellationToken)
    {
        var notWorktree = $"cannot use worktree '{_name}': {_path} is not a worktree of this repository";
        if (!File.Exists(Path.Combine(_path, ".git")))
        {
            return notWorktree;
        }

        var dirs = await RunGitAsync(_path, ["rev-parse", "--path-format=absolute", "--git-common-dir", "--git-dir"], cancellationToken);
        var lines = dirs.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (dirs.Failure != null || lines.Length != 2 || !SamePath(lines[0], commonDir))
        {
            return notWorktree;
        }

        if (_created)
        {
            var head = await RunGitAsync(_path, ["rev-parse", "--verify", "HEAD"], cancellationToken);
            if (head.Failure != null)
            {
                return $"cannot use worktree '{_name}': {head.Failure}";
            }

            _startCommit = FirstLine(head.Stdout);
        }

        _lockPath = Path.Combine(lines[1], _LockFileName);
        // Use the same root as a later run started inside this worktree so both find the same sessions.
        ProjectRoot = await projectRoots.ResolveProjectRootAsync(_path, cancellationToken);

        return null;
    }

    private string? Lock()
    {
        try
        {
            _lock = new FileStream(_lockPath!, new FileStreamOptions
            {
                Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None,
                Options = FileOptions.DeleteOnClose
            });

            return null;
        }
        catch (IOException ex) when (ex is not FileNotFoundException and not DirectoryNotFoundException and not PathTooLongException)
        {
            return $"cannot use worktree '{_name}': another CodeNinja session is using it";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"cannot use worktree '{_name}': cannot lock {_lockPath}: {FirstLine(ex.Message)}";
        }
    }

    private void ReleaseLock()
    {
        _lock?.Dispose();
        _lock = null;
    }

    // A failed first write can leave an empty file with no chat to preserve.
    private bool HoldsSessionChat()
    {
        try
        {
            var folder = SessionChat.FolderFor(ProjectRoot.Length > 0 ? ProjectRoot : _path);

            return Directory.Exists(folder) && Directory.EnumerateFiles(folder, "*.jsonl").Any(file => new FileInfo(file).Length > 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An unreadable folder may hold a chat: keep the worktree.
            return true;
        }
    }

    private async Task<Removal> RemoveIfUnchangedAsync(CancellationToken cancellationToken)
    {
        if (_startCommit == null)
        {
            return Removal.Kept("its start commit is unknown");
        }

        // The chat folder ignores itself (.gitignore *), so git status cannot see a session chat.
        if (HoldsSessionChat())
        {
            return Removal.Kept("it holds a session chat");
        }

        try
        {
            var status = await WorkingTreeSnapshots.StatusAsync(_path, porcelain: true, new ProcessRunOptions(_leaveTimeout), cancellationToken);
            if (status.ExitCode != 0 || status.StdoutCapped || status.StandardOutput.Length > 0)
            {
                return Removal.Kept(null);
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException || AtomicFile.IsFileSystemFailure(ex))
        {
            return Removal.Kept(FirstLine(ex.Message));
        }

        var head = await RunGitAsync(_path, ["rev-parse", "--verify", "HEAD"], cancellationToken);
        if (head.Failure != null)
        {
            return Removal.Kept(head.Failure);
        }

        if (FirstLine(head.Stdout) != _startCommit)
        {
            return Removal.Kept(null);
        }

        ReleaseLock();
        var remove = await RunGitAsync(_repositoryRoot, ["worktree", "remove", _path], cancellationToken);
        if (remove.Failure != null)
        {
            return Removal.Kept(remove.Failure);
        }

        if (!_createdBranch)
        {
            return new Removal(Removed: true, Reason: null);
        }

        // The branch could advance after the HEAD check. Have Git compare and delete it atomically.
        var delete = await RunGitAsync(_repositoryRoot, ["update-ref", "-d", "refs/heads/" + _name, _startCommit], cancellationToken);

        return new Removal(Removed: true, Reason: delete.Failure);
    }

    private static bool SamePath(string a, string b)
    {
        return string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), StringComparison.Ordinal);
    }

    private static void Write(TextWriter stderr, string line)
    {
        stderr.WriteLine(DisplayText.Safe(line));
    }

    private static string FirstLine(string text)
    {
        return text.Split('\n').Select(line => line.Trim()).FirstOrDefault(line => line.Length > 0) ?? string.Empty;
    }

    private static async Task<GitRun> RunGitAsync(string directory, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        try
        {
            // Resolve Git inside the try so a missing executable counts as a startup failure.
            var start = new ProcessStartInfo(ExecutablePaths.Require(ExecutablePaths.Git)) { WorkingDirectory = directory };
            foreach (var argument in arguments)
            {
                start.ArgumentList.Add(argument);
            }

            var run = await ProcessRunner.RunAsync(start, new ProcessRunOptions(), cancellationToken);
            var exitCode = run.ExitCode!.Value;
            if (exitCode == 0)
            {
                return new GitRun(run.StandardOutput, null);
            }

            return new GitRun(run.StandardOutput, FirstLine(run.StandardError) is { Length: > 0 } line
                ? line
                : $"git {arguments[0]} exited with code {exitCode.ToString(CultureInfo.InvariantCulture)}");
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            return new GitRun(string.Empty, "cannot run git: " + FirstLine(ex.Message));
        }
    }

    [GeneratedRegex(@"^[A-Za-z0-9](?:[A-Za-z0-9._-]{0,62}[A-Za-z0-9])?\z")]
    private static partial Regex ValidName();

    private sealed record GitRun(string Stdout, string? Failure);

    // Branch deletion can fail after the worktree is gone. In that case Reason refers to the branch.
    private sealed record Removal(bool Removed, string? Reason)
    {
        public static Removal Kept(string? reason)
        {
            return new Removal(Removed: false, Reason: reason);
        }
    }
}
