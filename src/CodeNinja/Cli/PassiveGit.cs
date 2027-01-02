using System.Diagnostics;

namespace CodeNinja.Cli;

// A temporary index alone is insufficient: git add and git status can invoke arbitrary clean/process
// filters via attributes. Give operations that inspect file contents an entirely private Git directory.
// There is no repository config, template, hook, filter, remote or global/system config in this view.
internal sealed class PassiveGit : IDisposable
{
    private readonly DirectoryInfo _metadata = Directory.CreateTempSubdirectory("codeninja-git-");
    private string GitDir => _metadata.FullName;

    public static ProcessStartInfo Start(string root, bool pinRoot = false)
    {
        // GIT_CONFIG_GLOBAL does not disable Git's implicit $XDG_CONFIG_HOME/git/{ignore,attributes}.
        var empty = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
        var start = new ProcessStartInfo(ExecutablePaths.Require(ExecutablePaths.Git))
        {
            WorkingDirectory = root,
            ArgumentList =
            {
                "--no-pager", "--no-optional-locks", "-c", "core.hooksPath=/dev/null", "-c", "core.fsmonitor=false",
                "-c", $"core.excludesFile={empty}", "-c", $"core.attributesFile={empty}"
            }
        };
        // A loose object under a session's path-derived folder can exceed MAX_PATH. Otherwise
        // `git add --ignore-errors` can silently leave an edit out of the private index.
        if (OperatingSystem.IsWindows())
        {
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add("core.longpaths=true");
        }

        foreach (var key in start.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
        {
            start.Environment.Remove(key);
        }

        // Git accepts a linked worktree's gitfile here. A missing or invalid marker must not trigger upward discovery.
        if (pinRoot) start.Environment["GIT_DIR"] = Path.Combine(root, ".git");
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        start.Environment["GIT_CONFIG_GLOBAL"] = empty;
        start.Environment["GIT_ATTR_NOSYSTEM"] = "1";
        start.Environment["GIT_NO_LAZY_FETCH"] = "1";
        start.Environment["GIT_ALLOW_PROTOCOL"] = "";
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        return start;
    }

    private void Initialize()
    {
        Directory.CreateDirectory(Path.Combine(GitDir, "refs"));
        Directory.CreateDirectory(Path.Combine(GitDir, "objects"));
        File.WriteAllText(Path.Combine(GitDir, "HEAD"), "ref: refs/heads/snapshot\n");
    }

    // No index: ignore rules also protect tracked files. Never import config or attributes.
    internal void PrepareIgnore(string common)
    {
        Initialize();
        CopyExcludes(common);
    }

    internal void CopyExcludes(string common)
    {
        var info = Path.Combine(common, "info");
        if (TurnNode.Inspect(info) is { Directory: false }) throw new IOException("Unsafe Git info directory.");
        var exclude = Path.Combine(info, "exclude");
        if (TurnNode.Inspect(exclude) is not { } entry) return;
        if (!entry.Regular || entry.Size > 1_048_576) throw new IOException("Unsafe Git exclude file.");
        Directory.CreateDirectory(Path.Combine(GitDir, "info"));
        File.Copy(exclude, Path.Combine(GitDir, "info", "exclude"));
    }

    internal async Task<HashSet<string>> IgnoredAsync(string root, IEnumerable<string> paths, CancellationToken cancellationToken)
    {
        var start = Start(root);
        start.Environment["GIT_DIR"] = GitDir;
        start.Environment["GIT_WORK_TREE"] = root;
        foreach (var arg in new[] { "check-ignore", "--no-index", "--stdin", "-z" }) start.ArgumentList.Add(arg);
        var input = string.Join('\0', paths);
        if (input.Length == 0) return [];
        var run = await ProcessRunner.RunAsync(start, new ProcessRunOptions(TimeSpan.FromSeconds(30), input.Length + 1,
            StandardInput: System.Text.Encoding.UTF8.GetBytes(input + '\0')), cancellationToken);
        if (run.ExitCode is not (0 or 1) || run.StdoutCapped || run.StandardError.Length != 0 ||
            (run.ExitCode == 0 ? !run.StandardOutput.EndsWith('\0') : run.StandardOutput.Length != 0))
        {
            throw new IOException("Cannot verify Git ignore rules.");
        }
        return run.StandardOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
    }

    // A periodically refreshed pane must not stream an unbounded or special file, or wait for a whole copy to cancel.
    internal async Task CopyPaneIndexAsync(string index, CancellationToken cancellationToken)
    {
        if (TurnNode.Inspect(index) is not { } entry) return;
        if (!entry.Regular || entry.Size > 16 * 1024 * 1024) throw new IOException("Unsafe or oversized Git index.");

        await using var source = new FileStream(index, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 4096, useAsync: true);
        await using var target = new FileStream(Path.Combine(GitDir, "index"), FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true);
        var buffer = new byte[64 * 1024];
        for (var remaining = entry.Size; remaining > 0; remaining -= buffer.Length)
        {
            var chunk = buffer.AsMemory(0, (int)Math.Min(remaining, buffer.Length));
            await source.ReadExactlyAsync(chunk, cancellationToken);
            await target.WriteAsync(chunk, cancellationToken);
        }
        if (source.Length != entry.Size) throw new IOException("Git index changed while copying.");
    }

    public Dictionary<string, string> Prepare(string root, string? index, string objects, string format, string? store = null)
    {
        Initialize();
        if (format == "sha256")
        {
            File.WriteAllText(Path.Combine(GitDir, "config"), "[core]\nrepositoryformatversion = 1\n[extensions]\nobjectformat = sha256\n");
        }

        if (File.Exists(index))
        {
            File.Copy(index, Path.Combine(GitDir, "index"));
        }

        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["GIT_DIR"] = GitDir,
            ["GIT_WORK_TREE"] = root,
            ["GIT_OBJECT_DIRECTORY"] = store ?? Path.Combine(GitDir, "objects"),
            ["GIT_ALTERNATE_OBJECT_DIRECTORIES"] = WorkingTreeSnapshots.QuoteC(objects)
        };
    }

