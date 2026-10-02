using CodeNinja.Agents;
using CodeNinja.Config;
using CodeNinja.CodeIntel;
using CodeNinja.Hooks;
using CodeNinja.Mcp;
using CodeNinja.Providers;
using CodeNinja.Session;
using CodeNinja.Search;
using CodeNinja.Skills;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Cli;

/// <summary>
/// Interactive REPL loop for CodeNinja sessions (FR1, AC).
/// Supports streaming answers, reasoning visibility toggle, profile switching, session resume,
/// help, and session exit. Each session is persisted to its JSONL file (AD-14); disposing the REPL
/// releases the file lock.
/// </summary>
public partial class Repl : IDisposable
{
    private readonly string _projectRoot;
    private readonly Settings _settings;
    private readonly ITerminal _terminal;
    private readonly Func<Profile, ISet<string>, IChatClient> _clientFactory;
    private readonly string _sessionFolder;
    private readonly IChildRouter _childRouter;

    private Profile _currentProfile;
    private string _profileName;
    private Session.Session _session;
    private SessionStore _store;
    private IChatClient _currentClient;
    private IChatClient _provider;
    private ISet<string> _sessionCallIds;
    private bool _disposed;
    private PrefixParts _prefixParts;
    private SkillCatalog _skillCatalog = SkillCatalog.Empty;
    private AgentTypeCatalog _agentCatalog = AgentTypeCatalog.Default;
    private readonly string? _userHomeOverride;
    private readonly string? _xdgConfigHomeOverride;
    private readonly Func<string, int, CancellationToken, Task<RepoMapSnapshot>> _repoMapFactory;
    private ChatMessage _currentPrefix;
    private PrefixHashes? _recordedPrefix;
    private IReadOnlyList<AITool> _tools;
    private readonly McpConnections _mcpConnections;
    private readonly ToolSettings _toolSettings;
    private ToolInvoker _toolInvoker;
    private DiagnosticsLog _diagnostics;
    private readonly BufferedHookDiagnostics? _earlyDiagnostics;
    private readonly McpDiagnosticRouter _mcpDiagnostics;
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

    /// <summary>
    /// The current session's tool-call id set (DW-2): passed to every provider client created by the default factory or
    /// a <c>sessionClientFactory</c>, so a provider-reused call id is replaced even across <c>/profile</c> switches.
    /// Clients from the legacy <c>clientFactory</c> never receive it. A resume starts a new set seeded with the restored
    /// calls' and results' ids.
    /// </summary>
    public ISet<string> SessionCallIds => _sessionCallIds;

    /// <summary>
    /// The default provider client: a <see cref="ChatCompletionsClient"/> that owns (and disposes) its
    /// <see cref="HttpClient"/> and synthesizes ids against <paramref name="sessionCallIds"/>.
    /// </summary>
    /// <param name="handler">The HTTP handler (disposed with the client); a default handler when null.</param>
    public static ChatCompletionsClient CreateDefaultClient(Profile profile, ISet<string> sessionCallIds, HttpMessageHandler? handler = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(sessionCallIds);
        var httpClient = handler == null ? new HttpClient() : new HttpClient(handler, disposeHandler: true);
        try
        {
            return new ChatCompletionsClient(httpClient, profile, sessionCallIds: sessionCallIds, disposeHttpClient: true);
        }
        catch
        {
            httpClient.Dispose();
            throw;
        }
    }

