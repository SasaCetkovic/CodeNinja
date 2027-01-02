using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace CodeNinja.Cli;

public sealed record TmuxResult(bool Succeeded, string Output, string? Error)
{
    public static TmuxResult Success(string output = "")
    {
        return new TmuxResult(true, output, null);
    }

    public static TmuxResult Failure(string error)
    {
        return new TmuxResult(false, string.Empty, error);
    }
}

// Arguments may contain user input. Pass them directly to tmux without a shell.
public interface ITmuxRunner
{
    Task<TmuxResult> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken);

    // Falling back to the other overload would leave load-buffer without a prompt.
    Task<TmuxResult> RunAsync(IReadOnlyList<string> arguments, string standardInput, CancellationToken cancellationToken)
    {
        throw new NotSupportedException("This tmux runner cannot pass standard input.");
    }
}

internal sealed class TmuxProcessRunner(string executable, string name = "tmux") : ITmuxRunner
{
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
            return TmuxResult.Failure($"cannot start {name}: " + DisplayText.OneLine(ex.Message));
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

internal sealed record TmuxFailure(string Command, string Error);

internal sealed record TmuxPaneRequest(string FeedPath, string Title, bool ReasoningVisible, string ProjectRoot, string? AgentGroup = null);

internal sealed record TmuxPaneOpening(TmuxPane? Pane, IReadOnlyList<TmuxFailure> Failures);

internal sealed record TmuxInteractiveRequest(string Title, string WorkingDirectory, IReadOnlyList<string> Command, string? AgentTab = null);

internal sealed record TmuxInteractiveOpening(TmuxInteractivePane? Pane, IReadOnlyList<TmuxFailure> Failures);

internal sealed record TmuxChatRequest(string FeedPath, string InboxPath);

internal sealed record TmuxChatOpening(TmuxChatPane? Pane, IReadOnlyList<TmuxFailure> Failures);

internal sealed record TmuxStatusRequest(string FilePath);

internal sealed record TmuxStatusOpening(TmuxStatusPane? Pane, IReadOnlyList<TmuxFailure> Failures);

internal sealed record TmuxCheck(TmuxPanes? Panes, string? Note);

internal sealed record TmuxPlacement(IReadOnlyList<string> Flags, string? Target, TmuxPaneSize? Listed = null);

internal sealed record TmuxPaneSize(string Id, int Width, int Height)
{
    public long Area => (long)Width * Height;
}

internal sealed partial class TmuxPanes : ViewerPanes
{
    private readonly string? _mainPane;
    private TmuxStatusPane? _status;

    public TmuxPanes(ITmuxRunner runner, string? mainPane, IReadOnlyList<string> viewer, int parentPid) : base(runner, viewer, parentPid)
    {
        _mainPane = string.IsNullOrEmpty(mainPane) ? null : mainPane;
    }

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
            (true, true) => ("tmux.enabled and tmux.statusPane are on", "so sub-agents get no tmux panes and no status pane opens"),
            (false, true) => ("tmux.statusPane is on", "so no status pane opens"),
            _ => ("tmux.enabled is on", "so sub-agents get no tmux panes")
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

    public IReadOnlyList<string> OwnCommand => _viewer;

    // Under the dotnet host, the executable path alone won't restart CodeNinja.
    public static IReadOnlyList<string> ViewerCommand(string processPath, string? entryPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(processPath);
        var host = Path.GetFileNameWithoutExtension(processPath);

        return string.Equals(host, "dotnet", StringComparison.OrdinalIgnoreCase) &&
               entryPath is not null && entryPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            ? [processPath, entryPath]
            : [processPath];
    }

}

// Core only needs the read-only child feeds. Multiplexers also own chat and question panes.
internal abstract class ChildViewerPanes(IReadOnlyList<string> viewer, int parentPid)
{
    protected readonly SemaphoreSlim _lock = new(1, 1);
    protected readonly IReadOnlyList<string> _viewer = viewer ?? throw new ArgumentNullException(nameof(viewer));
    protected readonly string _parentPid = parentPid.ToString(CultureInfo.InvariantCulture);