    // Reconstruct just HEAD for a status request. Never copy or follow refs or include paths supplied
    // by the checkout. The branch name goes in a file's contents, not a path or command line.
    private async Task<string> PrepareHeadAsync(string root, GitStatusPurpose purpose, ProcessRunOptions options, CancellationToken cancellationToken)
    {
        const string prefix = "refs/heads/";
        var pane = purpose == GitStatusPurpose.StatusPane;
        if (pane) options = options with { MaxCapturedChars = 16_384 };
        var branch = Start(root, pinRoot: pane);
        branch.ArgumentList.Add("symbolic-ref");
        branch.ArgumentList.Add("--quiet");
        branch.ArgumentList.Add("HEAD");
        var symbol = await ProcessRunner.RunAsync(branch, options, cancellationToken);
        var name = symbol.StandardOutput.TrimEnd('\r', '\n');
        var attached = symbol.ExitCode == 0 && !symbol.StdoutCapped && name.StartsWith(prefix, StringComparison.Ordinal)
                       && name.Length > prefix.Length && !name.Any(char.IsControl);
        if (!attached && symbol.ExitCode != 1)
        {
            throw new IOException("Git branch is not available");
        }

        var head = Start(root, pinRoot: pane);
        head.ArgumentList.Add("rev-parse");
        head.ArgumentList.Add("--verify");
        head.ArgumentList.Add("--quiet");
        head.ArgumentList.Add("HEAD");
        var commit = await ProcessRunner.RunAsync(head, options, cancellationToken);
        var hash = commit.StandardOutput.Trim();
        var hasHead = commit.ExitCode == 0 && !commit.StdoutCapped && hash.Length is 40 or 64 && hash.All(char.IsAsciiHexDigit);
        // A missing commit on a named branch is normal before the first commit, but never enough to authorize cleanup.
        if (!hasHead && (purpose == GitStatusPurpose.WorktreeCleanup || !attached || commit.ExitCode != 1))
        {
            throw new IOException("Git HEAD is not available");
        }

        File.WriteAllText(Path.Combine(GitDir, "HEAD"), (attached ? "ref: " + name : hash) + "\n");
        if (attached && hasHead)
        {
            File.WriteAllText(Path.Combine(GitDir, "packed-refs"), $"{hash} {name}\n");
        }

        return attached ? name[prefix.Length..] : "detached@" + hash[..7];
    }

    internal static ProcessStartInfo StartInView(string root, IReadOnlyDictionary<string, string> environment, params ReadOnlySpan<string> arguments)
    {
        var start = Start(root);
        foreach (var (key, value) in environment) start.Environment[key] = value;
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        return start;
    }

    public async Task<(string Branch, ProcessRunResult Run)> StatusAsync(
        string root,
        IReadOnlyDictionary<string, string> environment,
        GitStatusPurpose purpose,
        ProcessRunOptions options,
        CancellationToken cancellationToken)
    {
        var branch = await PrepareHeadAsync(root, purpose, options, cancellationToken);
        var porcelain = purpose != GitStatusPurpose.ChildContext;
        var status = StartInView(root, environment, "status", "--ignore-submodules=all", porcelain ? "--porcelain" : "--short", porcelain ? "--untracked-files=all" : "--branch");
        return (branch, await ProcessRunner.RunAsync(status, options, cancellationToken));
    }

    public void Dispose()
    {
        try
        {
            _metadata.Delete(recursive: true);
        }
        catch (Exception ex) when (AtomicFile.IsFileSystemFailure(ex))
        {
            // Every view has a unique directory. Cleanup must not mask cancellation.
        }
    }
}
