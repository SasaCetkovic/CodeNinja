using System.Diagnostics.CodeAnalysis;
using System.Security;
using System.Text;
using System.Text.Json.Nodes;
using CodeNinja.Agents;
using CodeNinja.CodeIntel;
using CodeNinja.Decisions;
using CodeNinja.Hooks;
using CodeNinja.Lsp;
using CodeNinja.Mcp;
using CodeNinja.Prompts;
using CodeNinja.Providers;
using CodeNinja.Providers.ChatGpt;
using CodeNinja.Search;
using CodeNinja.Session;
using CodeNinja.Skills;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Cli;

/// <remarks>
///     Use <c>await using</c> with <see cref="ReplFactory.CreateAsync" />: the session file stays locked
///     and background work can outlive the input loop until the REPL is disposed.
/// </remarks>
public partial class Repl : IAsyncDisposable
{
    private const string _ContextTooLongOffer = "the context is too long for the model; type /handoff to continue in a fresh session";
    private const string _PlanQuestion = "Implement in edit mode?";
    private const string _PlanOffer = _PlanQuestion + " [Y/n or type instructions]";
    private const string _DefaultPlanPrompt = "Implement the plan.";
    private readonly AgentTypeDiscovery _agentDiscovery;
    private readonly IAskBrake _askBrake;
    private readonly Lazy<ChatGptSignIn> _chatGptSignIn;
    private readonly IChildRouter _childRouter;

    private readonly Func<Profile, ISet<string>, IChatClient> _clientFactory;

    // A profile switch alone can bring the fill below the threshold by changing the window or estimated prompt size.
    private readonly ContextWarningLatch _contextWarning = new();
    private readonly IHookProcessExecutor? _hookExecutor;

    private readonly HookRunnerFactory _hookRunners;
    private readonly AITool _invalidToolCall;
    private readonly IDecisionRunner _decisions;

    private readonly CancellationTokenSource _lifetime;
    private readonly Lock _loadLock = new();
    private Task _operatorDrain = Task.CompletedTask;
    private readonly Task? _loadTask;
    private readonly ILogger<Repl> _logger;
    private readonly SessionLogContext _logContext;
    private readonly LspManager _lspManager;
    private readonly int _maxRepairs;
    private readonly ProviderPipelineFactory _providerPipelines;
    private McpConnections _mcpConnections;
    private readonly bool _ownsLogContext;
    private readonly bool _ownsMcpConnections;

    private readonly string _projectRoot;

    // Only root requests count toward the context meter, even across /profile switches.
    private readonly PromptTokenTracker _promptTokens = new();
    private readonly PromptLibrary _prompts;
    private readonly string? _systemPromptOverride;

    private readonly Func<string, int, CancellationToken, Task<RepoMapSnapshot>> _repoMapFactory;
    private readonly SensitiveFiles _sensitiveFiles;
    private readonly string _sessionFolder;

    // The shell must stay fixed because the mode blocks, prompt and Skill description all name it.
    private readonly string _shellTool;

    private readonly SkillActivationFactory _skillActivations;
    private readonly SkillDiscovery _skillDiscovery;
    private readonly ISkillHinter _skillHinter;

    // Share one definition cache across Search, Symbols and child searches.
    private readonly SymbolIndex _symbolIndex = new();

    private readonly ITerminal _terminal;
    private readonly ToolActivityRenderer _toolActivity;
    private readonly ToolInvokerFactory _toolInvokers;
    private readonly ToolSettings _toolSettings;
    private readonly string? _userHomeOverride;
    private readonly string? _xdgConfigHomeOverride;
    private AgentTypeCatalog _agentCatalog = AgentTypeCatalog.Default;
    private AgentMode? _announcedMode;
    private ChatMessage _currentPrefix;

    private bool _disposed;

    private Func<bool>? _handOffAfterRound;
    private string? _pendingHandoffContext;
    private int _pendingChatJoin;
    private string? _pendingSessionStartContext;
    private PrefixParts _prefixParts;
    private IChatClient _provider;
    private PrefixHashes? _recordedPrefix;

    private bool _sessionStartExecuted;

    // /config must leave startup-only settings intact.
    private Settings _settings;
    private SkillCatalog _skillCatalog = SkillCatalog.Empty;
    private SessionStore _store;
    private ReplSuggestions? _suggestions;