    // Opening order breaks ties between equally large split targets. Never split the chat or status pane.
    protected readonly List<TmuxAgentPane> _panes = [];

    protected sealed record Viewer(string FeedPath, string? InboxPath, string Title, bool Chat = false, string? AgentGroup = null);
    protected sealed record Split(string Id, int Width, bool ReportStatus = false);

    protected virtual Viewer PrepareViewer(Viewer viewer) => viewer;

    protected abstract Task<Split?> LaunchAsync(Viewer viewer, List<TmuxFailure> failures, CancellationToken cancellationToken);
    protected abstract Task<bool> StopAsync(string id, List<TmuxFailure> failures, CancellationToken cancellationToken);

    protected IReadOnlyList<string> ViewerCommand(Viewer request)
    {
        return request.InboxPath is { } inbox
            ? [.. _viewer, TmuxChatCommand.Name, request.FeedPath, inbox, _parentPid]
            : [.. _viewer, TmuxPaneCommand.Name, request.FeedPath, _parentPid];
    }

    protected static void DeleteFeed(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A stale feed shouldn't prevent cleanup of the remaining panes.
        }
    }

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

            var viewer = PrepareViewer(new Viewer(request.FeedPath, null, request.Title, AgentGroup: request.AgentGroup));
            if (await OpenViewerAsync(viewer, failures, cancellationToken) is not { } opened)
            {
                return new TmuxPaneOpening(null, failures);
            }

            var pane = new TmuxPane(opened.Split.Id, viewer.FeedPath, opened.Feed, opened.Split.Width, request.ReasoningVisible, request.ProjectRoot)
            {
                ReportStatus = opened.Split.ReportStatus
            };
            _panes.Add(pane);

            return new TmuxPaneOpening(pane, failures);
        }
        finally
        {
            _lock.Release();
        }
    }

    // Only feed panes belong to this sweep. Interactive children and pending questions own their panes.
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

    protected async Task<bool> CloseAsync(List<TmuxPane> panes, List<TmuxFailure> failures, CancellationToken cancellationToken)
    {
        foreach (var pane in panes)
        {
            pane.CloseFeed();
            if (!await StopAsync(pane.Id, failures, cancellationToken))
            {
                return false;
            }

            DeleteFeed(pane.FeedPath);
            _panes.Remove(pane);
        }

        return true;
    }

    protected async Task<(Split Split, FileStream Feed)?> OpenViewerAsync(Viewer viewer, List<TmuxFailure> failures, CancellationToken cancellationToken)
    {
        var path = viewer.FeedPath;
        FileStream? feed = null;
        try
        {
            // Chat and question paths may survive a killed run. The session lock makes them ours.
            var mode = viewer.InboxPath is null ? FileMode.CreateNew : FileMode.Create;
            var options = new FileStreamOptions { Mode = mode, Access = FileAccess.Write, Share = FileShare.Read | FileShare.Delete };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            feed = new FileStream(path, options);
            if (viewer.InboxPath is { } inbox)
            {
                path = inbox;
                using var empty = new FileStream(inbox, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            failures.Add(new TmuxFailure("split-window", $"cannot create {path}: {DisplayText.OneLine(ex.Message)}"));
            if (feed is not null)
            {
                feed.Dispose();
                DeleteFeed(viewer.FeedPath);
            }

            return null;
        }

        if (await LaunchAsync(viewer, failures, cancellationToken) is { } split)
        {
            return (split, feed);
        }

        feed.Dispose();
        DeleteFeed(viewer.FeedPath);
        if (viewer.InboxPath is { } file)
        {
            DeleteFeed(file);
        }

        return null;
    }
}

internal abstract partial class ViewerPanes(ITmuxRunner runner, IReadOnlyList<string> viewer, int parentPid) : ChildViewerPanes(viewer, parentPid)
{
    protected readonly ITmuxRunner _runner = runner ?? throw new ArgumentNullException(nameof(runner));
    private TmuxChatPane? _chat;

    protected bool Owns(string id) => _chat?.Id == id || _panes.Any(p => p.Id == id);

    protected async Task<TmuxResult?> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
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

            var viewer = PrepareViewer(new Viewer(request.FeedPath, request.InboxPath, "Chat", Chat: true));
            if (await OpenViewerAsync(viewer, failures, cancellationToken) is not { } opened)
            {
                return new TmuxChatOpening(null, failures);
            }

            _chat = new TmuxChatPane(opened.Split.Id, viewer.FeedPath, viewer.InboxPath!, opened.Feed);

            return new TmuxChatOpening(_chat, failures);
        }
        finally
        {
            _lock.Release();
        }
    }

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

    private async Task<bool> CloseChatPaneAsync(List<TmuxFailure> failures, CancellationToken cancellationToken)
    {
        if (_chat is not { } chat)
        {
            return true;
        }

        chat.CloseFeed();
        if (!await StopAsync(chat.Id, failures, cancellationToken))
        {
            return false;
        }

        DeleteFeed(chat.FeedPath);
        DeleteFeed(chat.InboxPath);
        _chat = null;

        return true;
    }
}

