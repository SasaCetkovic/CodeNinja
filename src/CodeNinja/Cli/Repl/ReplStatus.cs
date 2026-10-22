using System.Diagnostics;
using System.Globalization;
using CodeNinja.Session;

namespace CodeNinja.Cli;

/// <summary>
///     The status pane (<c>tmux.statusPane</c>): with the setting on at startup and CodeNinja inside tmux, the interactive
///     REPL opens a strip two rows high across the bottom of its tmux window, before the first prompt, and writes two status
///     lines (<see cref="StatusLines" />) to <c>&lt;session folder&gt;/status-&lt;pid&gt;.pane</c>, which the pane's hidden
///     <c>codeninja tmux-status</c> viewer draws in place. Each change rewrites the file at once: a prompt or offer read
///     beginning or ending, a mode or profile change, a session switch, a root request reporting its tokens, a sub-agent run
///     starting or finishing; a 1-second ticker advances the clock. The context fill is cached: it is estimated only when the
///     pane opens, a prompt read begins, the session switches or the background load adopts its parts (while no root
///     request has reported tokens), and otherwise follows the root requests' reported tokens, so the ticker and the
///     provider callbacks never estimate it. Nothing of it reaches a request, the transcript or the session file.
///     The pane stays open across session switches and closes only when the REPL is disposed. A failed tmux command logs one
///     <c>tmux</c> diagnostic and opens no pane; the session runs on.
/// </summary>
public partial class Repl
{
    // How often the ticker redraws the clock.
    private static readonly TimeSpan _StatusTick = TimeSpan.FromSeconds(1);

    // Serializes rendering, so frames reach the file in order.
    private readonly Lock _statusLock = new();

    // The sub-agent runs in progress (Interlocked).
    private int _statusAgents;

    // The cached context fill, its window left to the view; null until the pane opens (Volatile).
    private ContextFill? _statusContext;

    // Whether the REPL waits for the user's input (Volatile).
    private bool _statusIdle;

    // The open status pane; null while none is open (Volatile).
    private TmuxStatusPane? _statusPane;

    // When the current session started or was resumed in this process, a Stopwatch timestamp (Volatile).
    private long _statusStarted = Stopwatch.GetTimestamp();

    // The ticker and what stops it; null while none runs.
    private Task? _statusTicker;
    private CancellationTokenSource? _statusTickerStop;

    // The REPL's own fields as the status lines show them, published whole on the REPL's flow at each change (Volatile).
    private StatusView? _statusView;

    /// <summary>
    ///     The interactive REPL's status pane, with <c>tmux.statusPane</c> on: it opens the pane, writes the first frame and
    ///     starts the ticker. A failed tmux command, or a session folder or status file that cannot be created, logs one
    ///     <c>tmux</c> record in the root log and opens no pane.
    /// </summary>
    private async Task OpenStatusPaneAsync(CancellationToken cancellationToken)
    {
        if (_statusTmux is null)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(_sessionFolder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogTmuxFailures([new TmuxFailure("split-window", $"cannot create {_sessionFolder}: {DisplayText.OneLine(ex.Message)}")]);

            return;
        }

        var request = new TmuxStatusRequest(Path.Combine(_sessionFolder, string.Create(CultureInfo.InvariantCulture, $"status-{Environment.ProcessId}.pane")));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var opening = await _statusTmux.OpenStatusAsync(request, linked.Token);
        LogTmuxFailures(opening.Failures);
        if (opening.Pane is not { } pane)
        {
            return;
        }

        PublishStatusView();
        Volatile.Write(ref _statusContext, CurrentContextFill());
        Volatile.Write(ref _statusPane, pane);
        RenderStatus();
        StartStatusTicker();
    }

    /// <summary>
    ///     The REPL starts waiting for the user's input (its prompt, the plan offer or the handoff offer): the pane shows
    ///     <c>Idle</c>; at the prompt (<paramref name="refreshContext" />) the context fill is taken again, estimated when no
    ///     root request has reported its tokens.
    /// </summary>
    private void BeginStatusIdle(bool refreshContext = false)
    {
        if (Volatile.Read(ref _statusPane) is null)
        {
            return;
        }

        if (refreshContext)
        {
            Volatile.Write(ref _statusContext, CurrentContextFill());
        }

        Volatile.Write(ref _statusIdle, true);
        RenderStatus();
    }

    /// <summary>The REPL has its input and works again: the pane shows <c>Working</c>.</summary>
    private void EndStatusIdle()
    {
        Volatile.Write(ref _statusIdle, false);
        RenderStatus();
    }

    /// <summary>
    ///     An offer's answer (the plan offer, the handoff offer), read while the pane shows <c>Idle</c> and Herdr shows
    ///     <c>blocked</c> with <paramref name="question" />.
    /// </summary>
    private string? ReadOfferLine(string question)
    {
        ReportHerdr(HerdrState.Blocked, question);
        BeginStatusIdle();
        try
        {
            return _terminal.ReadLine();
        }
        finally
        {
            EndStatusIdle();
            ReportHerdr(HerdrState.Working);
        }
    }

