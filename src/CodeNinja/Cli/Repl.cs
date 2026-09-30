using CodeNinja.Config;
using CodeNinja.Hooks;
using CodeNinja.Providers;
using CodeNinja.Session;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Cli;

/// <summary>
/// Interactive REPL loop for CodeNinja sessions (FR1, AC).
/// Supports streaming answers, reasoning visibility toggle, profile switching, session resume,
/// help, and session exit. Each session is persisted to its JSONL file (AD-14); disposing the REPL
/// releases the file lock.
/// </summary>
public class Repl : IDisposable
{
    private readonly string _projectRoot;
    private readonly Settings _settings;
    private readonly ITerminal _terminal;
    private readonly Func<Profile, IChatClient> _clientFactory;
    private readonly string _sessionFolder;

    private Profile _currentProfile;
    private string _profileName;
    private Session.Session _session;
    private SessionStore _store;
    private IChatClient _currentClient;
    private PrefixParts _prefixParts;
    private ChatMessage _currentPrefix;
    private PrefixHashes? _recordedPrefix;
    private readonly IReadOnlyList<AITool> _tools;
    private readonly ToolSettings _toolSettings;
    private ToolInvoker _toolInvoker;
    private DiagnosticsLog _diagnostics;
    private HookRunner _hookRunner = null!;
    private readonly IHookProcessExecutor? _hookExecutor;
    private readonly HookRunner? _customHookRunner;
    private bool _sessionStartExecuted;
    private string? _pendingSessionStartContext;
    private readonly AITool _invalidToolCall;
    private readonly int _maxRepairs;
    private readonly ModeGate _gate;
    private AgentMode _requestedMode;
    private AgentMode? _announcedMode;

    public Session.Session Session => _session;
    public Profile CurrentProfile => _currentProfile;

    /// <summary>
    /// The name (settings key) of the current profile, as recorded in the session file.
    /// </summary>
    public string CurrentProfileName => _profileName;

    /// <summary>
    /// The client turns run through: the profile's protocol client wrapped in the repair decorator and FICC with the choke point.
    /// </summary>
    public IChatClient Client => _currentClient;

    /// <summary>
    /// The session's tools parameter (part of the stable prefix), sorted by name.
    /// </summary>
    public IReadOnlyList<AITool> Tools => _tools;

    public ToolInvoker ToolInvoker => _toolInvoker;

    /// <summary>
    /// The session's hook runner executing lifecycle and tool hooks.
    /// </summary>
    public HookRunner HookRunner => _hookRunner;

    /// <summary>
    /// The requested mode: the one the next prompt's turn runs in (a <c>/mode</c> switch applies at the next prompt).
    /// </summary>
    public AgentMode Mode => _requestedMode;

    /// <summary>
    /// The session's mode gate, shared by every choke point this REPL builds; its mode is set at the start of each turn.
    /// </summary>
    public ModeGate Gate => _gate;

    /// <summary>
    /// Path of the current session's JSONL file (it exists once the first unit or event is written).
    /// </summary>
    public string SessionFilePath => _store.FilePath;

