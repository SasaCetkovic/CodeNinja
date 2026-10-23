using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using CodeNinja.Session;

namespace CodeNinja.Cli;

/// <summary>
///     The git worktree a session runs in (<c>--worktree &lt;name&gt;</c>). The worktree lives outside the repository,
///     at <see cref="SessionPaths.GetWorktreeFolder" /> for the repository's common dir, so the main checkout's status,
///     file listing, repo map and <c>/diff</c> snapshot never see it. Entering reuses that folder when it is a worktree of
///     the same repository, else adds it on the branch <c>&lt;name&gt;</c>, creating the branch at <c>HEAD</c> when it
///     does not exist. The session's project root is the worktree's top level as <see cref="ProjectRootResolver" /> gives
///     it, so a later <c>codeninja</c> run inside the worktree finds the same sessions. While the session runs it holds
///     an exclusive lock on <c>codeninja.lock</c> in the worktree's git dir, until leaving releases it. Leaving removes
///     the worktree, and the branch when this run created it, only when this run created the worktree, and it has no
///     changes: an empty <c>git status</c>, untracked files included, and <c>HEAD</c> still at the commit it started at.
/// </summary>
/// <remarks>
///     Git runs with an argument list and stdin closed, with no timeout: entering honours the action's token, and leaving
///     has its own <see cref="_leaveTimeout" />. Nothing runs with <c>--force</c>, nothing is pruned, and the process's
///     current directory never changes. Every line goes to stderr through <see cref="DisplayText.Safe" />.
/// </remarks>
internal sealed partial class WorktreeSession
{
    private const string _LockFileName = "codeninja.lock";

    /// <summary>How long leaving may take in all; it runs after the session ended, so the action's token may be canceled.</summary>
    private static readonly TimeSpan _leaveTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Git runs here: the project root resolved before the worktree was entered.</summary>
    private readonly string _repositoryRoot;

    private readonly string _name;
    private readonly string _path;

    /// <summary>This run added the worktree, so leaving may remove it.</summary>
    private readonly bool _created;

    /// <summary>This run also created the branch, so removing the worktree deletes it too.</summary>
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

    /// <summary>The session's project root: the worktree's top level.</summary>
    public string ProjectRoot { get; private set; } = string.Empty;

    /// <summary>The worktree's name, as <c>--worktree</c> gave it: its folder's and its branch's.</summary>
    public string Name => _name;

    /// <summary>
    ///     Whether <paramref name="name" /> is a worktree name: 1-64 letters, digits, '.', '_' or '-', starting and ending
    ///     with a letter or digit, without <c>..</c> and not ending in <c>.lock</c>, so it is both a folder name and a
    ///     branch name.
    /// </summary>
    public static bool IsValidName(string name)
    {
        return ValidName().IsMatch(name) && !name.Contains("..", StringComparison.Ordinal)
                                         && !name.EndsWith(".lock", StringComparison.Ordinal);
    }

    /// <summary>The usage error line for a name <see cref="IsValidName" /> rejects.</summary>
    public static string InvalidNameLine(string name)
    {
        return DisplayText.Safe($"invalid worktree name '{name}': use 1-64 letters, digits, '.', '_' or '-', starting and ending with a letter or digit");
    }

    /// <summary>
    ///     Enters the worktree <paramref name="name" /> of the repository at <paramref name="repositoryRoot" />, writing
    ///     <c>worktree: created …</c> or <c>worktree: using …</c> to <paramref name="stderr" />.
    /// </summary>
    /// <param name="projectRoots">Gives the worktree's project root: its top level.</param>
    /// <returns>The entered worktree, which holds its lock until <see cref="LeaveAsync" />; or the exit code 2 line.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken" /> was canceled.</exception>
    public static async Task<WorktreeEntry> EnterAsync(
        string repositoryRoot,
        string name,
        ProjectRootResolver projectRoots,
        TextWriter stderr,
        CancellationToken cancellationToken)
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