    /// <summary>The requested mode or the profile changed: the pane shows the new one at once.</summary>
    private void RefreshStatusView()
    {
        if (Volatile.Read(ref _statusPane) is null)
        {
            return;
        }

        PublishStatusView();
        RenderStatus();
    }

    /// <summary>
    ///     A session switch (a resume, <c>/clear</c>, a handoff's fresh session) has committed and its fields are set: the
    ///     clock restarts, and the pane shows the new session's profile, mode, turns and context fill (estimated, as the
    ///     switch forgot the reported tokens).
    /// </summary>
    private void RestartStatusSession()
    {
        Volatile.Write(ref _statusStarted, Stopwatch.GetTimestamp());
        if (Volatile.Read(ref _statusPane) is null)
        {
            return;
        }

        PublishStatusView();
        Volatile.Write(ref _statusContext, CurrentContextFill());
        RenderStatus();
    }

    /// <summary>
    ///     A root request has reported: the context fill becomes its prompt tokens when it reported them (nothing is
    ///     estimated on the provider's thread), and the turns are drawn again.
    /// </summary>
    private void RecordStatusTokens()
    {
        if (Volatile.Read(ref _statusPane) is null)
        {
            return;
        }

        if (_promptTokens.Last is long tokens)
        {
            Volatile.Write(ref _statusContext, new ContextFill(tokens, Estimated: false, Window: null));
        }

        RenderStatus();
    }

    /// <summary>
    ///     The background load has adopted the parts the startup estimate lacked (the repo map, the catalogs, the tools):
    ///     while no root request has reported its tokens, the fill is estimated again and drawn.
    /// </summary>
    private void RefreshStatusEstimate()
    {
        if (Volatile.Read(ref _statusPane) is null || _promptTokens.Last is not null)
        {
            return;
        }

        Volatile.Write(ref _statusContext, CurrentContextFill());
        RenderStatus();
    }

    /// <summary>A sub-agent run starts: one more agent.</summary>
    private void BeginStatusAgent()
    {
        Interlocked.Increment(ref _statusAgents);
        RenderStatus();
    }

    /// <summary>A sub-agent run has finished: one agent fewer.</summary>
    private void EndStatusAgent()
    {
        Interlocked.Decrement(ref _statusAgents);
        RenderStatus();
    }

    /// <summary>Stops the ticker and waits until it has stopped; nothing redraws the clock from then on.</summary>
    private async Task StopStatusTickerAsync()
    {
        if (_statusTickerStop is not { } stop)
        {
            return;
        }

        _statusTickerStop = null;
        await stop.CancelAsync();
        try
        {
            if (_statusTicker is { } ticker)
            {
                await ticker;
            }
        }
        catch (OperationCanceledException)
        {
        }

        stop.Dispose();
    }

    /// <summary>
    ///     Closes the status pane at the REPL's end, when one was opened: its writes stop, <c>kill-pane</c> runs and the status
    ///     file and its temporary file are deleted; a failed command logs one <c>tmux</c> record.
    /// </summary>
    private async Task CloseStatusPaneAsync(CancellationToken cancellationToken)
    {
        if (_statusTmux is null)
        {
            return;
        }

        Volatile.Write(ref _statusPane, null);
        LogTmuxFailures(await _statusTmux.CloseStatusAsync(cancellationToken));
    }

    /// <summary>Publishes the profile, its window, the requested mode and the session, as they are now, for the ticker.</summary>
    private void PublishStatusView()
    {
        Volatile.Write(ref _statusView, new StatusView(CurrentProfileName, CurrentProfile.ContextWindow, Mode, Session));
    }

    /// <summary>Writes the current frame to the pane, when one is open; serialized, and from any thread.</summary>
    private void RenderStatus()
    {
        lock (_statusLock)
        {
            if (Volatile.Read(ref _statusPane) is not { } pane ||
                Volatile.Read(ref _statusView) is not { } view ||
                Volatile.Read(ref _statusContext) is not { } context)
            {
                return;
            }

            var snapshot = new StatusSnapshot(
                view.Profile,
                view.Mode,
                Working: !Volatile.Read(ref _statusIdle),
                context with { Window = view.Window },
                view.Root.ExchangeUnits.Count(u => u is UserExchangeUnit),
                Volatile.Read(ref _statusAgents));
            pane.Write(StatusLines.Format(snapshot, Stopwatch.GetElapsedTime(Volatile.Read(ref _statusStarted))));
        }
    }

    /// <summary>Starts the ticker on the thread pool, without the caller's flow, until the session's lifetime or disposal stops it.</summary>
    private void StartStatusTicker()
    {
        var stop = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _statusTickerStop = stop;
        using (ExecutionContext.SuppressFlow())
        {
            _statusTicker = Task.Run(() => TickStatusAsync(stop.Token), stop.Token);
        }
    }

    /// <summary>Redraws the frame every second, which advances the clock.</summary>
    private async Task TickStatusAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(_StatusTick);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                RenderStatus();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>The REPL's fields the status lines show, as one immutable value the ticker reads.</summary>
    private sealed record StatusView(string Profile, int? Window, AgentMode Mode, Session.Session Root);
}