    public Repl(
        string projectRoot,
        Settings settings,
        Profile initialProfile,
        ITerminal terminal,
        Func<Profile, IChatClient>? clientFactory = null,
        string? sessionFolder = null,
        string? profileName = null,
        AgentMode initialMode = AgentMode.Ask,
        IHookProcessExecutor? hookExecutor = null,
        HookRunner? hookRunner = null)
    {
        _projectRoot = projectRoot ?? throw new ArgumentNullException(nameof(projectRoot));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _currentProfile = initialProfile ?? throw new ArgumentNullException(nameof(initialProfile));
        _terminal = terminal ?? throw new ArgumentNullException(nameof(terminal));
        _profileName = profileName ?? FindProfileName(initialProfile);
        _hookExecutor = hookExecutor;
        _customHookRunner = hookRunner;

        _clientFactory = clientFactory ?? (p => new ChatCompletionsClient(new HttpClient(), p));
        _sessionFolder = sessionFolder ?? SessionPaths.GetSessionFolder(_projectRoot);

        // Tools and the choke point are built once per session (AD-5, AD-7).
        _toolSettings = _settings.Tools ?? new ToolSettings();
        _tools = PromptAssembler.BuildToolsParameter(BuiltInTools.Create(_projectRoot, _settings, _currentProfile.EditFormat));
        _invalidToolCall = InvalidToolCallTool.Create(_tools.Select(t => t.Name));
        _maxRepairs = _settings.Providers?.MaxRepairs ?? ProvidersSettings.DefaultMaxRepairs;
        _gate = new ModeGate(_projectRoot, _toolSettings.Bash?.ReadOnlyPrefixes) { Mode = initialMode };
        _requestedMode = initialMode;

        _prefixParts = PromptAssembler.BuildPrefixParts(_projectRoot, _currentProfile);
        _currentPrefix = PromptAssembler.BuildStablePrefix(_prefixParts);

        // A new session: its file is created lazily, with a header describing the state at that moment (AD-14).
        string sessionId = Guid.CreateVersion7().ToString();
        _store = SessionStore.Create(_sessionFolder, sessionId, () =>
        {
            var hashes = CurrentPrefixHashes();
            _recordedPrefix = hashes;
            return new SessionHeader(sessionId, _projectRoot, _profileName, hashes);
        });
        _session = new Session.Session(_projectRoot, _currentProfile, sessionId, _store);
        (_toolInvoker, _diagnostics, _currentClient) = BindSession(_session);
    }

    public async Task<int> RunAsync(CancellationToken cancellationToken = default)
    {
        _terminal.WriteLine($"CodeNinja interactive session started ({_currentProfile.ModelId}). Type /help for commands, Ctrl+D or /exit to quit.");

        await EnsureSessionStartAsync("startup", cancellationToken).ConfigureAwait(false);

        while (!cancellationToken.IsCancellationRequested)
        {
            _terminal.Write("> ");
            string? line = _terminal.ReadLine();

            // Null input indicates EOF / Ctrl+D (AC)
            if (line == null)
            {
                _terminal.WriteLine();
                break;
            }

            string trimmed = line.Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                continue;
            }

            if (trimmed.StartsWith("/"))
            {
                bool shouldExit = await HandleSlashCommandAsync(trimmed, cancellationToken).ConfigureAwait(false);
                if (shouldExit)
                {
                    break;
                }
                continue;
            }

            // UserPromptSubmit hook
            var promptContext = new HookContext(
                SessionId: _session.SessionId,
                TranscriptPath: _store.FilePath,
                Cwd: _projectRoot,
                Mode: _requestedMode,
                Prompt: trimmed
            );
            var promptHookResult = await _hookRunner.RunHooksAsync("UserPromptSubmit", promptContext, cancellationToken).ConfigureAwait(false);
            if (promptHookResult.IsBlocked)
            {
                string reason = !string.IsNullOrWhiteSpace(promptHookResult.Reason)
                    ? promptHookResult.Reason
                    : "Prompt blocked by hook.";
                _terminal.WriteError(reason);
                continue;
            }

            // Normal user prompt: execute turn through TurnLoop (AD-2, AD-5)
            var contextBlocks = BeginTurn().ToList();
            if (!string.IsNullOrEmpty(_pendingSessionStartContext))
            {
                contextBlocks.Add(_pendingSessionStartContext);
                _pendingSessionStartContext = null;
            }
            if (!string.IsNullOrWhiteSpace(promptHookResult.AdditionalContext))
            {
                contextBlocks.Add(HookModels.FormatHookContextBlock(promptHookResult.AdditionalContext));
            }

            var turnLoop = new TurnLoop(_session, _currentClient, _terminal, _tools, _toolInvoker);
            var result = await turnLoop.RunTurnAsync(trimmed, _currentPrefix, cancellationToken, contextBlocks).ConfigureAwait(false);

            // Post-turn path, applied to every turn result including an accepted edit turn (whose PlanPath is null).
            while (true)
            {
                // Stop handling (Epic 3) goes here, before the offer.
                result = await HandleStopHooksAsync(result, cancellationToken).ConfigureAwait(false);

                if (!result.IsSuccess || result.PlanPath is not { } plan)
                {
                    break;
                }

                var (editResult, command) = await OfferPlanHandoffAsync(plan, cancellationToken).ConfigureAwait(false);
                if (command != null && await HandleSlashCommandAsync(command, cancellationToken).ConfigureAwait(false))
                {
                    return 0;
                }
                if (editResult == null)
                {
                    break;
                }
                result = editResult;
            }
        }

