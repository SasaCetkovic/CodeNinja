using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace CodeNinja.Cli;

/// <summary>
///     The outcome of one tmux command: whether it succeeded, its stdout, and, for a failure, why: the first line of its
///     stderr, or the reason it did not finish (a timeout, a tmux that could not start).
/// </summary>
public sealed record TmuxResult(bool Succeeded, string Output, string? Error)
{
    /// <summary>A command that exited with code 0 and printed <paramref name="output" />.</summary>
    public static TmuxResult Success(string output = "")
    {
        return new TmuxResult(true, output, null);
    }

    /// <summary>A command that failed for <paramref name="error" />.</summary>
    public static TmuxResult Failure(string error)
    {
        return new TmuxResult(false, string.Empty, error);
    }
}

/// <summary>
///     Runs one tmux command for the sub-agent panes: an argument list after the executable (<c>split-window …</c>,
///     <c>list-panes …</c>, <c>select-pane …</c>, <c>kill-pane …</c>, and for an interactive claude child's pane
///     <c>load-buffer …</c>, <c>paste-buffer …</c>, <c>send-keys …</c>, <c>capture-pane …</c> and <c>display-message …</c>),
///     never through a shell.
/// </summary>
public interface ITmuxRunner
{
    /// <summary>
    ///     Runs <c>tmux &lt;arguments&gt;</c>. A failure (a non-zero exit, a timeout, a tmux that cannot start) is a
    ///     result; only a cancellation of <paramref name="cancellationToken" /> throws.
    /// </summary>
    Task<TmuxResult> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken);

    /// <summary>
    ///     Runs <c>tmux &lt;arguments&gt;</c> with <paramref name="standardInput" /> as its stdin, as <c>load-buffer -</c>
    ///     reads it, with the same failure rules. A runner that does not implement it throws
    ///     <see cref="NotSupportedException" />, since the command would read no input.
    /// </summary>
    Task<TmuxResult> RunAsync(IReadOnlyList<string> arguments, string standardInput, CancellationToken cancellationToken)
    {
        throw new NotSupportedException("This tmux runner cannot pass standard input.");
    }
}

/// <summary>
///     The <c>tmux</c> executable as an <see cref="ITmuxRunner" />: each command runs as an argument list with stdin
///     closed, under <see cref="Timeout" />, after which its process tree is killed.
/// </summary>
internal sealed class TmuxProcessRunner(string executable) : ITmuxRunner
{
    /// <summary>How long one tmux command may run.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private const int _MaxCapturedChars = 16_384;

    public Task<TmuxResult> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        return RunWithInputAsync(arguments, null, cancellationToken);
    }

    public Task<TmuxResult> RunAsync(IReadOnlyList<string> arguments, string standardInput, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(standardInput);

        return RunWithInputAsync(arguments, standardInput, cancellationToken);
    }

    private async Task<TmuxResult> RunWithInputAsync(IReadOnlyList<string> arguments, string? standardInput, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        var start = new ProcessStartInfo(executable) { CreateNoWindow = true };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        var input = standardInput is null ? (ReadOnlyMemory<byte>?)null : ProcessRunner.Utf8NoBom.GetBytes(standardInput);
        ProcessRunResult run;
        try
        {
            run = await ProcessRunner.RunAsync(start, new ProcessRunOptions(Timeout, _MaxCapturedChars, StandardInput: input), cancellationToken);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return TmuxResult.Failure("cannot start tmux: " + DisplayText.OneLine(ex.Message));
        }

        if (run.TimedOut)
        {
            return TmuxResult.Failure($"timed out after {Timeout.TotalSeconds.ToString(CultureInfo.InvariantCulture)} s");
        }

        if (run.ExitCode != 0)
        {
            return TmuxResult.Failure(TmuxPanes.FirstLine(run.StandardError) ?? $"exited with code {run.ExitCode?.ToString(CultureInfo.InvariantCulture)}");
        }

        return TmuxResult.Success(run.StandardOutput);
    }
}

/// <summary>
///     One tmux command that failed: its subcommand (<c>split-window</c>, <c>list-panes</c>, <c>select-pane</c>,
///     <c>kill-pane</c>) and why.
/// </summary>
internal sealed record TmuxFailure(string Command, string Error);

/// <summary>
///     What <see cref="TmuxPanes.OpenAsync" /> opens a pane with: the child's feed file (in the session folder), the
///     pane's title, whether the pane shows reasoning, and the root its tool activity shows paths relative to.
/// </summary>
internal sealed record TmuxPaneRequest(string FeedPath, string Title, bool ReasoningVisible, string ProjectRoot);

/// <summary>The pane <see cref="TmuxPanes.OpenAsync" /> opened, null when none, and the tmux commands that failed on the way.</summary>
internal sealed record TmuxPaneOpening(TmuxPane? Pane, IReadOnlyList<TmuxFailure> Failures);

/// <summary>
///     What <see cref="TmuxPanes.OpenClaudeAsync" /> opens an interactive claude child's pane with: its title, the folder its
///     command starts in (<c>-c</c>), and the command (<c>env -u … claude …</c>), which runs in the pane itself.
/// </summary>
internal sealed record TmuxClaudeRequest(string Title, string WorkingDirectory, IReadOnlyList<string> Command);