    internal Repl(
        ReplServices services,
        ILogger<Repl> logger,
        string projectRoot,
        Settings settings,
        Profile initialProfile,
        ITerminal terminal,
        ReplOptions options,
        CancellationToken cancellationToken,
        AsyncStartup startup)
    {
        RejectBothClientFactories(options);
        _projectRoot = projectRoot ?? throw new ArgumentNullException(nameof(projectRoot));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        CurrentProfile = initialProfile ?? throw new ArgumentNullException(nameof(initialProfile));
        _terminal = terminal ?? throw new ArgumentNullException(nameof(terminal));
        _toolActivity = new ToolActivityRenderer(_terminal, _projectRoot);
        _midTurn = new MidTurnInbox(ShowQueued, ShowDelivered);

        CurrentProfileName = options.ProfileName != null ? CanonicalProfileName(options.ProfileName) : FindProfileName(initialProfile);
        _hookExecutor = options.HookExecutor;
        _hookRunners = services.HookRunners;
        _toolInvokers = services.ToolInvokers;
        _providerPipelines = services.ProviderPipelines;
        _agentDiscovery = services.AgentDiscovery;
        _skillDiscovery = services.SkillDiscovery;
        _skillActivations = services.SkillActivations;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _logContext = options.LogContext ?? throw new ArgumentException("ReplFactory.CreateAsync sets the log context.", nameof(options));

        // Children can share the runner because the caller's log scope determines where each decision goes.
        _decisions = options.DecisionEngine is { } engine
            ? services.Decisions.Create(engine, _settings.Jev)
            : services.Decisions.Create(_settings);

        _childRouter = options.ChildRouter ?? new DecisionChildRouter(_decisions, _settings, IsUsableChildProfile);
        _skillHinter = new SkillHinter(_decisions);
        _sensitiveFiles = SensitiveFiles.FromSettings(_projectRoot, _settings);
        _askBrake = new AskBrake(_decisions, _sensitiveFiles);
        _userHomeOverride = options.UserHomeOverride;
        _xdgConfigHomeOverride = options.XdgConfigHomeOverride;
        _prompts = options.Prompts ?? PromptLibrary.BuiltIn;
        _systemPromptOverride = options.SystemPromptOverride;
        _resolveExecutable = options.ResolveExecutable ?? services.ExecutableResolver.Resolve;
        JsonLines = RequireTerminalEventStream(terminal, options.JsonLines);

        // Children and profile switches share the sign-in, but some sessions never need one.
        _chatGptSignIn = new Lazy<ChatGptSignIn>(() => options.ChatGptSignIn ?? services.SignInFactory.Create(line => _terminal.WriteError(DisplayText.Safe(line))));
        _clientFactory = ChooseClientFactory(services, options);
        _sessionFolder = options.SessionFolder ?? SessionPaths.GetSessionFolder(_projectRoot);
        _ownsMcpConnections = startup.OwnsMcpConnections;
        _ownsLogContext = startup.OwnsLogContext;
        _mcpConnections = options.McpConnections ?? (startup.McpConnect is not null
            ? new McpConnections([])
            : throw new ArgumentException("CreateAsync connects the MCP servers first, or has the REPL connect them.", nameof(options)));
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _lspManager = new LspManager(_projectRoot, _settings.Lsp);
        (_tmuxPanes, _statusTmux) = CreateTmuxPanes(options);
        _interactiveTime = options.InteractiveTime ?? TimeProvider.System;
        _questionMinute = options.QuestionMinute ?? TimeSpan.FromMinutes(1);
        _questionTime = options.QuestionTime;
        KeepHerdrOptions(options);

        var placeholders = _settings.Restricted || options.DeferRepoMap || options.BackgroundLoad;
        try
        {
            _harness = startup.Harness;
            _toolSettings = _settings.Tools ?? new ToolSettings();
            _shellTool = BuiltInTools.ShellToolName(_toolSettings);
            Tools = BuildStartupTools(placeholders);
            _invalidToolCall = InvalidToolCallTool.Create(() => Tools.Select(t => t.Name));
            _maxRepairs = _settings.Tools?.MaxRepairs ?? ToolSettings.DefaultMaxRepairs;
            _additionalDirectoryTrusted = _settings.Restricted ? _ => false : options.AdditionalDirectoryTrusted;
            var initialDirs = InitAdditionalDirectories(options.AdditionalDirectories);
            Gate = new ModeGate(
                _projectRoot,
                _toolSettings.Bash?.ReadOnlyPrefixes,
                powerShellReadOnlyPrefixes: _toolSettings.PowerShell?.ReadOnlyPrefixes,
                zshReadOnlyPrefixes: _toolSettings.Zsh?.ReadOnlyPrefixes,
                additionalDirectories: initialDirs)
            {
                Mode = options.InitialMode,
                Restricted = _settings.Restricted,
                HarnessTools = _harness.ToolNames,
                VerifyEnabled = _harness.VerifyEnabled,
                ShellTool = _shellTool
            };

            Mode = options.InitialMode;
            var sensitiveFiles = SensitiveFiles.FromSettings(_projectRoot, _settings);
            _repoMapFactory = options.RepoMapFactory ?? ((root, budget, token) => services.RepoMapSource.BuildAsync(root, budget, sensitiveFiles, _sessionFolder, token));

            var snapshot = options.RepoMap ?? RepoMapSnapshot.Empty;
            BuildStartupPrefix(placeholders, snapshot, resumePlaceholder: options.DeferRepoMap);

            // Resume needs the original /diff baseline; background startup hasn't captured one yet.
            CreateStartupSession(snapshot, placeholders ? null : startup.BaselineTree);
            CreateStartupChat();
            AttachLineEditor();

            // Buffer resume diagnostics until we know which session log they belong to.
            BindStartupSession(startup.RepoMapFailure, bindLog: !options.DeferRepoMap);

            _loadTask = options.BackgroundLoad ? StartBackgroundLoad(startup.McpConnect) : null;
        }
        catch
        {
            ReleaseFailedStart();

            throw;
        }
    }

    private Session.Session Session { get; set; }

    private Profile CurrentProfile { get; set; }

    private string CurrentProfileName { get; set; }

    private IChatClient Client { get; set; }

    private IReadOnlyList<AITool> Tools { get; set; }

    internal ToolInvoker ToolInvoker { get; private set; }

    private HookRunner HookRunner { get; set; } = null!;

    // Keep requests separate from Gate.Mode so a turn in progress retains its original permissions.
    private volatile AgentMode _selectedMode;
    private AgentMode Mode { get => _selectedMode; set => _selectedMode = value; }

    private ModeGate Gate { get; }

    // Providers can reuse call IDs, so check against the entire session, including resumed calls and earlier profiles.
    private ISet<string> SessionCallIds { get; set; }

    private int WarnPercent => _settings.Context?.WarnPercent ?? ContextSettings.DefaultWarnPercent;

    private JsonLinesOutput? JsonLines { get; }

    public async ValueTask DisposeAsync()
    {
        using var logScope = _logger.BeginScope(_logContext);
        if (!BeginDispose())
        {
            return;
        }

        // The initial Agent workers do not belong to the chat scheduler's wake drain. Their cancellation
        // cleanup still uses the room, relay, stores and providers, even after FICC returned a receipt.
        await _operatorDrain;

        if (_loadTask is not null)
        {
            try
            {
                await _loadTask;
            }
            catch (OperationCanceledException)
            {
            }
        }

        if (_suggestions is not null)
        {
            await _suggestions.DrainListingsAsync();
        }

        await ReleaseMcpConnectAsync();

        if (_herdrChatOpening is not null) await _herdrChatOpening;
        if (_herdrPanel is not null) await _herdrPanel.DisposeAsync();

        // Wake runs still need the stores, and interactive panes need the relay until they close.
        await CloseChatAtDisposeAsync();
        await StopInteractiveRelayAsync();

        // Stop the ticker first so nothing redraws the status pane while it closes.
        await StopStatusTickerAsync();
        await CloseTmuxPanesAtDisposeAsync();
        await ReleaseHerdrAsync();
        _lifetime.Dispose();

        try
        {
            if (_provider is IAsyncDisposable asyncProvider)
            {
                await asyncProvider.DisposeAsync();
            }
            else
            {
                _provider.Dispose();
            }
        }
        finally
        {
            try
            {
                _store.Dispose();
            }
            finally
            {
                if (_ownsMcpConnections)
                {
                    await _mcpConnections.DisposeAsync();
                }

                await _lspManager.DisposeAsync();

                if (_ownsLogContext)
                {
                    _logContext.Dispose();
                }
            }
        }

        GC.SuppressFinalize(this);
    }

    /// <remarks>
    ///     Profile checks must not refresh credentials, write files or contact the network.
    ///     A null result does not guarantee the server will accept the credentials.
    /// </remarks>
    public static ChatGptSignInException? SignInProblem(Profile profile, Func<ChatGptSignIn> signIn)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(signIn);

