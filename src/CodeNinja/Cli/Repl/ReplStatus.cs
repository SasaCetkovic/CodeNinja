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
        StartStatusTicker();
    }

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
        if (Volatile.Read(ref _statusPane) is null || _promptTokens.Last is not null)
        {
            return;
        }

        Volatile.Write(ref _statusContext, CurrentContextFill());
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
        var stop = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _statusTickerStop = stop;
        using (ExecutionContext.SuppressFlow())
        {
            _statusTicker = Task.Run(() => Task.WhenAll(TickStatusAsync(stop.Token), PollStatusGitAsync(stop.Token)), stop.Token);
        }
    }

    // One reader per open pane. A slow status cannot hold up the clock, the prompt or another render.
    private async Task PollStatusGitAsync(CancellationToken cancellationToken)
    {
        if (_settings.Restricted)
        {
            return;
        }

        while (!cancellationToken.IsCancellationRequested)
        {
            if (Volatile.Read(ref _statusIdle))
            {
                Volatile.Write(ref _statusGitRequested, false);
            }

            var git = await WorkingTreeSnapshots.PaneStatusAsync(_projectRoot, cancellationToken);
            Volatile.Write(ref _statusGit, git);
            RenderStatus();

            // Don't retry failed or unavailable Git probes after every command.
            if (git is null)
            {
                await Task.Delay(_GitRefreshInterval, cancellationToken);
                continue;
            }

            // Coalesce quick commands. Also pick up edits during long turns and changes made outside CodeNinja.
            var refreshed = Stopwatch.GetTimestamp();
            do
            {
                await Task.Delay(_GitRefreshCooldown, cancellationToken);
            }
            while (Stopwatch.GetElapsedTime(refreshed) < _GitRefreshInterval &&
                   !(Volatile.Read(ref _statusIdle) && Volatile.Read(ref _statusGitRequested)));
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