/// <summary>The pane <see cref="TmuxPanes.OpenClaudeAsync" /> opened, null when none, and the tmux commands that failed on the way.</summary>
internal sealed record TmuxClaudeOpening(TmuxClaudePane? Pane, IReadOnlyList<TmuxFailure> Failures);

/// <summary>
///     What <see cref="TmuxPanes.OpenChatAsync" /> opens the chat pane with: its feed file, which the REPL appends the chat
///     to, and its inbox file, which the pane appends the lines typed in it to (both in the session folder).
/// </summary>
internal sealed record TmuxChatRequest(string FeedPath, string InboxPath);

/// <summary>The chat pane <see cref="TmuxPanes.OpenChatAsync" /> opened, null when none, and the tmux commands that failed.</summary>
internal sealed record TmuxChatOpening(TmuxChatPane? Pane, IReadOnlyList<TmuxFailure> Failures);

/// <summary>
///     What <see cref="TmuxPanes.OpenStatusAsync" /> opens the status pane with: its status file (in the session folder),
///     which the REPL rewrites whole with the two status lines.
/// </summary>
internal sealed record TmuxStatusRequest(string FilePath);

/// <summary>The status pane <see cref="TmuxPanes.OpenStatusAsync" /> opened, null when none, and the tmux commands that failed.</summary>
internal sealed record TmuxStatusOpening(TmuxStatusPane? Pane, IReadOnlyList<TmuxFailure> Failures);

/// <summary>
///     The outcome of the startup check (<see cref="TmuxPanes.Check" />): the panes, or the <c>startup-note</c> text that
///     says which check failed.
/// </summary>
internal sealed record TmuxCheck(TmuxPanes? Panes, string? Note);

/// <summary>
///     Where a sub-agent pane splits: the <c>split-window</c> flags (its direction), the pane it splits (tmux's current pane
///     when null) and, for a sub-agent pane split by its <c>list-panes</c> size, that size.
/// </summary>
internal sealed record TmuxPlacement(IReadOnlyList<string> Flags, string? Target, TmuxPaneSize? Listed = null);

/// <summary>One pane as <c>list-panes</c> reports it: its id, and its width and height in cells.</summary>
internal sealed record TmuxPaneSize(string Id, int Width, int Height)
{
    public long Area => (long)Width * Height;
}

/// <summary>
///     The tmux panes of one REPL: with <c>tmux.enabled</c>, each sub-agent gets a pane split from the window CodeNinja runs
///     in, running the hidden <c>codeninja tmux-pane &lt;feed&gt; &lt;pid&gt;</c> viewer (<see cref="TmuxPaneCommand" />) over
///     a feed file that the sub-agent's output is appended to, the session chat a pane of its own, and a sub-agent's
///     question for the user a question pane (<see cref="OpenQuestionAsync" />) in the sub-agent column; with
///     <c>tmux.statusPane</c>, the status pane (<see cref="OpenStatusAsync" />) is a full-width strip at the bottom of the
///     window. tmux is driven only with <c>split-window</c>, <c>list-panes</c>, <c>select-pane -T</c> and <c>kill-pane</c>
///     (psmux documents all of them, but not the <c>-f</c> and <c>-l</c> of the status split and the first sub-agent split);
///     no server, session or layout is ever made or changed: no <c>select-layout</c>, no <c>join-pane</c>.
/// </summary>
/// <remarks>
///     Layout: the session chat's pane (<see cref="OpenChatAsync" />), opened before the first prompt, goes under the main
///     pane (<c>-v</c>). The first sub-agent pane, while none is open, is a full-height column on the window's right
///     (<c>-h -f</c> from the main pane), beside the main and chat panes together; each later one splits the largest of the
///     sub-agent panes open (<c>list-panes</c>; the one opened first on a tie), side by side when it is at least twice as
///     wide as it is high (a terminal cell is about twice as high as it is wide), else stacked. When <c>list-panes</c> fails
///     or lists none of them, the pane opened last is stacked under instead. The column closes when its last pane does. The
///     status pane is outside that layout: it is never split, and no split or close of a sub-agent pane resizes its rows.
///     Lifetime: opening a pane first closes every finished sub-agent pane, and <see cref="CloseAllAsync" /> closes the
///     rest; closing runs <c>kill-pane</c>, then deletes the feed. The chat and status panes are never part of those sweeps:
///     only <see cref="CloseChatAsync" /> and <see cref="CloseStatusAsync" /> close them, and an interactive claude child's
///     pane (<see cref="OpenClaudeAsync" />), which takes its place in the layout like a feed pane, only its child closes
///     (<see cref="CloseClaudeAsync" />), and a question pane (<see cref="OpenQuestionAsync" />), placed the same way, only
///     its question (<see cref="CloseQuestionAsync" />). Opening and closing are serialized by one async lock. Nothing here
///     logs: failed tmux commands are returned for the caller to log.
/// </remarks>
internal sealed partial class TmuxPanes
{
    private readonly SemaphoreSlim _lock = new(1, 1);

    private readonly string? _mainPane;

    // The open panes of the sub-agent column, feed panes, claude panes and question panes, in the order they were opened.
    private readonly List<TmuxAgentPane> _panes = [];

    // The session chat's pane; null while none is open.
    private TmuxChatPane? _chat;

