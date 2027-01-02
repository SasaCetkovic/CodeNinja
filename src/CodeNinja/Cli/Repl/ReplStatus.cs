using System.Diagnostics;
using System.Globalization;
using CodeNinja.Providers;
using CodeNinja.Session;

namespace CodeNinja.Cli;

public partial class Repl
{
    private static readonly TimeSpan _StatusTick = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan _GitRefreshInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan _GitRefreshCooldown = TimeSpan.FromSeconds(3);

    // Serializes rendering, so frames reach the file in order.
    private readonly Lock _statusLock = new();
    private int _statusAgents;

    // Cache the fill so neither the ticker nor provider callbacks have to estimate it.
    private ContextFill? _statusContext;
    private GitSummary? _statusGit;
    private bool _statusGitRequested;
    private bool _statusIdle;
    private TmuxStatusPane? _statusPane;
    private long _statusStarted = Stopwatch.GetTimestamp();
    private Task? _statusTicker;
    private CancellationTokenSource? _statusTickerStop;

    // Publish a single snapshot so the ticker can't mix fields from different sessions.
    private StatusView? _statusView;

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
    }

    private void BeginStatusIdle(bool refreshContext = false)
    {
        if (_herdrPanel is null && Volatile.Read(ref _statusPane) is null) return;

        if (refreshContext && Volatile.Read(ref _statusPane) is not null)
        {
            Volatile.Write(ref _statusContext, CurrentContextFill());
        }

        Volatile.Write(ref _statusIdle, true);
        RenderStatus();
    }

    private void EndStatusIdle()
    {
        Volatile.Write(ref _statusIdle, false);
        // Refresh when we next return to the prompt, not once per tool or provider callback.
        Volatile.Write(ref _statusGitRequested, true);
        RenderStatus();
    }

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

    private void RefreshStatusView()
    {
        RefreshHerdrMetadata();
        if (Volatile.Read(ref _statusPane) is null)
        {
            return;
        }

        PublishStatusView();
        RenderStatus();
    }

    // The pane outlives the session, but the elapsed time and reported tokens belong to the old session.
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

    // The startup estimate may predate the repo map, catalogs and tools loaded in the background.
    private void RefreshStatusEstimate()
    {
        if ((_herdrPanel is null && Volatile.Read(ref _statusPane) is null) || _promptTokens.Last is not null) return;

        // The root waits for the loader before it mutates history. Cache the new estimate here,
        // never from the bridge worker or a provider callback.
        var context = CurrentContextFill();
        if (_herdrPanel is not null)
        {
            lock (_herdrLock)
            {
                _herdrEstimatedContext = context.Tokens;
                _herdrPanel.RequestRefresh();
            }
        }

        Volatile.Write(ref _statusContext, context);
        RenderStatus();
    }

    private void BeginStatusAgent()
    {
        Interlocked.Increment(ref _statusAgents);
        RefreshHerdrMetadata();
        RenderStatus();
    }

    private void EndStatusAgent()
    {
        Interlocked.Decrement(ref _statusAgents);
        RefreshHerdrMetadata();
        RenderStatus();
    }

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

    private async Task CloseStatusPaneAsync(CancellationToken cancellationToken)
    {
        if (_statusTmux is null)
        {
            return;
        }

        Volatile.Write(ref _statusPane, null);
        LogTmuxFailures(await _statusTmux.CloseStatusAsync(cancellationToken));
    }

    private void PublishStatusView()
    {
        var profile = CurrentProfile;
        Volatile.Write(ref _statusView, new StatusView(CurrentProfileName, profile.Model, StatusEffort(profile), profile.ContextWindow, Mode, Session));
    }

    private string? StatusEffort(Profile profile)
    {
        if (_provider is not ProtocolChatClient { EffortOverride: { } extra })
        {
            return profile.EffectiveEffort;
        }

        // Extras can contain expanded environment variables. Only display known effort levels.
        var level = extra.Level;
        return level is null || profile.MatchEffort(level) is not null || Profile.DefaultEffortOptions.Contains(level, StringComparer.OrdinalIgnoreCase)
            ? level
            : "overridden";
    }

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
                view.Model,
                view.Effort,
                view.Mode,
                Working: !Volatile.Read(ref _statusIdle),
                context with { Window = view.Window },
                view.Root.ExchangeUnits.Count(u => u is UserExchangeUnit),
                Volatile.Read(ref _statusAgents),
                Volatile.Read(ref _statusGit));
            pane.Write(StatusLines.Format(snapshot, Stopwatch.GetElapsedTime(Volatile.Read(ref _statusStarted))));
        }
    }

    private void StartStatusTicker()
    {
        var tmux = Volatile.Read(ref _statusPane) is not null;
        if (!tmux && _herdrPanel is null) return;

        var stop = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _statusTickerStop = stop;
        using (ExecutionContext.SuppressFlow())
        {
            // Herdr advances the clock locally between snapshots. Only tmux needs a tick here.
            _statusTicker = Task.Run(() => tmux
                ? Task.WhenAll(TickStatusAsync(stop.Token), PollStatusGitAsync(stop.Token))
                : PollStatusGitAsync(stop.Token), stop.Token);
        }
    }

    // One reader shared by both displays. A slow status cannot hold up the prompt or a render.
    private Task PollStatusGitAsync(CancellationToken cancellationToken)
    {
        if (_settings.Restricted) return Task.CompletedTask;
        return PollStatusGitAsync(
            Volatile.Read(ref _statusPane) is not null,
            _herdrPanel,
            RefreshStatusGitAsync,
            () => Volatile.Read(ref _statusIdle) && Volatile.Read(ref _statusGitRequested),
            TimeProvider.System,
            cancellationToken);
    }

    private async Task<bool> RefreshStatusGitAsync(bool includeLines, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _statusIdle)) Volatile.Write(ref _statusGitRequested, false);
        var git = await WorkingTreeSnapshots.PaneStatusAsync(_projectRoot, cancellationToken, includeLines);
        if (Interlocked.Exchange(ref _statusGit, git) != git) _herdrPanel?.RequestRefresh();
        RenderStatus();
        return git is not null;
    }

    internal static async Task PollStatusGitAsync(
        bool tmux,
        HerdrPanelBridge? panel,
        Func<bool, CancellationToken, Task<bool>> refresh,
        Func<bool> requested,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var connection = panel?.ObserveConnection();
            var includeLines = connection?.Connected == true;
            if (!tmux && !includeLines)
            {
                // No consumer: sleep until the bridge sees a live ping, or exit with its worker.
                if (connection is null || !await connection.Value.Next.WaitAsync(cancellationToken)) return;
                continue;
            }

            var available = await refresh(includeLines, cancellationToken);
            await WaitForRefreshAsync(available, connection?.Next);
        }

        // Coalesce quick commands; retry a failed probe only on the long interval. A new
        // connection needs a fresh result with line counts even during either wait.
        async Task WaitForRefreshAsync(bool available, Task<bool>? next)
        {
            using var timer = new PeriodicTimer(available ? _GitRefreshCooldown : _GitRefreshInterval, time);
            var refreshed = time.GetTimestamp();
            do
            {
                var tick = timer.WaitForNextTickAsync(cancellationToken).AsTask();
                if (next is not null && await Task.WhenAny(tick, next) == next)
                {
                    if (await next || !tmux) return;
                    // Worker exit: keep the current tmux cooldown, without a panel wake.
                    panel = null;
                    next = null;
                }
                await tick;
            }
            while (available && time.GetElapsedTime(refreshed) < _GitRefreshInterval && !requested());
        }
    }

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

    private sealed record StatusView(string Profile, string? Model, string? Effort, int? Window, AgentMode Mode, Session.Session Root);
}
