namespace CodeNinja.Cli;

public partial class Repl
{
    private HerdrPanelBridge? _herdrPanel;
    private Task<bool>? _herdrChatOpening;
    private bool HerdrAutoChat => _settings.Herdr is { Panes: true, Panel: not false } && Viewers is null;
    internal Func<bool>? HerdrPanelConnection { get; set; }
    private bool HerdrPanelConnected => HerdrPanelConnection?.Invoke() ?? _herdrPanel?.ConnectedTo(Session.SessionId) == true;

    private string? HerdrAgentGroup(ChildScope scope)
    {
        var state = _chat;
        return _herdrPanel is not null && ReferenceEquals(state.Room.Chat, scope.Chat) ? state.HerdrAgentGroup : null;
    }

    private async Task<bool> ReadyForPanelQuestionAsync(CancellationToken cancellationToken)
    {
        if (HerdrPanelConnected) return true;
        try
        {
            if (_herdrChatOpening is not { } opening || !await opening.WaitAsync(cancellationToken)) return false;

            // A fast turn (also after /clear) can outrun the first heartbeat. Give the
            // App one refresh cycle without charging the question budget.
            for (var attempt = 0; attempt < 18 && !_lifetime.IsCancellationRequested; attempt++)
            {
                if (HerdrPanelConnected) return true;
                await Task.Delay(200, cancellationToken);
            }
            return HerdrPanelConnected;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // AskForkAsync records the cancellation when no question was opened.
            return false;
        }
    }

    private async Task StartHerdrPanelAsync()
    {
        if (!_terminal.IsInteractive || HerdrCoreTerminalId is not { } terminal || _herdrPanel is not null) return;
        if (!HerdrAutoChat && _settings.Herdr?.Panel != true) return;

        try
        {
            var home = HerdrPanelBridge.UnlinkedAppHome(HerdrAppCommand.AppHome());
            // Chat and operator decisions must never be published into a checkout.
            ProjectTrust.Canonical(home, ProjectTrust.Canonical(_projectRoot));
            var mod = Path.Combine(home, "mods", "codeninja");
            var automatic = HerdrAutoChat && File.Exists(Path.Combine(mod, "main.js")) && File.Exists(Path.Combine(mod, "mod.json")) &&
                TurnNode.Inspect(Path.Combine(home, "herdr-app.sock")) is not null;
            // panes by itself must not publish files for a standalone Core session.
            if (!automatic && _settings.Herdr?.Panel != true) return;
            if (HerdrCorePanes.ResolveHc(_projectRoot, _resolveExecutable) is { } hc)
            {
                _herdrPanel = await HerdrPanelBridge.StartAsync(home, terminal, hc, HerdrPanelSnapshot, HandleHerdrPanelAsync, _lifetime.Token);
                if (_herdrPanel is not null && automatic)
                {
                    StartHerdrCoreViewers(hc, terminal);
                    // Don't delay the first prompt while the new pane registers with the App.
                    _herdrChatOpening = HerdrAppChat.OpenAsync(home, terminal, hc, _lifetime.Token);
                }
            }
        }
        catch (Exception ex) when (AtomicFile.IsFileSystemFailure(ex) || ex is ArgumentException)
        {
            // Keep paths and private session details out of diagnostics.
        }

        if (_herdrPanel is null) _logger.StartupNote("Herdr App panel unavailable. Check the app home and hc on PATH outside this project.");
    }

    private string? HerdrCoreTerminalId
    {
        get
        {
            if (_settings.Restricted || _settings.Herdr is { Enabled: false } or { Core: false }) return null;
            var id = (_herdrEnvironment ?? Environment.GetEnvironmentVariable)("HC_TERMINAL_ID");
            return ValidCoreId(id) ? id : null;
        }
    }

    internal static bool ValidCoreId(string? id) => id is { Length: >= 2 and <= 9 } && id[0] == 't' && id[1] is >= '1' and <= '9'
        && !id.AsSpan(2).ContainsAnyExcept("0123456789bcdfghjkmnpqrstvwxyz");
}