    // The status pane; null while none is open. Never a split target, and never in _panes.
    private TmuxStatusPane? _status;
    private readonly string _parentPid;
    private readonly ITmuxRunner _runner;
    private readonly IReadOnlyList<string> _viewer;

    /// <param name="runner">Runs every tmux command.</param>
    /// <param name="mainPane">The pane CodeNinja runs in (<c>TMUX_PANE</c>), which the first pane splits; tmux's current pane when null.</param>
    /// <param name="viewer">The command line that starts this CodeNinja (<see cref="ViewerCommand" />), before <c>tmux-pane</c>.</param>
    /// <param name="parentPid">This process's id, which each viewer watches so it ends when CodeNinja is gone.</param>
    public TmuxPanes(ITmuxRunner runner, string? mainPane, IReadOnlyList<string> viewer, int parentPid)
    {
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        _mainPane = string.IsNullOrEmpty(mainPane) ? null : mainPane;
        _viewer = viewer ?? throw new ArgumentNullException(nameof(viewer));
        _parentPid = parentPid.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    ///     Whether panes can open, checked once at startup with <c>tmux.enabled</c> (<paramref name="agentPanes" />) or
    ///     <c>tmux.statusPane</c> (<paramref name="statusPane" />) on: <c>TMUX</c> is set and not empty,
    ///     <paramref name="resolveExecutable" /> finds <c>tmux</c>, and <paramref name="processPath" /> (this process's
    ///     executable) is known. The panes, run by <paramref name="runner" /> or else by that executable, or the note naming
    ///     the first check that failed, the keys that are on and what they lose.
    /// </summary>
    /// <param name="environment">Reads <c>TMUX</c> and <c>TMUX_PANE</c> (the main pane).</param>
    /// <param name="entryPath">The entry assembly, which the viewer command line names after a <c>dotnet</c> host.</param>
    public static TmuxCheck Check(
        Func<string, string?> environment,
        Func<string, string?> resolveExecutable,
        string? processPath,
        string? entryPath,
        ITmuxRunner? runner = null,
        bool agentPanes = true,
        bool statusPane = false)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(resolveExecutable);

        var (keys, loss) = (agentPanes, statusPane) switch
        {
            (true, true) => ("tmux.enabled and tmux.statusPane are on", "so sub-agents get no panes and no status pane opens"),
            (false, true) => ("tmux.statusPane is on", "so no status pane opens"),
            _ => ("tmux.enabled is on", "so sub-agents get no panes")
        };

        if (string.IsNullOrEmpty(environment("TMUX")))
        {
            return new TmuxCheck(null, $"{keys}, but CodeNinja is not running inside tmux (TMUX is not set), {loss}");
        }

        var executable = resolveExecutable("tmux");
        if (string.IsNullOrEmpty(executable))
        {
            return new TmuxCheck(null, $"{keys}, but no tmux executable was found on PATH, {loss}");
        }

        if (string.IsNullOrEmpty(processPath))
        {
            return new TmuxCheck(null, $"{keys}, but the path of CodeNinja's own executable is unknown, {loss}");
        }

        var panes = new TmuxPanes(runner ?? new TmuxProcessRunner(executable), environment("TMUX_PANE"), ViewerCommand(processPath, entryPath), Environment.ProcessId);

        return new TmuxCheck(panes, null);
    }

    /// <summary>
    ///     The command line that starts this CodeNinja (<see cref="ViewerCommand" />): what each viewer, and each interactive
    ///     claude child's hook, runs before its own subcommand.
    /// </summary>
    public IReadOnlyList<string> OwnCommand => _viewer;

    /// <summary>
    ///     The command line that starts this CodeNinja again: <paramref name="processPath" />, followed by
    ///     <paramref name="entryPath" /> when the host is <c>dotnet</c> (<c>dotnet CodeNinja.dll</c>) and that path names a
    ///     <c>.dll</c>.
    /// </summary>
    public static IReadOnlyList<string> ViewerCommand(string processPath, string? entryPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(processPath);
        var host = Path.GetFileNameWithoutExtension(processPath);

        return string.Equals(host, "dotnet", StringComparison.OrdinalIgnoreCase) &&
               entryPath is not null && entryPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            ? [processPath, entryPath]
            : [processPath];
    }