    /// <param name="clientFactory">Legacy provider-client factory. Its clients do not receive <see cref="SessionCallIds"/>.
    /// The REPL owns every client it returns and disposes it when replaced or when the REPL is disposed (a client
    /// reference-equal to the one in use is never disposed early). Cannot be combined with <paramref name="sessionClientFactory"/>.</param>
    /// <param name="sessionClientFactory">Session-aware provider-client factory, called with the profile and the session's
    /// call-id set (<see cref="SessionCallIds"/>). The REPL owns and disposes the clients it returns, as for
    /// <paramref name="clientFactory"/>. When neither factory is given, <see cref="CreateDefaultClient"/> is used, which
    /// also receives the session call-id set.</param>
    /// <param name="repoMap">An existing immutable root snapshot to share without discovery or parsing.</param>
    /// <param name="deferRepoMap">For CLI resume placeholders only: ResumeAsync builds the map and catalog for the adopted session.</param>
    /// <param name="repoMapFactory">Optional map-builder seam; invoked once at root startup and once per resume.</param>
    /// <param name="cancellationToken">Cancellation for root map discovery, reads and graph computation.</param>
    /// <param name="userHomeOverride">Optional hermetic user home for instruction and skill discovery.</param>
    /// <param name="xdgConfigHomeOverride">Optional XDG configuration directory for native user skills.</param>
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
        HookRunner? hookRunner = null,
        Func<Profile, ISet<string>, IChatClient>? sessionClientFactory = null,
        RepoMapSnapshot? repoMap = null,
        bool deferRepoMap = false,
        Func<string, int, CancellationToken, Task<RepoMapSnapshot>>? repoMapFactory = null,
        CancellationToken cancellationToken = default,
        BufferedHookDiagnostics? diagnosticsBuffer = null,
        string? userHomeOverride = null,
        string? xdgConfigHomeOverride = null,
        IChildRouter? childRouter = null)
    {
        if (clientFactory != null && sessionClientFactory != null)
        {
            throw new ArgumentException($"Pass either {nameof(clientFactory)} or {nameof(sessionClientFactory)}, not both.", nameof(sessionClientFactory));
        }

        _projectRoot = projectRoot ?? throw new ArgumentNullException(nameof(projectRoot));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _childRouter = childRouter ?? NoOpChildRouter.Instance;
        _currentProfile = initialProfile ?? throw new ArgumentNullException(nameof(initialProfile));
        _terminal = terminal ?? throw new ArgumentNullException(nameof(terminal));
        _profileName = profileName ?? FindProfileName(initialProfile);
        _hookExecutor = hookExecutor;
        _customHookRunner = hookRunner;
        _earlyDiagnostics = diagnosticsBuffer ?? new BufferedHookDiagnostics();
        _mcpDiagnostics = new McpDiagnosticRouter(_earlyDiagnostics);
        _userHomeOverride = userHomeOverride;
        _xdgConfigHomeOverride = xdgConfigHomeOverride;

        _clientFactory = sessionClientFactory
            ?? (clientFactory != null ? (p, _) => clientFactory(p) : (p, ids) => CreateDefaultClient(p, ids));
        _sessionFolder = sessionFolder ?? SessionPaths.GetSessionFolder(_projectRoot);

        _mcpConnections = McpConnections.ConnectAsync(_projectRoot, _settings.Mcp,
            _terminal.WriteError, _mcpDiagnostics, cancellationToken).GetAwaiter().GetResult();
        try
        {
            // Tools and the choke point are built once per session (AD-5, AD-7).
            _toolSettings = _settings.Tools ?? new ToolSettings();
            var activation = new SkillActivation(() => _skillCatalog, () => _toolSettings.MaxResultChars, message =>
            {
                _terminal.WriteError(message);
                _diagnostics!.Write("skill-warning", new { message });
            });
            var skillTool = new ToolFunction(SkillActivation.Name,
                "Activate a skill from the available skills catalog. Returns its complete instructions and base directory. Read resources with Read and execute scripts with Bash when needed.",
                SkillActivation.Schema, "read", (args, ct) =>
                {
                    var context = FunctionInvokingChatClient.CurrentContext;
                    return activation.ActivateAsync(ToolArgs.GetString(args, "name")!, context,
                        (IEnumerable<ChatMessage>?)context?.Messages ?? _session!.Transcript, ct);
                }, preserveSuccessfulResult: true, invocationCompleted: activation.Complete);
            _agentCatalog = deferRepoMap ? AgentTypeCatalog.Default : DiscoverAgents(_earlyDiagnostics);
            _tools = PromptAssembler.BuildToolsParameter(BuiltInTools.Create(_projectRoot, _settings, _currentProfile.EditFormat)
                .Append(skillTool).Append(CreateAgentTool(_agentCatalog)).Concat(McpTools.Create(_mcpConnections)));
            _invalidToolCall = InvalidToolCallTool.Create(_tools.Select(t => t.Name));
            _maxRepairs = _settings.Providers?.MaxRepairs ?? ProvidersSettings.DefaultMaxRepairs;
            _gate = new ModeGate(_projectRoot, _toolSettings.Bash?.ReadOnlyPrefixes) { Mode = initialMode };
            _requestedMode = initialMode;

            _repoMapFactory = repoMapFactory ?? BuildRepoMapAsync;
            // DW-43: a failed map build never stops the session; its diagnostic is logged once the session is bound.
            var (snapshot, repoMapFailure) = repoMap is not null ? (repoMap, null)
                : deferRepoMap ? (RepoMapSnapshot.Empty, null)
                : BuildRepoMapOrFallbackAsync(cancellationToken).GetAwaiter().GetResult();
            _skillCatalog = deferRepoMap ? SkillCatalog.Empty : DiscoverSkills();
            _prefixParts = PromptAssembler.BuildPrefixParts(_projectRoot, _currentProfile, _userHomeOverride, snapshot, _skillCatalog.Text);
            _currentPrefix = PromptAssembler.BuildStablePrefix(_prefixParts);

            // A new session: its file is created lazily, with a header describing the state at that moment (AD-14).
            string sessionId = Guid.CreateVersion7().ToString();
            _store = SessionStore.Create(_sessionFolder, sessionId, () =>
            {
                var hashes = CurrentPrefixHashes();
                _recordedPrefix = hashes;
                return new SessionHeader(sessionId, _projectRoot, _profileName, hashes);
            });
            _session = new Session.Session(_projectRoot, _currentProfile, sessionId, _store, snapshot);
            _sessionCallIds = new HashSet<string>(StringComparer.Ordinal);
            var bound = BindSession(_session, _currentProfile, _sessionCallIds);
            _diagnostics = bound.Diagnostics;
            _hookRunner = bound.HookRunner;
            _toolInvoker = bound.ToolInvoker;
            _currentClient = bound.Client;
            _provider = bound.Provider;
            if (repoMapFailure is not null)
            {
                WriteRepoMapFailure(_diagnostics, repoMapFailure);
            }

            if (!deferRepoMap)
            {
                _mcpDiagnostics.Bind(_diagnostics);
            }
        }
        catch
        {
            try { _provider?.Dispose(); }
            finally
            {
                try { _store?.Dispose(); }
                finally
                {
                    (cancellationToken.IsCancellationRequested ? _mcpConnections.AbortAsync() : _mcpConnections.DisposeAsync())
                        .AsTask().GetAwaiter().GetResult();
                }
            }
            throw;
        }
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
            var promptHookResult = await RunUserPromptSubmitHookAsync(trimmed, cancellationToken).ConfigureAwait(false);
            if (promptHookResult.IsBlocked)
            {
                continue;
            }

            // Normal user prompt: execute turn through TurnLoop (AD-2, AD-5)
            var contextBlocks = PrepareTurnContextBlocks(promptHookResult);

            var turnLoop = new TurnLoop(_session, _currentClient, _terminal, _tools, _toolInvoker);
            var result = await turnLoop.RunTurnAsync(trimmed, _currentPrefix, cancellationToken, contextBlocks).ConfigureAwait(false);

            // Post-turn path, applied to every turn result including an accepted edit turn (whose PlanPath is null).
            while (true)
            {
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

        var promptHookResult = await RunUserPromptSubmitHookAsync(trimmedPrompt, cancellationToken).ConfigureAwait(false);
        if (promptHookResult.IsBlocked)
        {
            return 1;
        }

        var contextBlocks = PrepareTurnContextBlocks(promptHookResult);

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
                PermissionMode: _requestedMode.ToPermissionMode(),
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

    private async Task<MergedHookResult> RunUserPromptSubmitHookAsync(string prompt, CancellationToken cancellationToken)
    {
        var promptContext = new HookContext(
            SessionId: _session.SessionId,
            TranscriptPath: _store.FilePath,
            Cwd: _projectRoot,
            PermissionMode: _requestedMode.ToPermissionMode(),
            Prompt: prompt
        );
        var promptHookResult = await _hookRunner.RunHooksAsync("UserPromptSubmit", promptContext, cancellationToken).ConfigureAwait(false);
        if (promptHookResult.IsBlocked)
        {
            string reason = !string.IsNullOrWhiteSpace(promptHookResult.Reason)
                ? promptHookResult.Reason
                : "Prompt blocked by hook.";
            _terminal.WriteError(reason);
        }

        return promptHookResult;
    }

    private List<string> PrepareTurnContextBlocks(MergedHookResult? promptHookResult = null, string? extraBlock = null)
    {
        var contextBlocks = BeginTurn().ToList();
        if (!string.IsNullOrEmpty(_pendingSessionStartContext))
        {
            contextBlocks.Add(_pendingSessionStartContext);
            _pendingSessionStartContext = null;
        }
        if (!string.IsNullOrWhiteSpace(extraBlock))
        {
            contextBlocks.Add(extraBlock);
        }
        if (!string.IsNullOrWhiteSpace(promptHookResult?.AdditionalContext))
        {
            contextBlocks.Add(HookModels.FormatHookContextBlock(promptHookResult.AdditionalContext));
        }

        return contextBlocks;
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
                PermissionMode: _requestedMode.ToPermissionMode(),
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
            // AD-8: the blocking Stop result's additionalContext rides only on this continuation turn,
            // after any mode block from BeginTurn(); it is rebuilt fresh on every iteration.
            var contextBlocks = BeginTurn().ToList();
            if (!string.IsNullOrWhiteSpace(stopResult.AdditionalContext))
            {
                contextBlocks.Add(HookModels.FormatHookContextBlock(stopResult.AdditionalContext));
            }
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
    /// A UserPromptSubmit hook that blocks the handoff prompt (or throws) also leaves the mode unchanged and runs nothing.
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

        // DW-38: the UserPromptSubmit hook runs under the edit permission mode, but if it blocks (or throws) no edit turn
        // starts, so the mode requested before the handoff is restored; no mode event has been recorded at that point.
        AgentMode previousMode = _requestedMode;
        RequestMode(AgentMode.Edit);

        MergedHookResult promptHookResult;
        try
        {
            promptHookResult = await RunUserPromptSubmitHookAsync(prompt, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            RequestMode(previousMode);
            throw;
        }

        if (promptHookResult.IsBlocked)
        {
            RequestMode(previousMode);
            return (null, null);
        }

        var contextBlocks = PrepareTurnContextBlocks(promptHookResult, AgentModes.PlanContextBlock(content));
        try
        {
            _store.AppendPlanAcceptedEvent(relative);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _terminal.WriteError($"cannot record planAccepted in {_store.FilePath}: {ex.Message}");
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

    /// <summary>
    /// Creates a provider client for <paramref name="profile"/> over <paramref name="callIds"/> and wraps it in the
    /// repair decorator and FICC. Returns the pipeline and the raw provider (which the REPL owns and disposes).
    /// No field is changed; if wrapping fails the new provider is disposed (unless it is the one in use).
    /// </summary>
    private (IChatClient Pipeline, IChatClient Provider) CreateClient(
        Profile profile, ISet<string> callIds, ToolInvoker invoker, DiagnosticsLog diagnostics)
    {
        IChatClient provider = _clientFactory(profile, callIds)
            ?? throw new InvalidOperationException($"The client factory returned no client for profile '{profile.ModelId}'.");
        try
        {
            IChatClient pipeline = FunctionInvocation.Wrap(
                new RepairChatClient(provider, _maxRepairs, a => diagnostics.Write("retry", a)),
                _toolSettings,
                invoker,
                additionalTools: [_invalidToolCall]);
            return (pipeline, provider);
        }
        catch
        {
            DisposeIfNotCurrent(provider);
            throw;
        }
    }

    /// <summary>
    /// Disposes a newly created provider client that is not being kept, unless it is the very instance still in use
    /// (test factories may return one shared client).
    /// </summary>
    private void DisposeIfNotCurrent(IChatClient? provider)
    {
        if (provider != null && !ReferenceEquals(provider, _provider))
        {
            provider.Dispose();
        }
    }

    /// <summary>
    /// <c>/profile &lt;name&gt;</c> (AD-14): builds the new profile, prefix and provider into locals, persists the
    /// <c>profile</c> (and, if the prefix changed, <c>prefix</c>) event in one append when the session file exists,
    /// and only then commits and disposes the replaced provider. Any failure keeps the current profile.
    /// </summary>
    private void SwitchProfile(string profileName)
    {
        IChatClient? newProvider = null;
        Profile resolved;
        string canonicalName;
        PrefixParts parts;
        ChatMessage prefix;
        IChatClient pipeline;
        try
        {
            resolved = ProfileResolver.ResolveProfile(_settings, profileName);
            canonicalName = CanonicalProfileName(profileName);
            parts = PromptAssembler.BuildPrefixParts(_projectRoot, resolved, _userHomeOverride, _session.RepoMap, _skillCatalog.Text);
            prefix = PromptAssembler.BuildStablePrefix(parts);
            (pipeline, newProvider) = CreateClient(resolved, _sessionCallIds, _toolInvoker, _diagnostics);
        }
        catch (Exception ex)
        {
            DisposeIfNotCurrent(newProvider);
            _terminal.WriteError($"Cannot switch to profile '{profileName}': {ex.Message}");
            _terminal.WriteLine("Available profiles:");
            if (_settings.Profiles != null)
            {
                foreach (var name in _settings.Profiles.Keys)
                {
                    _terminal.WriteLine($"  - {name}");
                }
            }
            return;
        }

        // Before the file exists nothing is persisted: its lazily built header captures the committed state.
        PrefixHashes? recordedPrefix = _recordedPrefix;
        if (_store.IsCreated)
        {
            var hashes = PrefixHashes.Compute(_tools, parts.Variant, parts.Instructions, parts.RepoMap, parts.Catalog);
            PrefixHashes? prefixEvent = _recordedPrefix == null || _recordedPrefix.ChangedParts(hashes).Count > 0 ? hashes : null;
            try
            {
                _store.AppendTransitionEvents(canonicalName, prefixEvent);
            }
            catch (Exception ex)
            {
                DisposeIfNotCurrent(newProvider);
                _terminal.WriteError($"cannot record profile switch in {_store.FilePath}: {ex.Message}");
                return;
            }
            recordedPrefix = prefixEvent ?? _recordedPrefix;
        }

        var previousProvider = _provider;
        _currentProfile = resolved;
        _profileName = canonicalName;
        _session.CurrentProfile = resolved;
        _prefixParts = parts;
        _currentPrefix = prefix;
        _recordedPrefix = recordedPrefix;
        _currentClient = pipeline;
        _provider = newProvider;
        if (!ReferenceEquals(previousProvider, newProvider))
        {
            previousProvider.Dispose();
        }

        _terminal.WriteLine($"Switched to profile '{profileName}' for the next turn.");
    }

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
                    _terminal.WriteLine($"Current profile: {_profileName} ({_currentProfile.ModelId})");
                    return false;
                }

                SwitchProfile(profileArg);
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
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    public bool Resume(string? id, string? profileOverride, AgentMode? modeOverride = null, CancellationToken cancellationToken = default) =>
        ResumeAsync(id, profileOverride, modeOverride, cancellationToken).GetAwaiter().GetResult();

    /// <summary>
    /// Resumes a saved session of this project (AD-14) asynchronously and executes SessionStart lifecycle hook.
    /// </summary>
    /// <param name="id">The unique identifier of the session to resume, or null for the latest session.</param>
    /// <param name="profileOverride">An explicit profile name (<c>--profile</c>); otherwise the recorded profile is used.</param>
    /// <param name="modeOverride">An explicit mode (<c>--mode</c>); otherwise the latest recorded mode is restored
    /// (the current mode is kept when none is recorded).</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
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

        // Prepare everything into locals; nothing about the current session changes until the events are persisted.
        IChatClient? newProvider = null;
        bool committed = false;
        Session.Session session;
        string chosenName;
        IReadOnlyList<string> changed;
        try
        {
            string recordedName = loaded.ProfileName;
            string requestedName = profileOverride ?? recordedName;
            if (_settings.Profiles == null || !_settings.Profiles.ContainsKey(requestedName))
            {
                _terminal.WriteError($"profile '{requestedName}' not found; available profiles: {string.Join(", ", _settings.Profiles?.Keys ?? Enumerable.Empty<string>())}");
                return false;
            }

            chosenName = CanonicalProfileName(requestedName);
            Profile profile;
            try
            {
                profile = ProfileResolver.ResolveProfile(_settings, chosenName);
            }
            catch (Exception ex)
            {
                _terminal.WriteError($"Cannot use profile '{chosenName}': {ex.Message}");
                return false;
            }

            var (snapshot, repoMapFailure) = await BuildRepoMapOrFallbackAsync(cancellationToken).ConfigureAwait(false);
            var skillCatalog = DiscoverSkills();
            var agentCatalog = DiscoverAgents(_diagnostics);
            var tools = PromptAssembler.BuildToolsParameter(_tools.Select(t => t.Name == "Agent" ? CreateAgentTool(agentCatalog) : t));
            var parts = PromptAssembler.BuildPrefixParts(_projectRoot, profile, _userHomeOverride, snapshot, skillCatalog.Text);
            var prefix = PromptAssembler.BuildStablePrefix(parts);
            var hashes = PrefixHashes.Compute(tools, parts.Variant, parts.Instructions, parts.RepoMap, parts.Catalog);
            changed = loaded.Prefix.ChangedParts(hashes);

            // AD-3: stripping applies to the in-memory history only; the file keeps the originals.
            string targetOrigin = ChatCompletionsClient.OriginFor(profile);
            var units = loaded.Units.Select(u => u is AssistantExchangeUnit a
                    ? new AssistantExchangeUnit(ReasoningStripper.Strip(a.AssistantMessage, targetOrigin), a.FunctionResults)
                    : u)
                .ToList();

            // DW-2: the resumed session's call ids are unique against everything it already contains.
            var callIds = SeedCallIds(loaded.Units);

            session = new Session.Session(_projectRoot, profile, loaded.Header.SessionId, store, snapshot);
            session.Restore(units);

            var bound = BindSession(session, profile, callIds);
            newProvider = bound.Provider;

            // The commit point: profile and prefix events reach the file together or not at all.
            cancellationToken.ThrowIfCancellationRequested();
            store.AppendTransitionEvents(
                string.Equals(chosenName, recordedName, StringComparison.Ordinal) ? null : chosenName,
                changed.Count > 0 ? hashes : null);

            // Switch over: bind the resumed session, then release what it replaced.
            var previousStore = _store;
            var previousProvider = _provider;

            _store = store;
            _session = session;
            // A parent may have gained children while inactive, including on an earlier adoption by this REPL.
            lock (_childAllocationLock) _childNumbersToRefresh.Add(session.SessionId);
            _currentProfile = profile;
            _profileName = chosenName;
            _skillCatalog = skillCatalog;
            _agentCatalog = agentCatalog;
            _tools = tools;
            _prefixParts = parts;
            _currentPrefix = prefix;
            _recordedPrefix = hashes;
            AgentMode? recordedMode = AgentModes.TryParse(loaded.Mode, out var parsedMode) ? parsedMode : null;
            _announcedMode = recordedMode;
            _requestedMode = modeOverride ?? recordedMode ?? _requestedMode;
            _sessionCallIds = callIds;
            _diagnostics = bound.Diagnostics;
            _hookRunner = bound.HookRunner;
            _toolInvoker = bound.ToolInvoker;
            _currentClient = bound.Client;
            _provider = bound.Provider;
            committed = true;
            if (repoMapFailure is not null)
            {
                WriteRepoMapFailure(_diagnostics, repoMapFailure);
            }

            _mcpDiagnostics.Bind(_diagnostics);

            previousStore.Dispose();
            if (!ReferenceEquals(previousProvider, _provider))
            {
                previousProvider.Dispose();
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (!committed)
        {
            _terminal.WriteError($"cannot resume session {path}: {ex.Message}");
            return false;
        }
        finally
        {
            if (!committed)
            {
                DisposeIfNotCurrent(newProvider);
                store.Dispose();
            }
        }

        if (changed.Count > 0)
        {
            _terminal.WriteError($"prefix changed: {string.Join(", ", changed)} (first request won't hit the cache)");
            _diagnostics.Write("cache", new { reason = "prefix changed", changed });
        }

        _terminal.WriteLine($"Resumed session {session.SessionId} ({session.Transcript.Count} messages, profile '{chosenName}', mode '{_requestedMode.ToWire()}').");

        _sessionStartExecuted = false;
        await EnsureSessionStartAsync("resume", cancellationToken).ConfigureAwait(false);

        return true;
    }

    /// <summary>
    /// Disposes the current provider client, then the session store (releasing the file lock).
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        try
        {
            _provider.Dispose();
        }
        finally
        {
            try { _store.Dispose(); }
            finally { _mcpConnections.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
        }
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// A new call-id set holding every call id and result id in <paramref name="units"/>.
    /// </summary>
    private static HashSet<string> SeedCallIds(IEnumerable<ExchangeUnit> units)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var message in units.SelectMany(u => u.Messages))
        {
            foreach (var content in message.Contents)
            {
                string? id = content switch
                {
                    FunctionCallContent call => call.CallId,
                    FunctionResultContent result => result.CallId,
                    _ => null
                };
                if (!string.IsNullOrEmpty(id))
                {
                    ids.Add(id);
                }
            }
        }
        return ids;
    }

    /// <summary>
    /// Builds a session's diagnostics log, hook runner, tool invoker and client pipeline without touching any field.
    /// </summary>
    private (DiagnosticsLog Diagnostics, HookRunner HookRunner, ToolInvoker ToolInvoker, IChatClient Client, IChatClient Provider) BindSession(
        Session.Session session, Profile profile, ISet<string> callIds)
    {
        var diagnostics = new DiagnosticsLog(_sessionFolder, session.SessionId);
        var hookRunner = _customHookRunner ?? new HookRunner(_settings, executor: _hookExecutor, diagnostics: diagnostics);
        var toolInvoker = new ToolInvoker(_sessionFolder, session.SessionId, _toolSettings, _gate, hookRunner);
        var (pipeline, provider) = CreateClient(profile, callIds, toolInvoker, diagnostics);
        return (diagnostics, hookRunner, toolInvoker, pipeline, provider);
    }

    private PrefixHashes CurrentPrefixHashes() =>
        PrefixHashes.Compute(_tools, _prefixParts.Variant, _prefixParts.Instructions, _prefixParts.RepoMap, _prefixParts.Catalog);

    private sealed class McpDiagnosticRouter(BufferedHookDiagnostics buffer) : IHookDiagnostics
    {
        private readonly object _lock = new();
        private IHookDiagnostics? _target;

        public void Write(string kind, object fields)
        {
            lock (_lock) (_target ?? buffer).Write(kind, fields);
        }

        internal void Bind(IHookDiagnostics target)
        {
            lock (_lock)
            {
                buffer.DrainTo(target);
                _target = target;
            }
        }
    }

    private AgentTypeCatalog DiscoverAgents(IHookDiagnostics? diagnostics) =>
        AgentTypeCatalog.Discover(_projectRoot, _settings, _userHomeOverride, message =>
        {
            _terminal.WriteError(message);
            diagnostics?.Write("agent-warning", new { message });
        });

    private SkillCatalog DiscoverSkills() =>
        SkillCatalog.Discover(_projectRoot, _settings, _userHomeOverride, _xdgConfigHomeOverride, _terminal.WriteError);

    /// <summary>
    /// CLI composition keeps the ignore-respecting walker outside CodeIntel and Session. Unrelated traversal
    /// errors and unreadable files are skipped; a hard failure (e.g. a missing root) throws.
    /// </summary>
    public static async Task<RepoMapSnapshot> BuildRepoMapAsync(string projectRoot, int tokenBudget,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (tokenBudget <= 0) return RepoMapSnapshot.Empty;
        var root = Path.GetFullPath(projectRoot);
        var files = await RepositoryFiles.DiscoverAsync(root, null, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return await new RepoMapBuilder().BuildAsync(root, files, tokenBudget, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs the map factory; any non-cancellation failure prints one warning and yields an empty map (DW-43).
    /// The failure is returned so the caller can log it once a diagnostics log exists.
    /// </summary>
    private async Task<(RepoMapSnapshot Snapshot, Exception? Failure)> BuildRepoMapOrFallbackAsync(
        CancellationToken cancellationToken)
    {
        try
        {
            var snapshot = await _repoMapFactory(_projectRoot, _settings.CodeIntel?.RepoMapTokens ?? 4096, cancellationToken)
                .ConfigureAwait(false);
            return (snapshot ?? RepoMapSnapshot.Empty, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _terminal.WriteError($"warning: repository map unavailable ({ex.GetType().Name}: {ex.Message.ReplaceLineEndings(" ")}); continuing without it");
            return (RepoMapSnapshot.Empty, ex);
        }
    }

    private static void WriteRepoMapFailure(DiagnosticsLog diagnostics, Exception failure) =>
        diagnostics.Write("repoMapFailed", new { exception = failure.GetType().FullName, message = failure.Message });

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