internal sealed partial class TmuxPanes
{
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

    internal static string? FirstLine(string? text)
    {
        return text?.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
    }

    protected override async Task<bool> StopAsync(string id, List<TmuxFailure> failures, CancellationToken cancellationToken)
    {
        var kill = await RunAsync(["kill-pane", "-t", id], cancellationToken);
        if (kill is null)
        {
            return false;
        }

        if (!kill.Succeeded)
        {
            failures.Add(new TmuxFailure("kill-pane", kill.Error ?? "failed"));
        }

        return true;
    }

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

        // psmux doesn't document -f or -l, so the status strip may not span the window or keep its two rows.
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

        // On cancellation, keep _status so the next close can remove the strip.
        if (title is not null)
        {
            failures.Add(new TmuxFailure("select-pane", title.Error ?? "failed"));
            await CloseStatusPaneAsync(failures, cancellationToken);
        }

        return null;
    }

    protected override async Task<Split?> LaunchAsync(Viewer request, List<TmuxFailure> failures, CancellationToken cancellationToken)
    {
        var placement = request.Chat ? new TmuxPlacement(["-v"], _mainPane) : await PlaceAsync(failures, cancellationToken);
        if (placement is null)
        {
            return null;
        }

        List<string> split = ["split-window", "-d", .. placement.Flags];
        if (placement.Target is { } target)
        {
            split.AddRange(["-t", target]);
        }

        split.AddRange(["-P", "-F", "#{pane_id} #{pane_width}", "--"]);
        split.AddRange(ViewerCommand(request));

        var result = await RunAsync(split, cancellationToken);
        if (result is not { Succeeded: true } || !TryParsePane(result.Output, out var id, out var width))
        {
            if (result is not null)
            {
                failures.Add(new TmuxFailure("split-window", result.Succeeded ? "no pane id in its output" : result.Error ?? "failed"));
            }

            return null;
        }

        // The border between panes takes one column.
        if (placement is { Flags: ["-h", ..], Listed: { } listed } && _panes.Find(p => p.Id == listed.Id) is TmuxPane narrowed)
        {
            narrowed.View.SetWidth(Math.Max(1, listed.Width - width - 1));
        }

        // tmux expands formats in a title, so each # is doubled to show it as written.
        var title = await RunAsync(["select-pane", "-t", id, "-T", request.Title.Replace("#", "##", StringComparison.Ordinal)], cancellationToken);
        if (title is { Succeeded: false })
        {
            failures.Add(new TmuxFailure("select-pane", title.Error ?? "failed"));
        }

        return new Split(id, width);
    }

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
            // A terminal cell is roughly twice as tall as it is wide.
            return new TmuxPlacement([largest.Width >= 2 * largest.Height ? "-h" : "-v"], largest.Id, largest);
        }

        failures.Add(new TmuxFailure("list-panes", listed.Succeeded ? "it listed none of the sub-agent panes" : listed.Error ?? "failed"));

        // A successful listing with no matches means our panes are gone (e.g. after /exit).
        // If listing failed, the last pane may still be a valid target.
        return listed.Succeeded ? new TmuxPlacement(["-h", "-f"], _mainPane) : new TmuxPlacement(["-v"], _panes[^1].Id);
    }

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

    private static bool TryParsePane(string output, out string id, out int width)
    {
        var fields = output.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        id = fields.Length > 0 ? fields[0] : string.Empty;
        width = fields.Length > 1 && int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? parsed
            : TerminalWidth.Default;

        return id.StartsWith('%');
    }
}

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

    public string Id { get; }

    public string FeedPath { get; }

    public string InboxPath { get; }

    public void WriteLine(string line)
    {
        _feed.WriteLine(line);
    }

    public void CloseFeed()
    {
        _feed.Close();
    }
}