    /// <summary>
    ///     Opens a pane for a child: closes every finished pane, picks where the pane goes (the remarks' layout), creates the
    ///     feed file, splits, and titles the new pane (each <c>#</c> doubled, as tmux expands formats in a title). A split
    ///     that fails (or a feed that cannot be created) opens no pane and leaves no feed; a failed <c>list-panes</c> still
    ///     splits, under the pane opened last, and a failed title keeps the pane. Never throws: a cancellation of
    ///     <paramref name="cancellationToken" /> opens no pane.
    /// </summary>
    public async Task<TmuxPaneOpening> OpenAsync(TmuxPaneRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var failures = new List<TmuxFailure>();
        try
        {
            await _lock.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return new TmuxPaneOpening(null, failures);
        }

        try
        {
            if (!await CloseAsync(_panes.OfType<TmuxPane>().Where(p => p.Finished).ToList(), failures, cancellationToken))
            {
                return new TmuxPaneOpening(null, failures);
            }

            return new TmuxPaneOpening(await SplitAsync(request, failures, cancellationToken), failures);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    ///     Closes every open feed pane: its feed is closed, then <c>kill-pane</c> runs and the feed file is deleted, whether
    ///     or not the kill succeeded. A claude child's pane is not one of them (<see cref="CloseClaudeAsync" />). Returns the
    ///     commands that failed. Never throws: a cancellation of <paramref name="cancellationToken" /> leaves the panes not
    ///     yet closed for a later call.
    /// </summary>
    public async Task<IReadOnlyList<TmuxFailure>> CloseAllAsync(CancellationToken cancellationToken)
    {
        var failures = new List<TmuxFailure>();
        try
        {
            await _lock.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return failures;
        }

        try
        {
            await CloseAsync(_panes.OfType<TmuxPane>().ToList(), failures, cancellationToken);

            return failures;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    ///     Opens the session chat's pane: creates its feed and inbox files, splits the main pane, stacked under it (<c>-v</c>), runs
    ///     the hidden <c>codeninja tmux-chat &lt;feed&gt; &lt;inbox&gt; &lt;pid&gt;</c> viewer in it and titles it <c>Chat</c>.
    ///     Files a killed run left are emptied. An open chat pane is closed first. A split that fails (or a file that cannot be created) opens no pane and leaves no
    ///     file; a failed title keeps the pane. Never throws: a cancellation opens no pane.
    /// </summary>
    public async Task<TmuxChatOpening> OpenChatAsync(TmuxChatRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var failures = new List<TmuxFailure>();
        try
        {
            await _lock.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return new TmuxChatOpening(null, failures);
        }

        try
        {
            if (_chat is not null && !await CloseChatPaneAsync(failures, cancellationToken))
            {
                return new TmuxChatOpening(null, failures);
            }

            return new TmuxChatOpening(await SplitChatAsync(request, failures, cancellationToken), failures);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    ///     Closes the chat pane, when one is open: its feed is closed, <c>kill-pane</c> runs, and the feed and inbox files are
    ///     deleted, whether or not the kill succeeded. Returns the commands that failed. Never throws.
    /// </summary>
    public async Task<IReadOnlyList<TmuxFailure>> CloseChatAsync(CancellationToken cancellationToken)
    {
        var failures = new List<TmuxFailure>();
        try
        {
            await _lock.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return failures;
        }

        try
        {
            await CloseChatPaneAsync(failures, cancellationToken);

            return failures;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    ///     Opens the status pane: creates the status file (emptying one a killed run left), splits a strip two rows high
    ///     across the whole window at its bottom (<c>-v -f -l 2</c>, from the main pane), runs the hidden
    ///     <c>codeninja tmux-status &lt;file&gt; &lt;pid&gt;</c> viewer in it and titles it <c>Status</c>. An open status pane
    ///     is closed first. A split or title that fails (or a file that cannot be created) opens no pane and leaves no file:
    ///     a pane the failed title left is killed. Never throws: a cancellation opens no pane.
    /// </summary>
    public async Task<TmuxStatusOpening> OpenStatusAsync(TmuxStatusRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var failures = new List<TmuxFailure>();
        try
        {
            await _lock.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return new TmuxStatusOpening(null, failures);
        }

        try
        {
            if (_status is not null && !await CloseStatusPaneAsync(failures, cancellationToken))
            {
                return new TmuxStatusOpening(null, failures);
            }

            return new TmuxStatusOpening(await SplitStatusAsync(request, failures, cancellationToken), failures);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    ///     Closes the status pane, when one is open: its writes stop, <c>kill-pane</c> runs, and the status file and its
    ///     temporary file are deleted, whether or not the kill succeeded. Returns the commands that failed. Never throws.
    /// </summary>
    public async Task<IReadOnlyList<TmuxFailure>> CloseStatusAsync(CancellationToken cancellationToken)
    {
        var failures = new List<TmuxFailure>();
        try
        {
            await _lock.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return failures;
        }

        try
        {
            await CloseStatusPaneAsync(failures, cancellationToken);

            return failures;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>The first non-blank line of <paramref name="text" />, trimmed; null when there is none.</summary>
    internal static string? FirstLine(string? text)
    {
        return text?.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
    }

    /// <summary>
    ///     Closes <paramref name="panes" /> in order, under the lock. False when a cancellation stopped it; the panes not
    ///     yet closed stay open.
    /// </summary>
    private async Task<bool> CloseAsync(List<TmuxPane> panes, List<TmuxFailure> failures, CancellationToken cancellationToken)
    {
        foreach (var pane in panes)
        {
            pane.CloseFeed();
            var kill = await RunAsync(["kill-pane", "-t", pane.Id], cancellationToken);
            if (kill is null)
            {
                return false;
            }

            if (!kill.Succeeded)
            {
                failures.Add(new TmuxFailure("kill-pane", kill.Error ?? "failed"));
            }

            DeleteFeed(pane.FeedPath);
            _panes.Remove(pane);
        }

        return true;
    }

    /// <summary>Closes the chat pane, under the lock. False when a cancellation stopped it; the pane stays open.</summary>
    private async Task<bool> CloseChatPaneAsync(List<TmuxFailure> failures, CancellationToken cancellationToken)
    {
        if (_chat is not { } chat)
        {
            return true;
        }

        chat.CloseFeed();
        var kill = await RunAsync(["kill-pane", "-t", chat.Id], cancellationToken);
        if (kill is null)
        {
            return false;
        }

        if (!kill.Succeeded)
        {
            failures.Add(new TmuxFailure("kill-pane", kill.Error ?? "failed"));
        }

        DeleteFeed(chat.FeedPath);
        DeleteFeed(chat.InboxPath);
        _chat = null;

        return true;
    }

    /// <summary>Closes the status pane, under the lock. False when a cancellation stopped it; the pane stays open.</summary>
    private async Task<bool> CloseStatusPaneAsync(List<TmuxFailure> failures, CancellationToken cancellationToken)
    {
        if (_status is not { } status)
        {
            return true;
        }

        status.Close();
        var kill = await RunAsync(["kill-pane", "-t", status.Id], cancellationToken);
        if (kill is null)
        {
            return false;
        }

        if (!kill.Succeeded)
        {
            failures.Add(new TmuxFailure("kill-pane", kill.Error ?? "failed"));
        }

        DeleteFeed(status.FilePath);
        DeleteFeed(status.TempPath);
        _status = null;

        return true;
    }

    /// <summary>
    ///     Splits the status pane along the bottom of the window and titles it, under the lock; null when the split or the
    ///     title failed.
    /// </summary>
    private async Task<TmuxStatusPane?> SplitStatusAsync(TmuxStatusRequest request, List<TmuxFailure> failures, CancellationToken cancellationToken)
    {
        try
        {
            // Create, not CreateNew: a killed run can leave a file with this process id, and no other live process has it.
            using (new FileStream(request.FilePath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            {
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            failures.Add(new TmuxFailure("split-window", $"cannot create {request.FilePath}: {DisplayText.OneLine(ex.Message)}"));

            return null;
        }

        // -f: the full width of the window, under every pane; -l 2: two rows.
        List<string> split = ["split-window", "-d", "-v", "-f", "-l", "2"];
        if (_mainPane is { } target)
        {
            split.AddRange(["-t", target]);
        }

        split.AddRange(["-P", "-F", "#{pane_id} #{pane_width}", "--"]);
        split.AddRange(_viewer);
        split.AddRange([TmuxStatusCommand.Name, request.FilePath, _parentPid]);

        var result = await RunAsync(split, cancellationToken);
        if (result is not { Succeeded: true } || !TryParsePane(result.Output, out var id, out _))
        {
            if (result is not null)
            {
                failures.Add(new TmuxFailure("split-window", result.Succeeded ? "no pane id in its output" : result.Error ?? "failed"));
            }

            DeleteFeed(request.FilePath);

            return null;
        }

        var pane = new TmuxStatusPane(id, request.FilePath);
        _status = pane;
        var title = await RunAsync(["select-pane", "-t", id, "-T", "Status"], cancellationToken);
        if (title is { Succeeded: true })
        {
            return pane;
        }

        // A failed title opens no status pane: the strip it split is closed again. A canceled one is left to the next close.
        if (title is not null)
        {
            failures.Add(new TmuxFailure("select-pane", title.Error ?? "failed"));
            await CloseStatusPaneAsync(failures, cancellationToken);
        }

        return null;
    }

    /// <summary>Splits the chat pane from the main pane and titles it, under the lock; null when the split failed.</summary>
    private async Task<TmuxChatPane?> SplitChatAsync(TmuxChatRequest request, List<TmuxFailure> failures, CancellationToken cancellationToken)
    {
        FileStream feed;
        try
        {
            // Create, not CreateNew: a killed run can leave this session's files, and the session lock makes them ours.
            feed = new FileStream(request.FeedPath, FileMode.Create, FileAccess.Write, FileShare.Read | FileShare.Delete);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            failures.Add(new TmuxFailure("split-window", $"cannot create {request.FeedPath}: {DisplayText.OneLine(ex.Message)}"));

            return null;
        }

        try
        {
            using (new FileStream(request.InboxPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            {
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            failures.Add(new TmuxFailure("split-window", $"cannot create {request.InboxPath}: {DisplayText.OneLine(ex.Message)}"));
            feed.Dispose();
            DeleteFeed(request.FeedPath);

            return null;
        }

        List<string> split = ["split-window", "-d", "-v"];
        if (_mainPane is { } target)
        {
            split.AddRange(["-t", target]);
        }

        split.AddRange(["-P", "-F", "#{pane_id} #{pane_width}", "--"]);
        split.AddRange(_viewer);
        split.AddRange([TmuxChatCommand.Name, request.FeedPath, request.InboxPath, _parentPid]);

        var result = await RunAsync(split, cancellationToken);
        if (result is not { Succeeded: true } || !TryParsePane(result.Output, out var id, out _))
        {
            if (result is not null)
            {
                failures.Add(new TmuxFailure("split-window", result.Succeeded ? "no pane id in its output" : result.Error ?? "failed"));
            }

            feed.Dispose();
            DeleteFeed(request.FeedPath);
            DeleteFeed(request.InboxPath);

            return null;
        }

        _chat = new TmuxChatPane(id, request.FeedPath, request.InboxPath, feed);
        var title = await RunAsync(["select-pane", "-t", id, "-T", "Chat"], cancellationToken);
        if (title is { Succeeded: false })
        {
            failures.Add(new TmuxFailure("select-pane", title.Error ?? "failed"));
        }

        return _chat;
    }

    /// <summary>
    ///     Splits a pane for <paramref name="request" /> and titles it, under the lock; null when the split failed or a
    ///     cancellation stopped it.
    /// </summary>
    private async Task<TmuxPane?> SplitAsync(TmuxPaneRequest request, List<TmuxFailure> failures, CancellationToken cancellationToken)
    {
        if (await PlaceAsync(failures, cancellationToken) is not { } placement)
        {
            return null;
        }

        FileStream feed;
        try
        {
            feed = new FileStream(request.FeedPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read | FileShare.Delete);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            failures.Add(new TmuxFailure("split-window", $"cannot create {request.FeedPath}: {DisplayText.OneLine(ex.Message)}"));

            return null;
        }

        List<string> split = ["split-window", "-d", .. placement.Flags];
        if (placement.Target is { } target)
        {
            split.AddRange(["-t", target]);
        }

        split.AddRange(["-P", "-F", "#{pane_id} #{pane_width}", "--"]);
        split.AddRange(_viewer);
        split.AddRange([TmuxPaneCommand.Name, request.FeedPath, _parentPid]);

        var result = await RunAsync(split, cancellationToken);
        if (result is not { Succeeded: true } || !TryParsePane(result.Output, out var id, out var width))
        {
            if (result is not null)
            {
                failures.Add(new TmuxFailure("split-window", result.Succeeded ? "no pane id in its output" : result.Error ?? "failed"));
            }

            feed.Dispose();
            DeleteFeed(request.FeedPath);

            return null;
        }

        var pane = new TmuxPane(id, request.FeedPath, feed, width, request.ReasoningVisible, request.ProjectRoot);

        // Side by side, the split pane keeps what the new one and the border between them leave of its width.
        if (placement is { Flags: ["-h", ..], Listed: { } listed } && _panes.Find(p => p.Id == listed.Id) is TmuxPane narrowed)
        {
            narrowed.View.SetWidth(Math.Max(1, listed.Width - width - 1));
        }

        _panes.Add(pane);

        // tmux expands formats in a title, so each # is doubled to show it as written.
        var title = await RunAsync(["select-pane", "-t", id, "-T", request.Title.Replace("#", "##", StringComparison.Ordinal)], cancellationToken);
        if (title is { Succeeded: false })
        {
            failures.Add(new TmuxFailure("select-pane", title.Error ?? "failed"));
        }

        return pane;
    }

    /// <summary>
    ///     Where the next sub-agent pane goes, under the lock: with none open, a full-height column on the window's right,
    ///     split from the main pane; else a split of the largest open sub-agent pane (<see cref="Largest" />), or, when
    ///     <c>list-panes</c> fails, under the pane opened last, the failure added. When it lists none of them (they are all
    ///     gone, such as a claude child's pane closed by its <c>/exit</c>), the pane goes where the first one does, the
    ///     note added. Null when a cancellation stopped <c>list-panes</c>.
    /// </summary>
    private async Task<TmuxPlacement?> PlaceAsync(List<TmuxFailure> failures, CancellationToken cancellationToken)
    {
        if (_panes.Count == 0)
        {
            // -f: the full height of the window, beside the main and chat panes together; psmux ignores it.
            return new TmuxPlacement(["-h", "-f"], _mainPane);
        }

        List<string> list = ["list-panes"];
        if (_mainPane is { } window)
        {
            list.AddRange(["-t", window]);
        }

        list.AddRange(["-F", "#{pane_id} #{pane_width} #{pane_height}"]);
        if (await RunAsync(list, cancellationToken) is not { } listed)
        {
            return null;
        }

        if (listed.Succeeded && Largest(listed.Output) is { } largest)
        {
            return new TmuxPlacement([largest.Width >= 2 * largest.Height ? "-h" : "-v"], largest.Id, largest);
        }

        failures.Add(new TmuxFailure("list-panes", listed.Succeeded ? "it listed none of the sub-agent panes" : listed.Error ?? "failed"));

        return listed.Succeeded ? new TmuxPlacement(["-h", "-f"], _mainPane) : new TmuxPlacement(["-v"], _panes[^1].Id);
    }

    /// <summary>
    ///     The open pane of the sub-agent column (a question pane included) with the largest area in
    ///     <paramref name="output" /> (<c>#{pane_id} #{pane_width} #{pane_height}</c> lines), the one opened first on a tie;
    ///     null when it lists none of them. Other panes, the main, chat and status panes and the user's own, are never split
    ///     targets.
    /// </summary>
    private TmuxPaneSize? Largest(string output)
    {
        var sizes = new Dictionary<string, TmuxPaneSize>(StringComparer.Ordinal);
        foreach (var line in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length >= 3 &&
                int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var width) &&
                int.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out var height))
            {
                sizes[fields[0]] = new TmuxPaneSize(fields[0], width, height);
            }
        }

        TmuxPaneSize? largest = null;
        foreach (var pane in _panes)
        {
            if (sizes.TryGetValue(pane.Id, out var size) && (largest is null || size.Area > largest.Area))
            {
                largest = size;
            }
        }

        return largest;
    }

    /// <summary>Runs one command; null when <paramref name="cancellationToken" /> canceled it.</summary>
    private async Task<TmuxResult?> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        try
        {
            return await _runner.RunAsync(arguments, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>Reads <c>#{pane_id} #{pane_width}</c>: an id starting with <c>%</c>, and a width (80 when missing).</summary>
    private static bool TryParsePane(string output, out string id, out int width)
    {
        var fields = output.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        id = fields.Length > 0 ? fields[0] : string.Empty;
        width = fields.Length > 1 && int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? parsed
            : TerminalWidth.Default;

        return id.StartsWith('%');
    }

    private static void DeleteFeed(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A feed that cannot be deleted stays; the pane is closed anyway.
        }
    }
}

/// <summary>
///     The session chat's pane, as CodeNinja writes it: its tmux id, its feed (<see cref="TmuxLineFeed" />) and the inbox
///     file its viewer appends the typed lines to.
/// </summary>
internal sealed class TmuxChatPane
{
    private readonly TmuxLineFeed _feed;

    public TmuxChatPane(string id, string feedPath, string inboxPath, FileStream feed)
    {
        Id = id;
        FeedPath = feedPath;
        InboxPath = inboxPath;
        _feed = new TmuxLineFeed(feed);
    }

    /// <summary>The pane's tmux id, such as <c>%1</c>.</summary>
    public string Id { get; }

    /// <summary>The feed file the pane's viewer prints.</summary>
    public string FeedPath { get; }

    /// <summary>The file the pane's viewer appends each typed line to.</summary>
    public string InboxPath { get; }

    /// <summary>Appends <paramref name="line" /> and a line break to the feed; dropped once the feed is closed or when it fails.</summary>
    public void WriteLine(string line)
    {
        _feed.WriteLine(line);
    }

    /// <summary>Closes the feed; anything written after this is dropped.</summary>
    public void CloseFeed()
    {
        _feed.Close();
    }
}

/// <summary>
///     The feed of a pane whose viewer is <c>codeninja tmux-chat</c> (the chat pane, a question pane): whole lines, UTF-8
///     without a byte order mark, each flushed as it is written; a write that fails, and anything written once it is
///     closed, is dropped.
/// </summary>
internal sealed class TmuxLineFeed(FileStream feed)
{
    private readonly Lock _lock = new();
    private readonly StreamWriter _writer = new(feed, new UTF8Encoding(false)) { AutoFlush = true };
    private bool _closed;

    /// <summary>Appends <paramref name="line" /> and a line break.</summary>
    public void WriteLine(string line)
    {
        lock (_lock)
        {
            if (_closed)
            {
                return;
            }

            try
            {
                _writer.Write(line + "\n");
            }
            catch (IOException)
            {
            }
        }
    }

    /// <summary>Closes the feed file.</summary>
    public void Close()
    {
        lock (_lock)
        {
            if (_closed)
            {
                return;
            }

            _closed = true;
            try
            {
                _writer.Dispose();
            }
            catch (IOException)
            {
            }
        }
    }
}

/// <summary>
///     The status pane, as CodeNinja writes it: its tmux id and its status file, which each <see cref="Write" /> replaces
///     whole, through a temporary file moved over it, so the viewer never reads half a frame. A write of the text already
///     there, a write that fails and a write once the pane is closed are dropped.
/// </summary>
internal sealed class TmuxStatusPane
{
    private static readonly UTF8Encoding _Utf8 = new(false);

    private readonly Lock _lock = new();
    private bool _closed;

    // The text the file holds; null before the first write.
    private string? _written;

    public TmuxStatusPane(string id, string filePath)
    {
        Id = id;
        FilePath = filePath;
        TempPath = filePath + ".tmp";
    }

    /// <summary>The pane's tmux id, such as <c>%1</c>.</summary>
    public string Id { get; }

    /// <summary>The status file the pane's viewer draws.</summary>
    public string FilePath { get; }

    /// <summary>The temporary file each write goes to before it is moved over <see cref="FilePath" />.</summary>
    public string TempPath { get; }

    /// <summary>Replaces the status file's text with <paramref name="text" /> when it differs.</summary>
    public void Write(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        lock (_lock)
        {
            if (_closed || text == _written)
            {
                return;
            }

            try
            {
                File.WriteAllText(TempPath, text, _Utf8);
                File.Move(TempPath, FilePath, overwrite: true);
                _written = text;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Dropped: the next change or tick writes again.
            }
        }
    }

    /// <summary>Stops the writes; anything written after this is dropped.</summary>
    public void Close()
    {
        lock (_lock)
        {
            _closed = true;
        }
    }
}

/// <summary>
///     A pane in the sub-agent column: a feed pane (<see cref="TmuxPane" />), a claude child's (<see cref="TmuxClaudePane" />)
///     or a question pane (<see cref="TmuxQuestionPane" />).
/// </summary>
internal abstract class TmuxAgentPane(string id)
{
    /// <summary>The pane's tmux id, such as <c>%7</c>.</summary>
    public string Id { get; } = id;
}

/// <summary>
///     An interactive claude child's pane: <c>claude</c> itself runs in it, and CodeNinja drives it only by pasting
///     prompts and sending keys. No sweep closes it; its child does (<see cref="TmuxPanes.CloseClaudeAsync" />).
/// </summary>
internal sealed class TmuxClaudePane(string id) : TmuxAgentPane(id);

/// <summary>
///     One sub-agent's pane, as CodeNinja writes it: a feed file viewed through a <see cref="ConsoleTerminal" /> as wide as
///     the pane (dimmed reasoning, <c>thought for</c>, retries, errors, lines rewritten in place) and a
///     <see cref="ToolActivityRenderer" /> over it (activity lines, diffs, the runner's count line). A write that fails
///     is dropped, so a pane never fails its sub-agent.
/// </summary>
internal sealed class TmuxPane : TmuxAgentPane
{
    private readonly FeedWriter _feed;
    private readonly Lock _lock = new();

    // The key of the count line the next count and the finish line rewrite in place.
    private object _countKey = new();

    // The runner child's count line as last drawn; null before its first count.
    private string? _countLine;

    private volatile bool _finished;

    public TmuxPane(string id, string feedPath, FileStream feed, int width, bool reasoningVisible, string projectRoot) : base(id)
    {
        FeedPath = feedPath;
        _feed = new FeedWriter(feed);
        View = new ConsoleTerminal(TextReader.Null, _feed, _feed, _ => { }, width, rewritableError: true) { ReasoningVisible = reasoningVisible };
        Renderer = new ToolActivityRenderer(View, projectRoot);
    }

    /// <summary>The feed file the pane's viewer prints.</summary>
    public string FeedPath { get; }

    /// <summary>Whether the child has finished, so the next pane to open closes this one.</summary>
    public bool Finished => _finished;

    /// <summary>The pane's terminal: a CodeNinja child's text, reasoning, retries and errors go here.</summary>
    public ConsoleTerminal View { get; }

    /// <summary>The pane's tool activity: a CodeNinja child's calls and diffs.</summary>
    public ToolActivityRenderer Renderer { get; }

    /// <summary>
    ///     The header: the child's start line, a blank line, the task line by line (each through
    ///     <see cref="DisplayText.Safe" />), and a blank line.
    /// </summary>
    public void WriteHeader(string startLine, string task)
    {
        View.WriteLine(startLine);
        View.WriteLine();
        foreach (var line in task.ReplaceLineEndings("\n").Split('\n'))
        {
            View.WriteLine(DisplayText.Safe(line));
        }

        View.WriteLine();
    }

    /// <summary>
    ///     A runner child's tool-call count: one line, the pane's last, that the next count and the finish line rewrite
    ///     in place.
    /// </summary>
    public void WriteCount(string line)
    {
        lock (_lock)
        {
            Renderer.WriteProgress(_countKey, line);
            _countLine = line;
        }
    }

    /// <summary>
    ///     One successful run's answer text, written as it is. Once the count line is drawn, the answer takes its place
    ///     and the count line is drawn again under it, so the count stays the last line and the finish line still
    ///     replaces it.
    /// </summary>
    public void WriteAnswer(string text)
    {
        if (text.Length == 0)
        {
            return;
        }

        lock (_lock)
        {
            if (_countLine is { } count)
            {
                View.ReplaceErrorLine(text.EndsWith('\n') ? text[..^1] : text);
                _countKey = new object();
                Renderer.WriteProgress(_countKey, count);

                return;
            }

            View.Write(text);
            if (!text.EndsWith('\n'))
            {
                View.WriteLine();
            }
        }
    }

    /// <summary>
    ///     The finish line, which replaces the count line while that is the last line; then the feed is closed and the
    ///     pane is finished.
    /// </summary>
    public void Finish(string line)
    {
        lock (_lock)
        {
            Renderer.WriteStatus(line, _countKey);
            _finished = true;
            _feed.Dispose();
        }
    }

    /// <summary>Closes the feed; anything written after this is dropped.</summary>
    public void CloseFeed()
    {
        _feed.Dispose();
    }

    /// <summary>
    ///     The feed's writer: UTF-8 without a byte order mark, flushed at every write. A write or flush that fails (a full
    ///     disk) and anything written once it is closed are dropped.
    /// </summary>
    private sealed class FeedWriter(FileStream stream) : TextWriter
    {
        private readonly Lock _lock = new();
        private readonly StreamWriter _writer = new(stream, new UTF8Encoding(false)) { AutoFlush = true };
        private bool _closed;

        public override Encoding Encoding => _writer.Encoding;

        public override void Write(char value)
        {
            lock (_lock)
            {
                if (_closed)
                {
                    return;
                }

                try
                {
                    _writer.Write(value);
                }
                catch (IOException)
                {
                }
            }
        }

        public override void Write(string? value)
        {
            lock (_lock)
            {
                if (_closed)
                {
                    return;
                }

                try
                {
                    _writer.Write(value);
                }
                catch (IOException)
                {
                }
            }
        }

        public override void Write(char[] buffer, int index, int count)
        {
            Write(new string(buffer, index, count));
        }

        public override void Write(ReadOnlySpan<char> buffer)
        {
            Write(buffer.ToString());
        }

        public override void Flush()
        {
            lock (_lock)
            {
                if (_closed)
                {
                    return;
                }

                try
                {
                    _writer.Flush();
                }
                catch (IOException)
                {
                }
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                lock (_lock)
                {
                    if (!_closed)
                    {
                        _closed = true;
                        try
                        {
                            _writer.Dispose();
                        }
                        catch (IOException)
                        {
                        }
                    }
                }
            }

            base.Dispose(disposing);
        }
    }
}