    /// <summary>Enters a worktree folder that already exists: it must be a worktree of this repository, and free.</summary>
    private async Task<WorktreeEntry> EnterExistingAsync(string commonDir, ProjectRootResolver projectRoots, TextWriter stderr, CancellationToken cancellationToken)
    {
        if ((await OpenAsync(commonDir, projectRoots, cancellationToken) ?? Lock()) is { } error)
        {
            return WorktreeEntry.Failed(error);
        }

        Write(stderr, $"worktree: using {_path}");

        return WorktreeEntry.Entered(this);
    }

    /// <summary>
    ///     Enters the worktree this run just added. From here on the worktree is this run's: a failure before the lock is
    ///     taken leaves it as leaving would. A lock another session holds means that session uses it now, so it is left
    ///     alone.
    /// </summary>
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

    /// <summary>
    ///     Leaves the worktree: removes the worktree (and the branch this run created) when this run created it and it
    ///     has no changes, and writes what happened to <paramref name="stderr" />. The lock is held through the checks, so
    ///     no other session starts in a worktree about to be removed, and released just before the removal (at once for a
    ///     worktree this run did not create). A git failure keeps the worktree and is reported in the line; nothing here
    ///     throws for it.
    /// </summary>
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

    /// <summary>
    ///     Checks that the folder is a worktree of the repository whose common dir is <paramref name="commonDir" />, and
    ///     reads its git dir, its start commit (for a worktree this run created) and its project root.
    /// </summary>
    /// <returns>Null, or the exit code 2 line.</returns>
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
        ProjectRoot = await projectRoots.ResolveProjectRootAsync(_path, cancellationToken);

        return null;
    }

    /// <summary>Takes the worktree's lock; null, or the exit code 2 line.</summary>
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

    /// <summary>
    ///     Whether the worktree's <c>.codeninja/chats/</c> holds a <c>.jsonl</c> file that is not empty: a session chat, which
    ///     is kept. An empty one is what a failed first write leaves.
    /// </summary>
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

    /// <summary>The cleanup rule of <see cref="LeaveAsync" /> for a worktree this run created.</summary>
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

        var status = await RunGitAsync(_path, ["status", "--porcelain", "--untracked-files=all"], cancellationToken);
        if (status.Failure != null)
        {
            return Removal.Kept(status.Failure);
        }

        if (status.Stdout.Length > 0)
        {
            return Removal.Kept(null);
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

        // Deletes the branch only while it still points at the start commit, atomically.
        var delete = await RunGitAsync(_repositoryRoot, ["update-ref", "-d", "refs/heads/" + _name, _startCommit], cancellationToken);

        return new Removal(Removed: true, Reason: delete.Failure);
    }

    private static bool SamePath(string a, string b)
    {
        return string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), StringComparison.Ordinal);
    }

    /// <summary>Writes <paramref name="line" /> to <paramref name="stderr" /> through <see cref="DisplayText.Safe" />.</summary>
    private static void Write(TextWriter stderr, string line)
    {
        stderr.WriteLine(DisplayText.Safe(line));
    }

    /// <summary>The first line of <paramref name="text" /> that is not blank, trimmed; empty when there is none.</summary>
    private static string FirstLine(string text)
    {
        return text.Split('\n').Select(line => line.Trim()).FirstOrDefault(line => line.Length > 0) ?? string.Empty;
    }

    /// <summary>
    ///     Runs git in <paramref name="directory" /> until it exits. <see cref="GitRun.Failure" /> is null on exit code 0,
    ///     else why git did not run, its first stderr line, or its exit code.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken" /> was canceled; git was killed.</exception>
    private static async Task<GitRun> RunGitAsync(string directory, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        try
        {
            // Inside the try: a git that is not on PATH did not run, like one that cannot start.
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

    /// <param name="Removed">The worktree was removed.</param>
    /// <param name="Reason">
    ///     Why the worktree was kept despite having no changes, or, when it was removed, why its branch was kept; null when
    ///     it was kept for its changes, or removed with its branch.
    /// </param>
    private sealed record Removal(bool Removed, string? Reason)
    {
        public static Removal Kept(string? reason)
        {
            return new Removal(Removed: false, Reason: reason);
        }
    }
}