internal sealed class TmuxLineFeed(FileStream feed)
{
    private readonly Lock _lock = new();
    private readonly StreamWriter _writer = new(feed, new UTF8Encoding(false)) { AutoFlush = true };
    private bool _closed;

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

internal sealed class TmuxStatusPane
{
    private static readonly UTF8Encoding _Utf8 = new(false);

    private readonly Lock _lock = new();
    private bool _closed;

    private string? _written;

    public TmuxStatusPane(string id, string filePath)
    {
        Id = id;
        FilePath = filePath;
        TempPath = filePath + ".tmp";
    }

    public string Id { get; }

    public string FilePath { get; }

    public string TempPath { get; }

    // Replace the file atomically so the viewer can't read half a frame.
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

    public void Close()
    {
        lock (_lock)
        {
            _closed = true;
        }
    }
}

internal abstract class TmuxAgentPane(string id)
{
    public string Id { get; } = id;
}

internal sealed class TmuxInteractivePane(string id) : TmuxAgentPane(id);

internal sealed class TmuxPane : TmuxAgentPane
{
    private readonly FeedWriter _feed;
    private readonly Lock _lock = new();

    private object _countKey = new();

    private string? _countLine;

    private volatile bool _finished;

    public TmuxPane(string id, string feedPath, FileStream feed, int width, bool reasoningVisible, string projectRoot) : base(id)
    {
        FeedPath = feedPath;
        _feed = new FeedWriter(feed);
        View = new ConsoleTerminal(TextReader.Null, _feed, _feed, _ => { }, width, rewritableError: true) { ReasoningVisible = reasoningVisible };
        Renderer = new ToolActivityRenderer(View, projectRoot);
    }

    public string FeedPath { get; }

    public bool Finished => _finished;

    public ConsoleTerminal View { get; }

    public ToolActivityRenderer Renderer { get; }

    public bool ReportStatus { get; init; }

    public void WriteHeader(string startLine, string task)
    {
        if (ReportStatus) _feed.Write("\u001b]7501;state=working:app=codeninja\u001b\\");
        View.WriteLine(startLine);
        View.WriteLine();
        foreach (var line in task.ReplaceLineEndings("\n").Split('\n'))
        {
            View.WriteLine(DisplayText.Safe(line));
        }

        View.WriteLine();
    }

    public void WriteCount(string line)
    {
        lock (_lock)
        {
            Renderer.WriteProgress(_countKey, line);
            _countLine = line;
        }
    }

    // Keep the count below the answer so the finish line replaces the count without erasing the answer.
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

    public void Finish(string line)
    {
        lock (_lock)
        {
            Renderer.WriteStatus(line, _countKey);
            if (ReportStatus) _feed.Write("\u001b]7501;state=idle:app=codeninja\u001b\\");
            _finished = true;
            _feed.Dispose();
        }
    }

    public void CloseFeed()
    {
        _feed.Dispose();
    }

    // A closed pane or a full disk shouldn't fail the sub-agent writing to it.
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