        return 0;
    }

    /// <summary>
    /// Executes a single one-shot prompt turn over <see cref="TurnLoop"/> (AD-14), persisting the exchange
    /// units to <see cref="SessionStore"/>.
    /// Returns 0 on success (with the final answer delivered to stdout via terminal) or 1 on turn failure/cancellation.
    /// </summary>
    public async Task<int> RunOneShotAsync(string prompt, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        string trimmedPrompt = prompt.Trim();

        await EnsureSessionStartAsync("startup", cancellationToken).ConfigureAwait(false);

        var promptContext = new HookContext(
            SessionId: _session.SessionId,
            TranscriptPath: _store.FilePath,
            Cwd: _projectRoot,
            Mode: _requestedMode,
            Prompt: trimmedPrompt
        );
        var promptHookResult = await _hookRunner.RunHooksAsync("UserPromptSubmit", promptContext, cancellationToken).ConfigureAwait(false);
        if (promptHookResult.IsBlocked)
        {
            string reason = !string.IsNullOrWhiteSpace(promptHookResult.Reason)
                ? promptHookResult.Reason
                : "Prompt blocked by hook.";
            _terminal.WriteError(reason);
            return 1;
        }

        var contextBlocks = BeginTurn().ToList();
        if (!string.IsNullOrEmpty(_pendingSessionStartContext))
        {
            contextBlocks.Add(_pendingSessionStartContext);
            _pendingSessionStartContext = null;
        }
        if (!string.IsNullOrWhiteSpace(promptHookResult.AdditionalContext))
        {
            contextBlocks.Add(HookModels.FormatHookContextBlock(promptHookResult.AdditionalContext));
        }

        var turnLoop = new TurnLoop(_session, _currentClient, _terminal, _tools, _toolInvoker);
        var result = await turnLoop.RunTurnAsync(trimmedPrompt, _currentPrefix, cancellationToken, contextBlocks).ConfigureAwait(false);

        result = await HandleStopHooksAsync(result, cancellationToken).ConfigureAwait(false);

        if (result.IsSuccess)
        {
            string answer = result.AssistantMessage?.Text ?? string.Empty;
            if (_terminal is OneShotTerminal oneShotTerminal)
            {
                oneShotTerminal.DeliverFinalAnswer(answer);
            }
            else
            {
                if (!string.IsNullOrEmpty(answer))
                {
                    _terminal.Write(answer);
                    if (!answer.EndsWith('\n'))
                    {
                        _terminal.WriteLine();
                    }
                }
            }
            return 0;
        }

        return 1;
    }

    private async Task EnsureSessionStartAsync(string source, CancellationToken cancellationToken)
    {
        if (_sessionStartExecuted)
        {
            return;
        }

        _sessionStartExecuted = true;
        _pendingSessionStartContext = null;
        try
        {
            var context = new HookContext(
                SessionId: _session.SessionId,
                TranscriptPath: _store.FilePath,
                Cwd: _projectRoot,
                Mode: _requestedMode,
                Source: source
            );

            var result = await _hookRunner.RunHooksAsync("SessionStart", context, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(result.AdditionalContext))
            {
                _pendingSessionStartContext = HookModels.FormatHookContextBlock(result.AdditionalContext);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _diagnostics?.Write("hook", new { @event = "SessionStart", error = ex.Message });
        }
    }

    private async Task<TurnResult> HandleStopHooksAsync(
        TurnResult initialResult,
        CancellationToken cancellationToken)
    {
        if (!initialResult.IsSuccess || initialResult.IsCancelled)
        {
            return initialResult;
        }

        var currentResult = initialResult;
        string? planPath = initialResult.PlanPath;
        int maxStopContinuations = _settings.Hooks?.MaxStopContinuations ?? 3;
        int continuations = 0;
        bool stopHookActive = false;

        while (true)
        {
            var stopContext = new HookContext(
                SessionId: _session.SessionId,
                TranscriptPath: _store.FilePath,
                Cwd: _projectRoot,
                Mode: _requestedMode,
                StopHookActive: stopHookActive
            );

            var stopResult = await _hookRunner.RunHooksAsync("Stop", stopContext, cancellationToken).ConfigureAwait(false);

            if (!stopResult.IsBlocked)
            {
                return currentResult with { PlanPath = planPath };
            }

            if (continuations >= maxStopContinuations)
            {
                _diagnostics?.Write("hook", new
                {
                    @event = "Stop",
                    outcome = "cap_reached",
                    reason = "Max stop continuations reached",
                    continuations,
                    maxStopContinuations
                });
                return currentResult with { PlanPath = planPath };
            }

            continuations++;
            stopHookActive = true;

            string continuationPrompt = !string.IsNullOrWhiteSpace(stopResult.Reason)
                ? stopResult.Reason
                : "Stop hook continuation";

            var turnLoop = new TurnLoop(_session, _currentClient, _terminal, _tools, _toolInvoker);
            var contextBlocks = BeginTurn();
            currentResult = await turnLoop.RunTurnAsync(continuationPrompt, _currentPrefix, cancellationToken, contextBlocks).ConfigureAwait(false);

            if (currentResult.PlanPath != null)
            {
                planPath = currentResult.PlanPath;
            }

            if (!currentResult.IsSuccess || currentResult.IsCancelled)
            {
                return currentResult with { PlanPath = planPath };
            }
        }
    }

    public const string PlanOffer = "Implement in edit mode? [Y/n or type instructions]";
    public const string DefaultPlanPrompt = "Implement the plan.";

    /// <summary>
    /// The plan→edit handoff (FR17): asks <see cref="PlanOffer"/>; on acceptance reads the plan, switches to edit mode,
    /// records <c>planAccepted</c> after the <c>mode</c> event and runs an edit turn whose user message carries the plan
    /// in a <c>&lt;cn-context kind="plan"&gt;</c> block, returning that turn's result. A decline (or EOF) leaves the mode
    /// unchanged and runs nothing; a <c>/</c>-prefixed answer declines too and is returned as the slash command to handle.
    /// </summary>
    private async Task<(TurnResult? Result, string? Command)> OfferPlanHandoffAsync(string planPath, CancellationToken cancellationToken)
    {
        _terminal.Write(PlanOffer + " ");
        string? answer = _terminal.ReadLine();
        if (answer?.Trim() is { } command && command.StartsWith('/'))
        {
            return (null, command);
        }

        string? prompt = ParsePlanAnswer(answer);
        if (prompt == null)
        {
            return (null, null);
        }

        string relative = Path.GetRelativePath(_gate.ProjectRoot, planPath).Replace(Path.DirectorySeparatorChar, '/');
        string content;
        try
        {
            content = File.ReadAllText(planPath, System.Text.Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
        {
            _terminal.WriteError($"cannot read plan {relative}: {ex.Message}");
            return (null, null);
        }

        RequestMode(AgentMode.Edit);
        var contextBlocks = BeginTurn().ToList();
        try
        {
            _store.AppendPlanAcceptedEvent(relative);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _terminal.WriteError($"cannot record planAccepted in {_store.FilePath}: {ex.Message}");
        }
        contextBlocks.Add(AgentModes.PlanContextBlock(content));

        var promptContext = new HookContext(
            SessionId: _session.SessionId,
            TranscriptPath: _store.FilePath,
            Cwd: _projectRoot,
            Mode: _requestedMode,
            Prompt: prompt
        );
        var promptHookResult = await _hookRunner.RunHooksAsync("UserPromptSubmit", promptContext, cancellationToken).ConfigureAwait(false);
        if (promptHookResult.IsBlocked)
        {
            string reason = !string.IsNullOrWhiteSpace(promptHookResult.Reason)
                ? promptHookResult.Reason
                : "Prompt blocked by hook.";
            _terminal.WriteError(reason);
            return (null, null);
        }
        if (!string.IsNullOrWhiteSpace(promptHookResult.AdditionalContext))
        {
            contextBlocks.Add(HookModels.FormatHookContextBlock(promptHookResult.AdditionalContext));
        }

        var turnLoop = new TurnLoop(_session, _currentClient, _terminal, _tools, _toolInvoker);
        var result = await turnLoop.RunTurnAsync(prompt, _currentPrefix, cancellationToken, contextBlocks).ConfigureAwait(false);
        return (result, null);
    }

    /// <summary>
    /// The edit turn's prompt for an offer answer, or null for a decline: empty/<c>y</c>/<c>yes</c> →
    /// <see cref="DefaultPlanPrompt"/>; <c>n</c>/<c>no</c> or EOF → null; any other text → that text, trimmed.
    /// </summary>
    internal static string? ParsePlanAnswer(string? answer)
    {
        if (answer == null)
        {
            return null;
        }

        string trimmed = answer.Trim();
        return trimmed.ToLowerInvariant() switch
        {
            "" or "y" or "yes" => DefaultPlanPrompt,
            "n" or "no" => null,
            _ => trimmed
        };
    }

    /// <summary>
    /// Records the mode for the next prompt's turn; a turn in progress keeps the mode it started with.
    /// </summary>
    public void RequestMode(AgentMode mode) => _requestedMode = mode;

    /// <summary>
    /// Applies the requested mode to the gate for the turn about to start (AD-7). When it differs from the mode last
    /// announced to this session's model, records a <c>mode</c> event (before the user message) and returns the
    /// <c>&lt;cn-context kind="mode"&gt;</c> block for that user message; otherwise returns no blocks.
    /// </summary>
    private IReadOnlyList<string> BeginTurn()
    {
        AgentMode mode = _requestedMode;
        _gate.Mode = mode;
        if (_announcedMode == mode)
        {
            return [];
        }

        try
        {
            _store.AppendModeEvent(mode.ToWire());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _terminal.WriteError($"cannot record mode in {_store.FilePath}: {ex.Message}");
        }

        _announcedMode = mode;
        return [mode.ContextBlock()];
    }

    private IChatClient CreateClient(Profile profile) =>
        FunctionInvocation.Wrap(
            new RepairChatClient(_clientFactory(profile), _maxRepairs, a => _diagnostics.Write("retry", a)),
            _toolSettings,
            _toolInvoker,
            additionalTools: [_invalidToolCall]);

    private bool HandleSlashCommand(string input) =>
        Task.Run(async () => await HandleSlashCommandAsync(input)).GetAwaiter().GetResult();

    private async Task<bool> HandleSlashCommandAsync(string input, CancellationToken cancellationToken = default)
    {
        string[] parts = input.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string command = parts[0].ToLowerInvariant();

        switch (command)
        {
            case "/exit":
            case "/quit":
                return true;

            case "/help":
                PrintHelp();
                return false;

            case "/reasoning":
                if (parts.Length > 1 && string.Equals(parts[1], "on", StringComparison.OrdinalIgnoreCase))
                {
                    _terminal.ReasoningVisible = true;
                    _terminal.WriteLine("Reasoning display turned ON.");
                }
                else if (parts.Length > 1 && string.Equals(parts[1], "off", StringComparison.OrdinalIgnoreCase))
                {
                    _terminal.ReasoningVisible = false;
                    _terminal.WriteLine("Reasoning display turned OFF.");
                }
                else
                {
                    _terminal.WriteLine("Usage: /reasoning on|off");
                }
                return false;

            case "/profile":
                string profileArg = input.Length > command.Length ? input.Substring(command.Length).Trim() : string.Empty;
                if (string.IsNullOrEmpty(profileArg))
                {
                    _terminal.WriteLine("Usage: /profile <name>");
                    _terminal.WriteLine($"Current profile: {_currentProfile.ModelId}");
                    return false;
                }

                string profileName = profileArg;
                try
                {
                    var resolved = ProfileResolver.ResolveProfile(_settings, profileName);
                    _currentProfile = resolved;
                    _profileName = CanonicalProfileName(profileName);
                    _session.CurrentProfile = resolved;
                    _currentClient = CreateClient(resolved);
                    _prefixParts = PromptAssembler.BuildPrefixParts(_projectRoot, resolved);
                    _currentPrefix = PromptAssembler.BuildStablePrefix(_prefixParts);
                    RecordProfileSwitch();
                    _terminal.WriteLine($"Switched to profile '{profileName}' for the next turn.");
                }
                catch (Exception ex)
                {
                    _terminal.WriteError($"Cannot switch to profile '{profileName}': {ex.Message}");
                    _terminal.WriteLine("Available profiles:");
                    if (_settings.Profiles != null)
                    {
                        foreach (var name in _settings.Profiles.Keys)
                        {
                            _terminal.WriteLine($"  - {name}");
                        }
                    }
                }
                return false;

            case "/mode":
                if (parts.Length == 2 && AgentModes.TryParse(parts[1], out var requested))
                {
                    RequestMode(requested);
                    _terminal.WriteLine($"Mode '{requested.ToWire()}' applies from the next prompt.");
                }
                else
                {
                    _terminal.WriteLine("Usage: /mode ask|plan|edit");
                    _terminal.WriteLine($"Current mode: {_requestedMode.ToWire()}");
                }
                return false;

            case "/resume":
                string resumeArg = input.Length > command.Length ? input.Substring(command.Length).Trim() : string.Empty;
                await ResumeAsync(string.IsNullOrEmpty(resumeArg) ? null : resumeArg, profileOverride: null, cancellationToken: cancellationToken).ConfigureAwait(false);
                return false;

            default:
                // Unknown command prints /help's list without sending anything to the model (AC)
                _terminal.WriteLine($"Unknown command: {command}");
                PrintHelp();
                return false;
        }
    }

    /// <summary>
    /// Resumes a saved session of this project (AD-14): the latest one when <paramref name="id"/> is null
    /// (excluding the currently open session). Restores its history with reasoning, applies AD-3 stripping
    /// for the target origin, rebuilds the prefix and reports changed prefix parts. On failure an error is
    /// written to stderr and the current session is kept.
    /// </summary>
    /// <param name="profileOverride">An explicit profile name (<c>--profile</c>); otherwise the recorded profile is used.</param>
    /// <param name="modeOverride">An explicit mode (<c>--mode</c>); otherwise the latest recorded mode is restored
    /// (the current mode is kept when none is recorded).</param>
    public bool Resume(string? id, string? profileOverride, AgentMode? modeOverride = null) =>
        Task.Run(async () => await ResumeAsync(id, profileOverride, modeOverride)).GetAwaiter().GetResult();

    /// <summary>
    /// Resumes a saved session of this project (AD-14) asynchronously and executes SessionStart lifecycle hook.
    /// </summary>
    public async Task<bool> ResumeAsync(string? id, string? profileOverride, AgentMode? modeOverride = null, CancellationToken cancellationToken = default)
    {
        string path;
        if (id == null)
        {
            string? latest;
            try
            {
                latest = SessionStore.FindLatest(_sessionFolder, excludeId: _session.SessionId);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _terminal.WriteError($"cannot list sessions in {_sessionFolder}: {ex.Message}");
                return false;
            }
            if (latest == null)
            {
                _terminal.WriteError("no session to resume");
                return false;
            }
            path = latest;
        }
        else
        {
            if (!Guid.TryParse(id, out var parsedId) ||
                !File.Exists(path = SessionStore.PathFor(_sessionFolder, parsedId.ToString())))
            {
                _terminal.WriteError($"session not found: {id}");
                return false;
            }
        }

        SessionStore store;
        LoadedSession loaded;
        try
        {
            (store, loaded) = SessionStore.Open(path);
        }
        catch (SessionInUseException)
        {
            _terminal.WriteError($"session in use: {path}");
            return false;
        }
        catch (SessionCorruptException ex)
        {
            _terminal.WriteError(ex.Message);
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _terminal.WriteError($"cannot open session {path}: {ex.Message}");
            return false;
        }

        try
        {
            string recordedName = loaded.ProfileName;
            string requestedName = profileOverride ?? recordedName;
            if (_settings.Profiles == null || !_settings.Profiles.ContainsKey(requestedName))
            {
                _terminal.WriteError($"profile '{requestedName}' not found; available profiles: {string.Join(", ", _settings.Profiles?.Keys ?? Enumerable.Empty<string>())}");
                store.Dispose();
                return false;
            }

            string chosenName = CanonicalProfileName(requestedName);
            Profile profile;
            try
            {
                profile = ProfileResolver.ResolveProfile(_settings, chosenName);
            }
            catch (Exception ex)
            {
                _terminal.WriteError($"Cannot use profile '{chosenName}': {ex.Message}");
                store.Dispose();
                return false;
            }

            var parts = PromptAssembler.BuildPrefixParts(_projectRoot, profile);
            var hashes = PrefixHashes.Compute(_tools, parts.Variant, parts.Instructions);
            var changed = loaded.Prefix.ChangedParts(hashes);

            // AD-3: stripping applies to the in-memory history only; the file keeps the originals.
            string targetOrigin = ChatCompletionsClient.OriginFor(profile);
            var units = loaded.Units.Select(u => u is AssistantExchangeUnit a
                    ? new AssistantExchangeUnit(ReasoningStripper.Strip(a.AssistantMessage, targetOrigin), a.FunctionResults)
                    : u)
                .ToList();

            if (!string.Equals(chosenName, recordedName, StringComparison.Ordinal))
            {
                store.AppendProfileEvent(chosenName);
            }
            if (changed.Count > 0)
            {
                store.AppendPrefixEvent(hashes);
            }

            // Switch over: release the previous session's lock and bind the resumed one.
            var previousStore = _store;
            var session = new Session.Session(_projectRoot, profile, loaded.Header.SessionId, store);
            session.Restore(units);

            _store = store;
            _session = session;
            _currentProfile = profile;
            _profileName = chosenName;
            _prefixParts = parts;
            _currentPrefix = PromptAssembler.BuildStablePrefix(parts);
            _recordedPrefix = hashes;
            AgentMode? recordedMode = AgentModes.TryParse(loaded.Mode, out var parsedMode) ? parsedMode : null;
            _announcedMode = recordedMode;
            _requestedMode = modeOverride ?? recordedMode ?? _requestedMode;
            (_toolInvoker, _diagnostics, _currentClient) = BindSession(session);
            previousStore.Dispose();

            if (changed.Count > 0)
            {
                _terminal.WriteError($"prefix changed: {string.Join(", ", changed)} (first request won't hit the cache)");
                _diagnostics.Write("cache", new { reason = "prefix changed", changed });
            }

            _terminal.WriteLine($"Resumed session {session.SessionId} ({session.Transcript.Count} messages, profile '{chosenName}', mode '{_requestedMode.ToWire()}').");

            _sessionStartExecuted = true;
            _pendingSessionStartContext = null;
            try
            {
                var hookContext = new HookContext(
                    SessionId: session.SessionId,
                    TranscriptPath: store.FilePath,
                    Cwd: _projectRoot,
                    Mode: _requestedMode,
                    Source: "resume"
                );
                var hookResult = await _hookRunner.RunHooksAsync("SessionStart", hookContext, cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(hookResult.AdditionalContext))
                {
                    _pendingSessionStartContext = HookModels.FormatHookContextBlock(hookResult.AdditionalContext);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _diagnostics?.Write("hook", new { @event = "SessionStart", error = ex.Message });
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            store.Dispose();
            _terminal.WriteError($"cannot resume session {path}: {ex.Message}");
            return false;
        }
    }

    public void Dispose()
    {
        _store.Dispose();
        GC.SuppressFinalize(this);
    }

    private (ToolInvoker, DiagnosticsLog, IChatClient) BindSession(Session.Session session)
    {
        _diagnostics = new DiagnosticsLog(_sessionFolder, session.SessionId);
        _hookRunner = _customHookRunner ?? new HookRunner(_settings, executor: _hookExecutor, diagnostics: _diagnostics);
        _toolInvoker = new ToolInvoker(_sessionFolder, session.SessionId, _toolSettings, _gate, _hookRunner);
        return (_toolInvoker, _diagnostics, CreateClient(_currentProfile));
    }

    private PrefixHashes CurrentPrefixHashes() =>
        PrefixHashes.Compute(_tools, _prefixParts.Variant, _prefixParts.Instructions);

    /// <summary>
    /// Records a <c>/profile</c> switch in an already created session file. Before the file exists,
    /// its lazily built header captures the current profile and prefix instead.
    /// </summary>
    private void RecordProfileSwitch()
    {
        if (!_store.IsCreated)
        {
            return;
        }

        try
        {
            _store.AppendProfileEvent(_profileName);
            var hashes = CurrentPrefixHashes();
            if (_recordedPrefix == null || _recordedPrefix.ChangedParts(hashes).Count > 0)
            {
                _store.AppendPrefixEvent(hashes);
                _recordedPrefix = hashes;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _terminal.WriteError($"cannot record profile switch in {_store.FilePath}: {ex.Message}");
        }
    }

    private string CanonicalProfileName(string name) =>
        _settings.Profiles?.Keys.FirstOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase)) ?? name;

    private string FindProfileName(Profile profile)
    {
        if (_settings.Profiles != null)
        {
            foreach (var (name, candidate) in _settings.Profiles)
            {
                if (ReferenceEquals(candidate, profile) || candidate.Equals(profile))
                {
                    return name;
                }
            }
        }
        return _settings.DefaultProfile ?? profile.ModelId ?? "default";
    }

    private void PrintHelp()
    {
        _terminal.WriteLine("Available commands:");
        _terminal.WriteLine("  /profile <name>       Switch model profile for the next turn");
        _terminal.WriteLine("  /mode ask|plan|edit   Switch mode from the next prompt (ask: read-only; plan: plans under .agents/plans/; edit: everything)");
        _terminal.WriteLine("                        After a plan-mode turn writes a plan, you're asked whether to implement it in edit mode");
        _terminal.WriteLine("                        (Enter/y accepts, n declines, other text becomes the instructions)");
        _terminal.WriteLine("  /resume [<id>]        Resume a saved session (the latest one when no id is given)");
        _terminal.WriteLine("  /reasoning on|off     Toggle reasoning display (always stored in transcript)");
        _terminal.WriteLine("  /help                 Show this help message");
        _terminal.WriteLine("  /exit                 Exit the session");
    }
}