        return ProtocolClientSupport.UsesChatGptSignIn(profile) ? signIn().FindProblem() : null;
    }

    private ChatGptSignInException? SignInProblem(Profile profile)
    {
        return SignInProblem(profile, () => _chatGptSignIn.Value);
    }

    /// <remarks>
    ///     The client takes ownership of <paramref name="handler" />. Only profiles built in code can reach
    ///     the fallback with an unknown protocol because the settings loader rejects unknown values.
    /// </remarks>
    /// <exception cref="ArgumentNullException">A profile whose provider has <c>auth: "chatgpt"</c> and no <paramref name="chatGptSignIn" />.</exception>
    public static IChatClient CreateDefaultClient(Profile profile, ISet<string> sessionCallIds, HttpMessageHandler? handler = null, ChatGptSignIn? chatGptSignIn = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(sessionCallIds);
        if (ProtocolClientSupport.UsesChatGptSignIn(profile))
        {
            ArgumentNullException.ThrowIfNull(chatGptSignIn);
        }

        var httpClient = handler == null ? new HttpClient() : new HttpClient(handler, disposeHandler: true);
        try
        {
            if (ProtocolClientSupport.IsResponses(profile))
            {
                Func<CancellationToken, Task<ChatGptAccess>>? access = ProtocolClientSupport.UsesChatGptSignIn(profile)
                    ? chatGptSignIn!.GetAccessAsync
                    : null;

                return new ResponsesClient(httpClient, profile, access, sessionCallIds: sessionCallIds, disposeHttpClient: true);
            }

            if (ProtocolClientSupport.IsAnthropic(profile))
            {
                return new AnthropicMessagesClient(httpClient, profile, sessionCallIds: sessionCallIds, disposeHttpClient: true);
            }

            return new ChatCompletionsClient(httpClient, profile, sessionCallIds: sessionCallIds, disposeHttpClient: true);
        }
        catch
        {
            httpClient.Dispose();

            throw;
        }
    }

    internal static async Task ReleaseConnectionsAfterFailureAsync(McpConnections connections, Exception failure, CancellationToken cancellationToken)
    {
        try
        {
            await (failure is OperationCanceledException || cancellationToken.IsCancellationRequested
                ? connections.AbortAsync()
                : connections.DisposeAsync());
        }
        catch
        {
            // Suppress secondary cleanup errors to avoid masking initialization exceptions
        }
    }

    internal static void RejectBothClientFactories(ReplOptions options)
    {
        if (options.ClientFactory != null && options.SessionClientFactory != null)
        {
            throw new ArgumentException($"Pass either {nameof(ReplOptions.ClientFactory)} or {nameof(ReplOptions.SessionClientFactory)}, not both.", nameof(options));
        }
    }

    // The one-shot terminal writes responses and the second Ctrl+C error directly to its own event stream.
    private static JsonLinesOutput? RequireTerminalEventStream(ITerminal terminal, JsonLinesOutput? jsonLines)
    {
        if (terminal is OneShotTerminal oneShot && !ReferenceEquals(oneShot.JsonLines, jsonLines))
        {
            throw new ArgumentException("The one-shot terminal's event stream must be the one passed to the Repl.", nameof(jsonLines));
        }

        return jsonLines;
    }

    private Func<Profile, ISet<string>, IChatClient> ChooseClientFactory(ReplServices services, ReplOptions options)
    {
        if (options.SessionClientFactory is { } sessionClientFactory)
        {
            return sessionClientFactory;
        }

        if (options.ClientFactory is { } clientFactory)
        {
            return (p, _) => clientFactory(p);
        }

        return (p, ids) => services.ClientFactory.Create(p, ids, ProtocolClientSupport.UsesChatGptSignIn(p) ? _chatGptSignIn.Value : null);
    }

    private IReadOnlyList<AITool> BuildStartupTools(bool placeholders)
    {
        if (_settings.Restricted)
        {
            return RestrictedTools();
        }

        var skillTool = SkillToolFactory.Create(
            RootSkillActivation(),
            () => Session?.Transcript ?? [],
            _harness.ToolNames is null ? SkillToolFactory.Description(_shellTool) : "Activate a listed skill and return its instructions and base directory.");

        _agentCatalog = placeholders || !_harness.Includes("Agent") ? AgentTypeCatalog.Default : _agentDiscovery.Discover(_projectRoot, _settings, _userHomeOverride);
        var searchRanker = new DecisionSearchRanker(_decisions, _projectRoot);
        var builtInTools = BuiltInTools.Create(_projectRoot, _settings, CurrentProfile.EditFormat, searchRanker, _symbolIndex, _lspManager);

        var candidates = builtInTools.Append(skillTool).Concat(RootChatTools())
            .Concat(McpTools.Create(_mcpConnections, _settings.Mcp?.Exposure)).Append(RootRequestInputTool());
        if (_harness.VerifyEnabled)
        {
            candidates = candidates.Append(VerifyTools.Create(SessionChat.MainAgent, () => _chat?.Room, _toolSettings.Verify));
        }
        if (ArchiveEnabled)
        {
            candidates = candidates.Append(ContextTool.Create(() => Session.Archive!, _toolSettings.EffectiveMaxResultChars));
        }
        return HarnessTools(_harness.Includes("Agent") ? candidates.Append(CreateAgentTool(_agentCatalog)) : candidates);
    }

    [MemberNotNull(nameof(_prefixParts), nameof(_currentPrefix))]
    private void BuildStartupPrefix(bool placeholders, RepoMapSnapshot snapshot, bool resumePlaceholder)
    {
        if (resumePlaceholder)
        {
            // The default profile can be incompatible with the harness even when the saved profile
            // is valid. Resume builds and validates the real prefix before adopting the session.
            _prefixParts = new PrefixParts("", "");
            _currentPrefix = PromptAssembler.BuildStablePrefix(_prefixParts);
            return;
        }

        _skillCatalog = placeholders || !_harness.Includes(SkillActivation.Name) ? SkillCatalog.Empty : _skillDiscovery.Discover(_projectRoot, _settings, _userHomeOverride, _xdgConfigHomeOverride);
        if (!placeholders && _harness.Includes("Agent"))
        {
            // Discovery cannot see the tool registry or skill catalog, so references are checked once both exist.
            _agentDiscovery.WarnUnknownReferences(_agentCatalog, McpTools.OperationNames(Tools), _skillCatalog.Entries.Select(s => s.Name));
        }

        _prefixParts = SessionPrefix(CurrentProfile, snapshot, _skillCatalog);
        _currentPrefix = PromptAssembler.BuildStablePrefix(_prefixParts);
    }

    // The prefix can change before the first write, so compute the header when the file is created.
    [MemberNotNull(nameof(_store), nameof(Session), nameof(SessionCallIds))]
    private void CreateStartupSession(RepoMapSnapshot snapshot, string? baselineTree)
    {
        var sessionId = Guid.CreateVersion7().ToString();
        _store = SessionStore.Create(
            _sessionFolder,
            sessionId,
            () =>
            {
                var hashes = CurrentPrefixHashes();
                _recordedPrefix = hashes;

                return new SessionHeader(sessionId, _projectRoot, CurrentProfileName, hashes);
            },
            baselineTree);

        Session = new Session.Session(_projectRoot, CurrentProfile, sessionId, _store, snapshot);
        SessionCallIds = new HashSet<string>(StringComparer.Ordinal);
    }

    private void AttachLineEditor()
    {
        if (_settings.Restricted || _terminal is not ConsoleTerminal console)
        {
            return;
        }

        _suggestions = new ReplSuggestions(
            _projectRoot,
            _settings,
            () => _skillCatalog,
            p => SignInProblem(p) is null,
            _sessionFolder,
            () => Session?.SessionId,
            _sensitiveFiles,
            effectiveSettings: ConfigSuggestionSettings,
            lifetime: _lifetime.Token,
            currentProfile: () => CurrentProfile);

        console.Suggestions = _suggestions;
        console.Rotate = RotatePrompt;
        console.Editor = EditText;
    }

    [MemberNotNull(nameof(ToolInvoker), nameof(Client), nameof(_provider))]
    private void BindStartupSession(Exception? repoMapFailure, bool bindLog)
    {
        var bound = BindSession(Session, CurrentProfile, CurrentProfileName, SessionCallIds);
        HookRunner = bound.HookRunner;
        ToolInvoker = bound.ToolInvoker;
        Client = bound.Client;
        _provider = bound.Provider;
        if (bindLog)
        {
            BindLog(Session.SessionId);
        }

        if (repoMapFailure is not null)
        {
            LogRepoMapFailure(repoMapFailure);
        }
    }

    private Task StartBackgroundLoad(Func<Action<string>, CancellationToken, Task<McpConnections>>? connect)
    {
        var loadToken = _lifetime.Token;
        StartMcpConnect(connect, loadToken);

        return Task.Run(() => LoadInBackgroundAsync(loadToken), loadToken);
    }

    // ReplFactory releases its MCP connections on failure. No language server starts before the first LSP call.
    private void ReleaseFailedStart()
    {
        try
        {
            if (_chat is { } state) CloseChat(state);
            _provider?.Dispose();
        }
        finally
        {
            try
            {
                _store?.Dispose();
            }
            finally
            {
                _lifetime.Dispose();
            }
        }
    }

    public async Task<int> RunAsync(CancellationToken cancellationToken = default)
    {
        using var logScope = _logger.BeginScope(_logContext);
        StartHerdr();
        ShowInteractiveBanner();

        try
        {
            await EnsureSessionStartAsync("startup", cancellationToken);
            await OpenStatusPaneAsync(cancellationToken);
            await StartInteractiveChatAsync(cancellationToken);
            await StartHerdrPanelAsync();
            StartStatusTicker();
            DecideInteractiveRunners(interactiveRepl: true);
            _midTurnEnabled = true;

            string? pending = null;
            while (!cancellationToken.IsCancellationRequested)
            {
                string? line;
                FollowUpDelivery? delivery = null;

                var directive = TakeGoalDirective();
                if (directive is { } goal)
                {
                    line = goal.Condition;
                }
                else if (pending != null)
                {
                    line = pending;
                    pending = null;
                }
                else if (_midTurn.TakeFollowUp() is { } followUp)
                {
                    EchoFollowUp(followUp);
                    line = followUp.Text;
                    delivery = new FollowUpDelivery(this, followUp);
                    StartChatWindow();
                }
                else if (await TryRunWakeBeforePromptAsync(cancellationToken))
                {
                    // A main wake can queue follow-ups too. Check them before the next wake or prompt.
                    continue;
                }
                else
                {
                    ShowMcpWarnings();
                    line = ReadPromptLine(out var preempted);
                    if (preempted)
                    {
                        continue;
                    }

                    if (line != null)
                    {
                        StartChatWindow();
                    }
                }

                if (line == null)
                {
                    _terminal.WriteLine();
                    break;
                }

                // Leave finished panes visible while the user reads the prompt.
                await CloseTmuxPanesAsync(_lifetime.Token);

                InputOutcome outcome;
                using (var activity = _terminal.BeginActivity())
                {
                    BeginRootRun();
                    try
                    {
                        outcome = await HandleInputAsync(line, directive, delivery, cancellationToken);
                    }
                    finally
                    {
                        EndRootRun();
                    }
                }

                if (outcome.EndsSession)
                {
                    break;
                }

                pending = outcome.PendingInput ?? pending;
            }

            // Warnings may have arrived while the last prompt waited for input.
            ShowMcpWarnings();
        }
        finally
        {
            _midTurnEnabled = false;
            ClearMidTurnQueues();
            ExitHint = FormatExitHint();
        }

        return 0;
    }

    private async Task<InputOutcome> HandleInputAsync(string line, (string Condition, string Input)? goal, FollowUpDelivery? delivery, CancellationToken cancellationToken)
    {
        var trimmed = line.Trim();
        var directive = goal?.Condition;
        if (string.IsNullOrEmpty(trimmed))
        {
            return InputOutcome.Continue;
        }

        // Waiting here lets the user type and run independent commands while the map and catalogs load.
        if (directive != null || !trimmed.StartsWith("/") || !RunsBeforeLoad(trimmed))
        {
            await EnsureLoadedAsync(cancellationToken);
        }

        var prompt = trimmed;
        string? skillName = null;
        if (directive == null && trimmed.StartsWith("/"))
        {
            if (!TryParseSkillCommand(trimmed, out skillName, out var skillPrompt))
            {
                return await RunSlashCommandAsync(trimmed, cancellationToken, delivery);
            }

            prompt = skillPrompt;
        }

        try
        {
            using var checkpoints = await BeginCheckpointsAsync(cancellationToken);
            return await RunPromptAsync(prompt, skillName, directive, goal?.Input ?? line, delivery, cancellationToken);
        }
        catch (WakeDrainCanceledException)
        {
            _midTurn.SaveDrafts(delivery?.Pending);
            _terminal.WriteError("Turn canceled.");
            return InputOutcome.Continue;
        }
    }

    private async Task<InputOutcome> RunSlashCommandAsync(string input, CancellationToken cancellationToken, FollowUpDelivery? delivery = null)
    {
        return await HandleSlashCommandAsync(input, cancellationToken, delivery) ? InputOutcome.End : InputOutcome.Continue;
    }

    private async Task<InputOutcome> RunPromptAsync(
        string prompt,
        string? skillName,
        string? directive,
        string editorInput,
        FollowUpDelivery? delivery,
        CancellationToken cancellationToken)
    {
        var promptHookResult = await RunUserPromptSubmitHookAsync(prompt, cancellationToken);

        if (promptHookResult.IsBlocked)
        {
            return InputOutcome.Continue;
        }

        AssistantExchangeUnit? skillUnit = null;
        if (skillName != null)
        {
            skillUnit = await ActivateSkillAsync(skillName, cancellationToken);

            if (skillUnit == null)
            {
                return InputOutcome.Continue;
            }
        }

        var skillHint = await SkillHintAsync(prompt, cancellationToken);
        var contextBlocks = PrepareTurnContextBlocks(promptHookResult, GoalDirectiveBlock(directive), skillHint);

        if (skillUnit != null)
        {
            ShowSkillCall(skillUnit);
        }

        var drain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_loadLock)
        {
            if (_disposed) return InputOutcome.End;
            _operatorDrain = drain.Task;
        }

        TurnResult result;
        try
        {
            using var active = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
            result = await RunRootTurnAsync(
                prompt,
                contextBlocks,
                skillUnit,
                cancellationToken: active.Token,
                provenance: PromptProvenance.FromEditor(editorInput),
                delivery: delivery,
                operatorTask: true);
        }
        finally
        {
            drain.TrySetResult();
        }

        return _lifetime.IsCancellationRequested ? InputOutcome.End : await FinishTurnAsync(result, cancellationToken);
    }

    // Accepting a plan starts another turn that needs its own Stop hooks and goal check.
    private async Task<InputOutcome> FinishTurnAsync(TurnResult result, CancellationToken cancellationToken)
    {
        var outcome = InputOutcome.Continue;
        while (true)
        {
            result = await HandleStopHooksAsync(result, cancellationToken);
            result = await PursueGoalAsync(result, cancellationToken);
            var completed = await CompleteCheckpointAsync(result, cancellationToken);

            if (!result.IsSuccess || result.PlanPath is not { } plan)
            {
                break;
            }

            var handoff = await OfferPlanHandoffAsync(plan, completed, cancellationToken);
            if (handoff.Command is { } command)
            {
                outcome = await AnswerPlanOfferAsync(command, cancellationToken);
                break;
            }

            if (handoff.Result is not { } editResult)
            {
                break;
            }

            result = editResult;
        }

        return await OperatorTurnEndAsync(result, outcome, cancellationToken);
    }

    // A skill command starts a new turn, so it must wait for the current one to finish.
    private async Task<InputOutcome> AnswerPlanOfferAsync(string command, CancellationToken cancellationToken)
    {
        if (TryParseSkillCommand(command, out _, out _))
        {
            return new InputOutcome(EndsSession: false, PendingInput: command);
        }

        return await RunSlashCommandAsync(command, cancellationToken);
    }

    // TurnLoop already printed the provider's error. Leave the handoff decision to the user.
    private void ShowTurnEnd(TurnResult result)
    {
        if (result.IsSuccess && !result.IsCanceled)
        {
            ShowContextMeter();
        }
        else if (!result.IsCanceled && ContextOverflow.IsContextTooLong(result.Error))
        {
            _terminal.WriteError(_ContextTooLongOffer);
        }
    }

    // Pasted commands can have a line break instead of a space before their arguments.
    private static string CommandWord(string input)
    {
        return input.Split(null, 2)[0];
    }

    private static string[] CommandWords(string input)
    {
        return input.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
    }

    private async Task EnsureLoadedAsync(CancellationToken cancellationToken)
    {
        if (_loadTask is null)
        {
            return;
        }

        if (!_loadTask.IsCompleted)
        {
            _terminal.WriteError(_mcpConnect is { IsCompleted: false } ? "connecting MCP servers…" : "loading repository map…");
            await _loadTask.WaitAsync(cancellationToken);
        }

        ShowMcpWarnings();
    }

    // The line editor cannot redraw after a background write. Keep diagnostics off the terminal
    // and let the session continue with placeholders if loading fails.
    private async Task LoadInBackgroundAsync(CancellationToken cancellationToken)
    {
        try
        {
            // LogDeferredWarnings already reports the map failure.
            var parts = await BuildDeferredPartsAsync(CurrentProfile, Tools, _ => { }, cancellationToken, WithMcpToolsAsync);

            var baseline = await WorkingTreeSnapshots.CaptureAsync(_projectRoot, _sessionFolder, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            lock (_loadLock)
            {
                if (_disposed)
                {
                    return;
                }

                // The baseline reaches the store before anything can create the file: every writer waits for this task.
                _store.SetBaselineTree(baseline.Status == SnapshotStatus.Ok ? baseline.Text : null);
                Session.AdoptRepoMap(parts.Snapshot);
                _skillCatalog = parts.Skills;
                _agentCatalog = parts.Agents;
                Tools = parts.Tools;
                _mcpConnections = parts.Mcp ?? _mcpConnections;
                _prefixParts = parts.Parts;
                _currentPrefix = parts.Prefix;
                LogDeferredWarnings(parts);
                if (baseline.Status == SnapshotStatus.Failed)
                {
                    _logger.BaselineWarning($"/diff baseline not recorded: {baseline.Text}");
                }
            }

            RefreshStatusEstimate();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            lock (_loadLock)
            {
                if (!_disposed)
                {
                    _logger.StartupLoadFailed(ex.GetType().FullName, ex.Message);
                }
            }
        }
    }

    private bool TryParseSkillCommand(string input, [NotNullWhen(true)] out string? name, [NotNullWhen(true)] out string? prompt)
    {
        name = null;
        prompt = null;
        var word = CommandWord(input);
        var command = word.ToLowerInvariant();

        if (command.Length < 2 || IsBuiltInSlashCommand(command))
        {
            return false;
        }

        var skill = command[1..];

        if (!_skillCatalog.Entries.Any(entry => entry.Name == skill))
        {
            return false;
        }

        var text = input[word.Length..].Trim();
        name = skill;
        prompt = text.Length == 0 ? $"Use the {skill} skill." : text;

        return true;
    }

    // A user-invoked skill bypasses tool hooks, but the model still needs the call and result together
    // after the user message.
    private async Task<AssistantExchangeUnit?> ActivateSkillAsync(string name, CancellationToken cancellationToken)
    {
        var activation = RootSkillActivation();
        var result = await activation.ActivateAsync(name, null, Session.Transcript, cancellationToken);
        if (result.StartsWith("error:", StringComparison.Ordinal))
        {
            _terminal.WriteError(DisplayText.Safe(result));
            return null;
        }

        string callId;
        lock (SessionCallIds)
        {
            do
            {
                callId = $"call_{Guid.NewGuid():N}";
            } while (!SessionCallIds.Add(callId));
        }

        var call = new FunctionCallContent(callId, SkillActivation.Name, new Dictionary<string, object?> { ["name"] = name });
        var assistant = new ChatMessage(ChatRole.Assistant, [call])
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [ProtocolClientSupport.OriginKey] = ProtocolClientSupport.OriginFor(CurrentProfile)
            }
        };

        var results = new ChatMessage(ChatRole.Tool, [new FunctionResultContent(callId, result)]);

        return new AssistantExchangeUnit(assistant, [results]);
    }

    private void ShowSkillCall(AssistantExchangeUnit unit)
    {
        var call = unit.AssistantMessage.Contents.OfType<FunctionCallContent>().Single();
        if (Tools.OfType<AIFunction>().FirstOrDefault(tool => tool.Name == SkillActivation.Name) is { } function)
        {
            _toolActivity.Started(new ToolCallStarted(new FunctionInvocationContext(), function, new AIFunctionArguments(call.Arguments)));
        }
    }

    private ContextFill CurrentContextFill()
    {
        return ContextFill.Of(_promptTokens.Last, CurrentProfile.ContextWindow, () => ContextUsage.Total(MeasureContextParts()));
    }

    private IReadOnlyList<ContextPart> MeasureContextParts()
    {
        return ContextUsage.MeasureParts(_prefixParts, Tools, _mcpConnections.Tools, ActiveHistory);
    }

    private void ShowContextMeter()
    {
        var fill = CurrentContextFill();
        _terminal.WriteError(ContextMeter.MeterLine(fill));
        var warnPercent = WarnPercent;
        if (fill.Percent is long percent && _contextWarning.ShouldWarn(percent, warnPercent))
        {
            _terminal.WriteError(ContextMeter.WarningLine(percent, warnPercent));
        }
    }

    private void ShowContext()
    {
        ShowHarness();
        var parts = MeasureContextParts();
        var fill = ContextFill.Of(_promptTokens.Last, CurrentProfile.ContextWindow, () => ContextUsage.Total(parts));
        foreach (var line in ContextUsage.FormatLines(CurrentProfileName, parts, fill))
        {
            _terminal.WriteLine(line);
        }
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
                Session.SessionId,
                _store.FilePath,
                _projectRoot,
                Mode.ToPermissionMode(),
                Source: source
            );

            var result = await HookRunner.RunHooksAsync("SessionStart", context, cancellationToken);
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
            _logger.HookFailed("SessionStart", ex.Message);
        }
    }

    private async Task<MergedHookResult> RunUserPromptSubmitHookAsync(string prompt, CancellationToken cancellationToken)
    {
        var promptContext = new HookContext(
            Session.SessionId,
            _store.FilePath,
            _projectRoot,
            Mode.ToPermissionMode(),
            Prompt: prompt
        );

        var promptHookResult = await HookRunner.RunHooksAsync("UserPromptSubmit", promptContext, cancellationToken);
        if (promptHookResult.IsBlocked)
        {
            _terminal.WriteError(PromptBlockReason(promptHookResult));
        }

        return promptHookResult;
    }

    private static string PromptBlockReason(MergedHookResult result)
    {
        return !string.IsNullOrWhiteSpace(result.Reason) ? result.Reason : "Prompt blocked by hook.";
    }

    private Task<string?> SkillHintAsync(string prompt, CancellationToken cancellationToken)
    {
        return _skillHinter.HintBlockAsync(prompt, _skillCatalog, cancellationToken);
    }

    private List<string> PrepareTurnContextBlocks(MergedHookResult? promptHookResult = null, string? extraBlock = null, string? skillHint = null)
    {
        var contextBlocks = BeginTurn().ToList();
        if (RootReviewWorkflowBlock() is { } workflow)
        {
            contextBlocks.Add(workflow);
        }

        if (!string.IsNullOrEmpty(_pendingHandoffContext))
        {
            contextBlocks.Add(_pendingHandoffContext);
            _pendingHandoffContext = null;
            if (CarriedGoalBlock(extraBlock) is { } goalBlock)
            {
                contextBlocks.Add(goalBlock);
            }
        }

        // After a handoff the new main agent has not seen the old chat.
        if (_pendingChatJoin > 0)
        {
            contextBlocks.Add(SessionChat.JoinBlock(SessionChat.MainAgent, _chat.Room.RosterLine(SessionChat.MainAgent), _pendingChatJoin, ChatToolHints));
            _pendingChatJoin = 0;
        }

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

        if (!string.IsNullOrWhiteSpace(skillHint))
        {
            contextBlocks.Add(skillHint);
        }

        return contextBlocks;
    }

    private async Task<TurnResult> HandleStopHooksAsync(TurnResult initialResult, CancellationToken cancellationToken)
    {
        if (!initialResult.IsSuccess || initialResult.IsCanceled)
        {
            return initialResult;
        }

        var planPath = initialResult.PlanPath;
        var toolCalls = initialResult.ToolCalls;
        var stopHooks = new StopHookLoop<TurnResult>
        {
            Hooks = HookRunner,
            HookEvent = "Stop",
            Context = stopHookActive => new HookContext(
                Session.SessionId,
                _store.FilePath,
                _projectRoot,
                Mode.ToPermissionMode(),
                StopHookActive: stopHookActive),
            Settled = current => !current.IsSuccess || current.IsCanceled,
            ContinueAsync = async (_, stopResult) =>
            {
                var continuationPrompt = StopContinuationPrompt(stopResult, "Stop hook continuation");

                // Reusing the list would repeat the previous Stop hook's context on the next continuation.
                var contextBlocks = BeginTurn().ToList();
                if (!string.IsNullOrWhiteSpace(stopResult.AdditionalContext))
                {
                    contextBlocks.Add(HookModels.FormatHookContextBlock(stopResult.AdditionalContext));
                }

                var continued = await RunRootTurnAsync(continuationPrompt, contextBlocks, handOffAfterRound: _handOffAfterRound,
                    cancellationToken: cancellationToken, provenance: PromptProvenance.Synthetic("stop"));

                if (continued.PlanPath != null)
                {
                    planPath = continued.PlanPath;
                }

                toolCalls += continued.ToolCalls;

                return continued;
            }
        };

        var result = await RunStopHookLoopAsync(initialResult, stopHooks, cancellationToken);

        return result with { PlanPath = planPath, ToolCalls = toolCalls };
    }

    private async Task<PlanHandoff> OfferPlanHandoffAsync(string planPath, TurnArchive.Capture? completed, CancellationToken cancellationToken)
    {
        // Unlike the main prompt, the plan offer cannot be preempted.
        if (await WaitForChildWakeRunsAsync()) throw new WakeDrainCanceledException();
        _terminal.Write(_PlanOffer + " ");
        var answer = ReadOfferLine(_PlanQuestion);

        if (answer?.Trim() is { } command && command.StartsWith('/'))
        {
            return new PlanHandoff(null, command);
        }

        if (ParsePlanAnswer(answer) is not { } accepted)
        {
            return PlanHandoff.Declined;
        }

        var (prompt, provenance) = accepted;
        if (provenance.IsOperatorPrompt) await StartCheckpointAsync(cancellationToken);
        else if (completed != null) await StartCheckpointAsync(cancellationToken, completed);

        var relative = Path.GetRelativePath(Gate.ProjectRoot, planPath).Replace(Path.DirectorySeparatorChar, '/');
        if (ReadPlan(planPath, relative) is not { } content)
        {
            return PlanHandoff.Declined;
        }

        if (await PlanTurnContextBlocksAsync(prompt, content, cancellationToken) is not { } contextBlocks)
        {
            return PlanHandoff.Declined;
        }

        try
        {
            _store.AppendPlanAcceptedEvent(relative);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _terminal.WriteError($"cannot record planAccepted in {_store.FilePath}: {ex.Message}");
        }

        var result = await RunRootTurnAsync(prompt, contextBlocks, cancellationToken: cancellationToken, provenance: provenance);

        return new PlanHandoff(result, null);
    }

    private string? ReadPlan(string planPath, string relative)
    {
        try
        {
            return File.ReadAllText(planPath, Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or SecurityException)
        {
            _terminal.WriteError($"cannot read plan {relative}: {ex.Message}");

            return null;
        }
    }

    // UserPromptSubmit must see edit permissions, but a blocked or aborted handoff must leave the mode unchanged.
    // BeginTurn records the mode only after these checks succeed.
    private async Task<List<string>?> PlanTurnContextBlocksAsync(string prompt, string content, CancellationToken cancellationToken)
    {
        var previousMode = Mode;
        RequestMode(AgentMode.Edit);

        MergedHookResult promptHookResult;
        try
        {
            promptHookResult = await RunUserPromptSubmitHookAsync(prompt, cancellationToken);
        }
        catch
        {
            RequestMode(previousMode);

            throw;
        }

        if (promptHookResult.IsBlocked)
        {
            RequestMode(previousMode);

            return null;
        }

        string? skillHint;
        try
        {
            skillHint = await SkillHintAsync(prompt, cancellationToken);
        }
        catch
        {
            RequestMode(previousMode);

            throw;
        }

        return PrepareTurnContextBlocks(promptHookResult, AgentModes.PlanContextBlock(content), skillHint);
    }

    private static (string Prompt, PromptProvenance Provenance)? ParsePlanAnswer(string? answer)
    {
        if (answer == null)
        {
            return null;
        }

        var trimmed = answer.Trim();

        return trimmed.ToLowerInvariant() switch
        {
            "" or "y" or "yes" => (_DefaultPlanPrompt, PromptProvenance.Synthetic("plan-approval")),
            "n" or "no" => null,
            _ => (trimmed, PromptProvenance.FromEditor(answer))
        };
    }

    private void RequestMode(AgentMode mode)
    {
        if (_harness.ModeError(mode) is { } problem)
        {
            _terminal.WriteError(problem);
            return;
        }
        Mode = mode;
        RefreshStatusView();
    }

    private IReadOnlyList<string> BeginTurn()
    {
        var blocks = new List<string>();
        var mode = Mode;
        Gate.Mode = mode;

        if (_announcedMode != mode)
        {
            try
            {
                _store.AppendModeEvent(mode.ToWire());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _terminal.WriteError($"cannot record mode in {_store.FilePath}: {ex.Message}");
            }

            _announcedMode = mode;
            blocks.Add(ModeBlock(mode));
        }

        if (TakePendingDirsContextBlock() is { } dirsBlock)
        {
            blocks.Add(dirsBlock);
        }

        return blocks;
    }

    // Diagnostics must run inside the repair loop to count each provider request separately.
    private ClientPipeline CreateClient(
        Profile profile,
        ISet<string> callIds,
        ToolInvoker invoker,
        Action<ProviderCallRecord>? onProviderCall = null,
        ContextArchive? archive = null)
    {
        var provider = _clientFactory(profile, callIds)
                       ?? throw new InvalidOperationException($"The client factory returned no client for profile '{profile.Model}'.");

        try
        {
            var repair = _providerPipelines.Repair(_providerPipelines.Diagnostics(provider, onProviderCall), _maxRepairs);
            IChatClient pipeline = FunctionInvocation.Wrap(
                WithModelMeter(archive == null ? repair : new ArchiveChatClient(repair, archive, _terminal.WriteError)),
                _toolSettings,
                invoker,
                [_invalidToolCall]);

            return new ClientPipeline(pipeline, provider);
        }
        catch
        {
            DisposeIfNotCurrent(provider);
            throw;
        }
    }

    // Test factories may return the same client that's still in use.
    private void DisposeIfNotCurrent(IChatClient? provider)
    {
        if (provider != null && !ReferenceEquals(provider, _provider))
        {
            provider.Dispose();
        }
    }

    internal static async Task<string?> CaptureBaselineAsync(string projectRoot, string sessionFolder, ITerminal terminal, CancellationToken cancellationToken)
    {
        var result = await WorkingTreeSnapshots.CaptureAsync(projectRoot, sessionFolder, cancellationToken);
        if (result.Status == SnapshotStatus.Failed)
        {
            terminal.WriteError($"warning: /diff baseline not recorded: {DisplayText.Safe(result.Text)}");
        }

        return result.Status == SnapshotStatus.Ok ? result.Text : null;
    }

    private Task<string?> CaptureBaselineAsync(CancellationToken cancellationToken)
    {
        return _settings.Restricted ? Task.FromResult<string?>(null) : CaptureBaselineAsync(_projectRoot, _sessionFolder, _terminal, cancellationToken);
    }

    private async Task ShowDiffAsync(CancellationToken cancellationToken)
    {
        var check = await WorkingTreeSnapshots.CheckAsync(_projectRoot, cancellationToken);
        var result = check.Status != SnapshotStatus.Ok
            ? check
            : _store.BaselineTree is { } baseline
                ? await WorkingTreeSnapshots.DiffAsync(_projectRoot, _sessionFolder, baseline, cancellationToken)
                : null;

        switch (result)
        {
            case null:
                _terminal.WriteLine("No baseline was recorded for this session.");

                break;
            case { Status: SnapshotStatus.NotGit }:
                _terminal.WriteLine("Not a git repository.");

                break;
            case { Status: SnapshotStatus.Failed }:
                _terminal.WriteError($"cannot show diff: {DisplayText.Safe(result.Text)}");

                break;
            case { Text.Length: 0 }:
                _terminal.WriteLine("No changes since the session started.");

                break;
            default:
                foreach (var line in WorkingTreeSnapshots.DisplayLines(result.Text))
                {
                    _terminal.WriteLine(_terminal.UseColor ? TerminalStyle.StyleDiffLine(line) : line);
                }

                break;
        }
    }

    // Disposal and background adoption share the lock so the loader cannot write to a store being released.
    private bool BeginDispose()
    {
        lock (_loadLock)
        {
            if (_disposed)
            {
                return false;
            }

            _disposed = true;
            _lifetime.Cancel();
        }

        return true;
    }

    private static HashSet<string> SeedCallIds(IEnumerable<ExchangeUnit> units)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var message in units.SelectMany(u => u.Messages))
        {
            foreach (var content in message.Contents)
            {
                var id = content switch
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

    // A failed bind must leave the current session usable.
    private BoundSession BindSession(Session.Session session, Profile profile, string profileName, ISet<string> callIds)
    {
        var hookRunner = _hookRunners.Create(_settings, _askBrake, _hookExecutor);
        var toolInvoker = _toolInvokers.Create(_sessionFolder, session.SessionId, _toolSettings, Gate, hookRunner);

        toolInvoker.SetLoopLimit(profile.LoopLimit, profileName);
        toolInvoker.ResultSuffixWithSteers = RootToolResultSuffix;
        toolInvoker.ObserveWrite = ObserveTurnWrite;
        toolInvoker.Mutations = () => _chat?.MainMutations;
        toolInvoker.CaptureFileChanges = _terminal.RendersToolActivity;
        if (_terminal.RendersToolActivity)
        {
            toolInvoker.CallStarted += _toolActivity.Started;
            toolInvoker.CallCompleted += _toolActivity.Completed;
        }
        if (ArchiveEnabled)
        {
            session.Archive = new ContextArchive(session, _terminal.WriteError);
            toolInvoker.SuccessfulOutput = session.Archive.Capture;
        }
        var (pipeline, provider) = CreateClient(profile, callIds, toolInvoker, RecordRootProviderCall, session.Archive);

        return new BoundSession(hookRunner, toolInvoker, pipeline, provider);
    }

    private void BindLog(string sessionId)
    {
        _logContext.Bind(_sessionFolder, sessionId);
        _logger.SessionLogBound(sessionId, _logContext.FilePath ?? string.Empty);
    }

    // Callers must stop the old chat's wake runs first. Keep fallible work after the commit point:
    // until then the caller still owns the new store and provider and may dispose them on failure.
    private void SwitchSession(
        SessionStore store,
        Session.Session session,
        ISet<string> callIds,
        PrefixHashes hashes,
        BoundSession bound,
        ref bool committed,
        Action? adopt = null,
        bool carryChat = false)
    {
        var previousStore = _store;
        var previousProvider = _provider;
        _store = store;
        Session = session;
        _reviewUnitsChecked = 0;
        _reviewWorkflowCommitted = false;
        SessionCallIds = callIds;
        _recordedPrefix = hashes;
        HookRunner = bound.HookRunner;
        ToolInvoker = bound.ToolInvoker;
        Client = bound.Client;
        _provider = bound.Provider;
        _promptTokens.Reset();
        _contextWarning.Rearm();
        committed = true;
        try
        {
            BindLog(session.SessionId);
        }
        catch
        {
            // Diagnostics never break a turn: the switch completes even when its log cannot be bound.
        }

        ClearMidTurnQueues();
        SwapChat(session.SessionId, carryChat);
        adopt?.Invoke();

        previousStore.Dispose();
        if (!ReferenceEquals(previousProvider, _provider))
        {
            try
            {
                previousProvider.Dispose();
            }
            catch (Exception ex)
            {
                // The new session is already active. Don't report a failed switch or skip its announcement.
                _terminal.WriteError($"warning: could not close the previous provider ({ex.GetType().Name}).");
            }
        }

        RestartStatusSession();
        RestartHerdrSession();
    }

    private PrefixHashes CurrentPrefixHashes()
    {
        return PrefixHashes.Compute(Tools, _prefixParts);
    }

    // A Skill call can warn while sibling calls run, so the printed warning takes the tool activity lock.
    private SkillActivation RootSkillActivation()
    {
        return _skillActivations.Create(() => _skillCatalog, () => _toolSettings.EffectiveMaxResultChars, message => _toolActivity.WriteStatus(message));
    }

    private void LogRepoMapFailure(Exception failure)
    {
        _logger.RepoMapFailed(failure.GetType().FullName, failure.Message);
    }

    private async Task<DeferredParts> BuildDeferredPartsAsync(
        Profile profile,
        IReadOnlyList<AITool> tools,
        Action<string> repoMapWarning,
        CancellationToken cancellationToken,
        Func<IReadOnlyList<AITool>, Task<(IReadOnlyList<AITool> Tools, McpConnections? Connections)>>? addMcp = null)
    {
        if (_settings.Restricted)
        {
            return RestrictedParts(profile, tools);
        }

        var (snapshot, repoMapFailure) = await RepoMapHelper.BuildOrFallbackAsync(_repoMapFactory, _projectRoot, _harness.MapTokens, repoMapWarning, cancellationToken);
        McpConnections? connections = null;
        if (addMcp is not null)
        {
            (tools, connections) = await addMcp(tools);
        }

        var skillWarnings = new List<string>();
        var skillCatalog = _harness.Includes(SkillActivation.Name)
            ? _skillDiscovery.Discover(_projectRoot, _settings, _userHomeOverride, _xdgConfigHomeOverride, skillWarnings)
            : SkillCatalog.Empty;
        var agentWarnings = new List<string>();
        var agentCatalog = _harness.Includes("Agent")
            ? _agentDiscovery.Discover(_projectRoot, _settings, _userHomeOverride, agentWarnings)
            : AgentTypeCatalog.Default;
        var newTools = HarnessTools(tools.Select(t => t.Name == "Agent" ? CreateAgentTool(agentCatalog) : t));
        if (_harness.Includes("Agent"))
        {
            _agentDiscovery.WarnUnknownReferences(agentCatalog, McpTools.OperationNames(newTools), skillCatalog.Entries.Select(s => s.Name), agentWarnings);
        }
        var parts = SessionPrefix(profile, snapshot, skillCatalog, newTools);

        var prefix = PromptAssembler.BuildStablePrefix(parts);
        var hashes = PrefixHashes.Compute(newTools, parts);

        return new DeferredParts(snapshot, repoMapFailure, skillCatalog, skillWarnings, agentCatalog, agentWarnings, newTools, parts, prefix, hashes, connections);
    }

    // Logging before adoption could send resume warnings to the previous session's log.
    private void LogDeferredWarnings(DeferredParts parts)
    {
        if (parts.RepoMapFailure is not null)
        {
            LogRepoMapFailure(parts.RepoMapFailure);
        }

        _skillDiscovery.Log(parts.SkillWarnings);
        _agentDiscovery.Log(parts.AgentWarnings);
    }

    private string CanonicalProfileName(string name)
    {
        return ProfileResolver.CanonicalProfileName(_settings, name);
    }

    private string FindProfileName(Profile profile)
    {
        if (!string.IsNullOrEmpty(profile.Name) && ProfileResolver.Find(_settings, profile.Name) is { } named)
        {
            return named.Name;
        }

        return _settings.DefaultProfile ?? profile.Model ?? "default";
    }

    internal sealed record AsyncStartup(
        HarnessPolicy Harness,
        Exception? RepoMapFailure,
        bool OwnsMcpConnections,
        string? BaselineTree,
        bool OwnsLogContext,
        Func<Action<string>, CancellationToken, Task<McpConnections>>? McpConnect = null);

    private sealed record BoundSession(
        HookRunner HookRunner,
        ToolInvoker ToolInvoker,
        IChatClient Client,
        IChatClient Provider);

    private sealed record ClientPipeline(IChatClient Pipeline, IChatClient Provider);

    private sealed record PlanHandoff(TurnResult? Result, string? Command)
    {
        public static readonly PlanHandoff Declined = new(null, null);
    }

    private sealed record InputOutcome(bool EndsSession, string? PendingInput)
    {
        public static readonly InputOutcome Continue = new(EndsSession: false, PendingInput: null);
        public static readonly InputOutcome End = new(EndsSession: true, PendingInput: null);
    }

    private sealed record DeferredParts(
        RepoMapSnapshot Snapshot,
        Exception? RepoMapFailure,
        SkillCatalog Skills,
        IReadOnlyList<string> SkillWarnings,
        AgentTypeCatalog Agents,
        IReadOnlyList<string> AgentWarnings,
        IReadOnlyList<AITool> Tools,
        PrefixParts Parts,
        ChatMessage Prefix,
        PrefixHashes Hashes,
        McpConnections? Mcp = null);
}
