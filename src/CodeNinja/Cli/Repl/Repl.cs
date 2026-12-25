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

/// <summary>
///     Interactive REPL loop for CodeNinja sessions.
///     Supports streaming answers, reasoning visibility toggle, profile switching, session resume,
///     help, and session exit. Each session is persisted to its JSONL file.
/// </summary>
/// <remarks>
///     A REPL is built only by <see cref="ReplFactory.CreateAsync" />: it connects the MCP servers, builds the repository
///     map and captures the <c>/diff</c> baseline without blocking. It owns a session-lifetime token, linked to the token
///     <see cref="ReplFactory.CreateAsync" /> was given: the background startup load and the line editor's file listing run under it.
///     Ending the session (Ctrl+D or end of input, <c>/exit</c>, Ctrl+C on an empty line) unwinds the caller's
///     <c>await using</c>: <see cref="DisposeAsync" /> cancels that token, waits for the background load, and then releases
///     the provider client, the session file lock, owned MCP connections, the language servers and the diagnostics log.
///     Its diagnostics events go to the log of its root <see cref="SessionLogContext" />, bound to the current session:
///     each entry point (<see cref="ReplFactory.CreateAsync" />, <see cref="RunAsync" />, <see cref="RunOneShotAsync" />,
///     <see cref="ResumeAsync" /> and <see cref="DisposeAsync" />) runs in that context's log scope, and a child runs in
///     a scope of its own (<see cref="BeginChild" />).
/// </remarks>
public partial class Repl : IAsyncDisposable
{
    /// <summary>The line after an interactive turn the provider rejected as too long.</summary>
    private const string _ContextTooLongOffer = "the context is too long for the model; type /handoff to continue in a fresh session";
    private const string _PlanQuestion = "Implement in edit mode?";
    private const string _PlanOffer = _PlanQuestion + " [Y/n or type instructions]";
    private const string _DefaultPlanPrompt = "Implement the plan.";
    private readonly AgentTypeDiscovery _agentDiscovery;
    private readonly IAskBrake _askBrake;
    private readonly Lazy<ChatGptSignIn> _chatGptSignIn;
    private readonly IChildRouter _childRouter;

    private readonly Func<Profile, ISet<string>, IChatClient> _clientFactory;

    // Armed for each new or resumed session; warns once each time the fill crosses context.warnPercent. It re-arms when
    // the fill falls below the threshold after a prompt, or right after a /profile switch that puts it there, through the
    // new profile's window or, for an estimated fill, its prompt.
    private readonly ContextWarningLatch _contextWarning = new();

    // The hook process executor a test passed (ReplOptions.HookExecutor); the container's when null.
    private readonly IHookProcessExecutor? _hookExecutor;

    private readonly HookRunnerFactory _hookRunners;
    private readonly AITool _invalidToolCall;
    private readonly IDecisionRunner _decisions;

    // The session lifetime: linked to CreateAsync's token and canceled when disposal begins (BeginDispose). The background
    // load and the line editor's file listing run under it.
    private readonly CancellationTokenSource _lifetime;

    // The background startup load: the deferred parts built off the critical path, adopted under _loadLock exactly once.
    // Null unless the REPL was created with a background load.
    private readonly Lock _loadLock = new();
    private readonly Task? _loadTask;

    // The REPL's own events; the scope they are logged in says which session log they reach.
    private readonly ILogger<Repl> _logger;

    // The root session-log context: unbound (buffering) until the first session binds, then bound to the current one.
    private readonly SessionLogContext _logContext;

    // The session's language servers, shared by the LSP tool of the session and its children; started lazily.
    private readonly LspManager _lspManager;
    private readonly int _maxRepairs;
    private readonly ProviderPipelineFactory _providerPipelines;
    // The connections whose tools the session has: an empty set until a background start's load adopts its own.
    private McpConnections _mcpConnections;
    private readonly bool _ownsLogContext;
    private readonly bool _ownsMcpConnections;

    private readonly string _projectRoot;

    // The root session's last provider-reported prompt tokens. Only pipelines built by BindSession and
    // SwitchProfile record into it, never a child's; a /profile switch keeps it and a committed resume resets it.
    private readonly PromptTokenTracker _promptTokens = new();

    // Resolves the prompt variant at every prefix build: startup, /profile, resume and fresh children.
    private readonly PromptLibrary _prompts;

    private readonly Func<string, int, CancellationToken, Task<RepoMapSnapshot>> _repoMapFactory;

    // The sensitive-file denylist (defaults plus search.sensitiveFiles) every ask brake filters its state with.
    private readonly SensitiveFiles _sensitiveFiles;

    private readonly string _sessionFolder;

    // The session's one shell tool, Bash or PowerShell (tools.shell), fixed at startup: the mode blocks, the prompt variant
    // and the Skill description name it.
    private readonly string _shellTool;

    private readonly SkillActivationFactory _skillActivations;
    private readonly SkillDiscovery _skillDiscovery;
    private readonly ISkillHinter _skillHinter;

    // Shared by the session's Search and Symbols tools and by each child's Search tool (one definition cache).
    private readonly SymbolIndex _symbolIndex = new();

    private readonly ITerminal _terminal;

    // Shows the main session's tool calls and owns the lock child status lines share.
    private readonly ToolActivityRenderer _toolActivity;
    private readonly ToolInvokerFactory _toolInvokers;
    private readonly ToolSettings _toolSettings;
    private readonly string? _userHomeOverride;
    private readonly string? _xdgConfigHomeOverride;
    private AgentTypeCatalog _agentCatalog = AgentTypeCatalog.Default;
    private AgentMode? _announcedMode;
    private ChatMessage _currentPrefix;

    private bool _disposed;

    // During a one-shot run, asked after each answered round whether to stop the turn for a handoff; null in the REPL.
    private Func<bool>? _handOffAfterRound;

    // The <cn-context kind="handoff"> block a session started by /handoff carries in its first user message.
    private string? _pendingHandoffContext;

    // How many messages a handoff carried into the session chat: its first user message tells main of them; 0 for none.
    private int _pendingChatJoin;
    private string? _pendingSessionStartContext;
    private PrefixParts _prefixParts;
    private IChatClient _provider;
    private PrefixHashes? _recordedPrefix;

    private bool _sessionStartExecuted;

    // Replaced only by /config, which swaps in the new values of the live keys (ReplConfig.cs) and nothing else.
    private Settings _settings;
    private SkillCatalog _skillCatalog = SkillCatalog.Empty;
    private SessionStore _store;

    /// <summary>
    ///     Composes the REPL from what <see cref="ReplFactory.CreateAsync" /> prepared; it never blocks. Only
    ///     <see cref="ReplFactory.CreateAsync" /> calls it, in the log scope of <see cref="ReplOptions.LogContext" />.
    /// </summary>
    /// <param name="services">The process's services; each set <see cref="ReplOptions" /> member wins over its service.</param>
    /// <param name="logger">The REPL's own events, which <see cref="ReplFactory" /> was given by the container.</param>
    /// <param name="options">
    ///     The optional parts, with <see cref="ReplOptions.McpConnections" /> connected, <see cref="ReplOptions.LogContext" />
    ///     set, and <see cref="ReplOptions.RepoMap" /> built unless the start defers the map or loads it in the background.
    /// </param>
    /// <param name="cancellationToken">
    ///     <see cref="ReplFactory.CreateAsync" />'s token, which the session-lifetime token is linked to.
    /// </param>
    /// <param name="startup">
    ///     What <see cref="ReplFactory.CreateAsync" /> prepared: the map's failure, whether the REPL owns the connections and
    ///     the <c>/diff</c> baseline.
    /// </param>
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

        // A given name is stored as its settings key, like the switch line and resume.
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

        // One runner for the session and its children: each decision (search.rerank, subagent.route, skill.hint,
        // hook.askBrake, claude.dialog, input.escalate, input.reply) is logged in the scope of the session or child that asks.
        _decisions = options.DecisionEngine is { } engine
            ? services.Decisions.Create(engine, _settings.Jev)
            : services.Decisions.Create(_settings);

        // A profile that needs a ChatGPT sign-in nobody made, or a harness whose CLI is not on PATH, is no route candidate,
        // like one whose ${VAR} is unset.
        _childRouter = options.ChildRouter ?? new DecisionChildRouter(_decisions, _settings, IsUsableChildProfile);
        _skillHinter = new SkillHinter(_decisions);
        _sensitiveFiles = SensitiveFiles.FromSettings(_projectRoot, _settings);
        _askBrake = new AskBrake(_decisions, _sensitiveFiles);
        _userHomeOverride = options.UserHomeOverride;
        _xdgConfigHomeOverride = options.XdgConfigHomeOverride;
        _prompts = options.Prompts ?? PromptLibrary.BuiltIn;
        _resolveExecutable = options.ResolveExecutable ?? services.ExecutableResolver.Resolve;
        JsonLines = RequireTerminalEventStream(terminal, options.JsonLines);

        // One sign-in for every client this REPL creates (the session's, each /profile switch's and each child's) and
        // for every sign-in check. Unless the caller passed one, it is made when the first profile that needs it is
        // used, and its warnings go to the terminal's error output.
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
        _claudeTime = options.ClaudeTime ?? TimeProvider.System;
        _questionMinute = options.QuestionMinute ?? TimeSpan.FromMinutes(1);
        KeepHerdrOptions(options);

        // Both deferred starts construct with placeholders; only the background one fills them in itself.
        var placeholders = options.DeferRepoMap || options.BackgroundLoad;
        try
        {
            // Tools and the choke point are built once per session.
            _toolSettings = _settings.Tools ?? new ToolSettings();
            _shellTool = BuiltInTools.ShellToolName(_toolSettings);
            Tools = BuildStartupTools(placeholders);
            _invalidToolCall = InvalidToolCallTool.Create(() => Tools.Select(t => t.Name));
            _maxRepairs = _settings.Tools?.MaxRepairs ?? ToolSettings.DefaultMaxRepairs;
            var initialDirs = InitAdditionalDirectories(options.AdditionalDirectories);
            Gate = new ModeGate(
                _projectRoot,
                _toolSettings.Bash?.ReadOnlyPrefixes,
                powerShellReadOnlyPrefixes: _toolSettings.PowerShell?.ReadOnlyPrefixes,
                additionalDirectories: initialDirs) { Mode = options.InitialMode };

            Mode = options.InitialMode;
            var sensitiveFiles = SensitiveFiles.FromSettings(_projectRoot, _settings);
            _repoMapFactory = options.RepoMapFactory ?? ((root, budget, token) => services.RepoMapSource.BuildAsync(root, budget, sensitiveFiles, _sessionFolder, token));

            // A failed map build never stops the session; its diagnostic is logged once the session is bound.
            // CreateAsync built the map unless this start defers it, which constructs with the empty placeholder.
            var snapshot = options.RepoMap ?? RepoMapSnapshot.Empty;
            BuildStartupPrefix(placeholders, snapshot);

            // A new session's /diff baseline, captured by CreateAsync; a resume placeholder adopts the resumed
            // session's instead, and a background start supplies it on adoption, before the file exists.
            CreateStartupSession(snapshot, placeholders ? null : startup.BaselineTree);
            CreateStartupChat();
            AttachLineEditor();

            // A background start is a normal new session: its log binds now, and the startup warnings discovered later
            // go straight to it. Only a resume placeholder leaves the log buffering until the adopted session binds it.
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

    /// <summary>
    ///     The name (settings key) of the current profile, as recorded in the session file.
    /// </summary>
    private string CurrentProfileName { get; set; }

    /// <summary>
    ///     The client turns run through: the profile's protocol client wrapped in the repair decorator and FICC with the choke point.
    /// </summary>
    private IChatClient Client { get; set; }

    /// <summary>
    ///     The session's tools parameter (part of the stable prefix), sorted by name.
    /// </summary>
    private IReadOnlyList<AITool> Tools { get; set; }

    private ToolInvoker ToolInvoker { get; set; }

    /// <summary>
    ///     The session's hook runner executing lifecycle and tool hooks.
    /// </summary>
    private HookRunner HookRunner { get; set; } = null!;

    /// <summary>
    ///     The requested mode: the one the next prompt's turn runs in (a mode command or Shift+Tab applies at the next prompt).
    /// </summary>
    private AgentMode Mode { get; set; }

    /// <summary>
    ///     The session's mode gate, shared by every choke point this REPL builds; its mode is set at the start of each turn.
    /// </summary>
    private ModeGate Gate { get; }

    /// <summary>
    ///     The current session's tool-call id set: passed to every provider client created by the default factory or
    ///     a <c>sessionClientFactory</c>, so a provider-reused call id is replaced even across <c>/profile</c> switches.
    ///     Clients from the legacy <c>clientFactory</c> never receive it. A resume starts a new set seeded with the restored
    ///     calls' and results' ids.
    /// </summary>
    private ISet<string> SessionCallIds { get; set; }

    /// <summary>The effective <c>context.warnPercent</c>: the setting, or its default.</summary>
    private int WarnPercent => _settings.Context?.WarnPercent ?? ContextSettings.DefaultWarnPercent;

    /// <summary>The one-shot event stream with <c>--output-format jsonl</c>; null in text mode and in the REPL.</summary>
    private JsonLinesOutput? JsonLines { get; }

    /// <summary>
    ///     Ends the session, once: cancels the session-lifetime token (the background load and the file listing stop),
    ///     waits for a background load (it never faults; a canceled one is observed here, so no exception goes unobserved)
    ///     and its MCP connect, closes the chat (its claude children's panes, then the claude relay), closes the sub-agent
    ///     tmux panes, releases the Herdr pane, then disposes the provider client,
    ///     the session store (releasing the file lock), owned MCP connections, the language servers and the diagnostics log.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        using var logScope = _logger.BeginScope(_logContext);
        if (!BeginDispose())
        {
            return;
        }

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

        await ReleaseMcpConnectAsync();

        // Before the stores are released: the wake runs end, the chat closes and its children are disposed; the claude
        // children's panes close, and then the relay stops.
        await CloseChatAtDisposeAsync();
        await StopClaudeRelayAsync();

        // Before the store is released; a failed tmux command is logged and changes nothing else. The status pane's
        // ticker stops first, so nothing redraws it while it closes.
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

                // A context the caller gave stays its owner's to close.
                if (_ownsLogContext)
                {
                    _logContext.Dispose();
                }
            }
        }

        GC.SuppressFinalize(this);
    }

    /// <summary>
    ///     Why <paramref name="profile" /> cannot be used for want of a ChatGPT sign-in: null when it does not sign its
    ///     requests with one (its provider has <c>auth: "chatgpt"</c>), or when <paramref name="signIn" /> can be tried
    ///     (<see cref="ChatGptSignIn.FindProblem" />). It reads the credential files and nothing else: no network, no
    ///     refresh, no write. A missing sign-in is treated wherever an unset <c>${VAR}</c> key is.
    /// </summary>
    public static ChatGptSignInException? SignInProblem(Profile profile, Func<ChatGptSignIn> signIn)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(signIn);

        return ProtocolClientSupport.UsesChatGptSignIn(profile) ? signIn().FindProblem() : null;
    }

    /// <summary><see cref="SignInProblem(Profile, Func{ChatGptSignIn})" /> against this REPL's one sign-in.</summary>
    private ChatGptSignInException? SignInProblem(Profile profile)
    {
        return SignInProblem(profile, () => _chatGptSignIn.Value);
    }

    /// <summary>
    ///     The default provider client, and the one place that picks the protocol client: a <see cref="ResponsesClient" />
    ///     for a profile whose <c>protocol</c> is <c>responses</c>, an <see cref="AnthropicMessagesClient" /> for
    ///     <c>anthropic</c> (both ignoring case), and a <see cref="ChatCompletionsClient" /> for every other value. A settings
    ///     file can only name one of <see cref="Profile.Protocols" /> or a blank value (the loader rejects the rest), so the
    ///     fallback matters only for a <see cref="Profile" /> built in code. The client owns (and disposes) its
    ///     <see cref="HttpClient" /> and synthesizes ids against <paramref name="sessionCallIds" />.
    /// </summary>
    /// <param name="handler">The HTTP handler (disposed with the client); a default handler when null.</param>
    /// <param name="chatGptSignIn">
    ///     The sign-in a profile whose provider has <c>auth: "chatgpt"</c> signs its requests with, required for such a profile.
    ///     Other profiles never use it.
    /// </param>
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

    /// <summary>
    ///     Releases the MCP connections a failed <see cref="ReplFactory.CreateAsync" /> made: aborted after a cancellation,
    ///     otherwise disposed. A secondary cleanup error is suppressed so it cannot mask the initialization exception.
    /// </summary>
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

    /// <summary>
    ///     Rejects <paramref name="options" /> that set both <see cref="ReplOptions.ClientFactory" /> and
    ///     <see cref="ReplOptions.SessionClientFactory" />.
    /// </summary>
    internal static void RejectBothClientFactories(ReplOptions options)
    {
        if (options.ClientFactory != null && options.SessionClientFactory != null)
        {
            throw new ArgumentException($"Pass either {nameof(ReplOptions.ClientFactory)} or {nameof(ReplOptions.SessionClientFactory)}, not both.", nameof(options));
        }
    }

    /// <summary>
    ///     The one-shot event stream, checked against the terminal's: a one-shot terminal writes response text and the
    ///     second Ctrl+C's error to its own stream, so it must be this one.
    /// </summary>
    private static JsonLinesOutput? RequireTerminalEventStream(ITerminal terminal, JsonLinesOutput? jsonLines)
    {
        if (terminal is OneShotTerminal oneShot && !ReferenceEquals(oneShot.JsonLines, jsonLines))
        {
            throw new ArgumentException("The one-shot terminal's event stream must be the one passed to the Repl.", nameof(jsonLines));
        }

        return jsonLines;
    }

    /// <summary>
    ///     The provider-client factory: <see cref="ReplOptions.SessionClientFactory" />, else the legacy
    ///     <see cref="ReplOptions.ClientFactory" /> (whose clients never get the call-id set), else the injected
    ///     <see cref="IChatClientFactory" />, given this REPL's sign-in for a profile that needs one.
    /// </summary>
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

    /// <summary>
    ///     The session's tools parameter: the built-in tools, the Skill tool, the Agent tool for the agent types (discovered
    ///     now into <see cref="_agentCatalog" />, unless the start uses placeholders), the chat tools, the MCP servers' tools
    ///     and <c>RequestInput</c>.
    /// </summary>
    private IReadOnlyList<AITool> BuildStartupTools(bool placeholders)
    {
        var skillTool = SkillToolFactory.Create(
            RootSkillActivation(),
            () => Session?.Transcript ?? [],
            SkillToolFactory.Description(_shellTool));

        _agentCatalog = placeholders ? AgentTypeCatalog.Default : _agentDiscovery.Discover(_projectRoot, _settings, _userHomeOverride);
        var searchRanker = new DecisionSearchRanker(_decisions, _projectRoot);
        var builtInTools = BuiltInTools.Create(_projectRoot, _settings, CurrentProfile.EditFormat, searchRanker, _symbolIndex, _lspManager);

        return PromptAssembler.BuildToolsParameter(builtInTools.Append(skillTool).Append(CreateAgentTool(_agentCatalog)).Concat(RootChatTools())
            .Concat(McpTools.Create(_mcpConnections)).Append(RootRequestInputTool()));
    }

    /// <summary>
    ///     The startup skill catalog, the agent reference check and the stable prefix over <paramref name="snapshot" />; a
    ///     start with placeholders discovers nothing. Startup skill warnings stay off the terminal: like the startup agent
    ///     warnings, they are logged before the log binds, so they drain into the new session log when it does.
    /// </summary>
    [MemberNotNull(nameof(_prefixParts), nameof(_currentPrefix))]
    private void BuildStartupPrefix(bool placeholders, RepoMapSnapshot snapshot)
    {
        _skillCatalog = placeholders ? SkillCatalog.Empty : _skillDiscovery.Discover(_projectRoot, _settings, _userHomeOverride, _xdgConfigHomeOverride);
        if (!placeholders)
        {
            // Discovery cannot see the tool registry or skill catalog, so references are checked once both exist.
            _agentDiscovery.WarnUnknownReferences(_agentCatalog, Tools.Select(t => t.Name), _skillCatalog.Entries.Select(s => s.Name));
        }

        _prefixParts = PromptAssembler.BuildPrefixParts(_projectRoot, CurrentProfile, _userHomeOverride, snapshot, _skillCatalog.Text, prompts: _prompts, shellTool: _shellTool);
        _currentPrefix = PromptAssembler.BuildStablePrefix(_prefixParts);
    }

    /// <summary>
    ///     The startup session and its empty call-id set. Its file is created lazily, with a header describing the state at
    ///     that moment and <paramref name="baselineTree" /> as its <c>/diff</c> baseline.
    /// </summary>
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

    /// <summary>On a console, the line editor's suggestions, its Shift+Tab rotation and its Ctrl+G editor.</summary>
    private void AttachLineEditor()
    {
        if (_terminal is not ConsoleTerminal console)
        {
            return;
        }

        console.Suggestions = new ReplSuggestions(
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

        console.Rotate = RotatePrompt;
        console.Editor = EditText;
    }

    /// <summary>
    ///     Binds the startup session's hook runner, invoker and client and, with <paramref name="bindLog" />, its log, which
    ///     drains what was logged before; then logs the map's failure.
    /// </summary>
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

    /// <summary>
    ///     Starts the MCP connect, when the REPL connects its servers itself, and the background startup load, on the thread
    ///     pool, under the session-lifetime token.
    /// </summary>
    private Task StartBackgroundLoad(Func<Action<string>, CancellationToken, Task<McpConnections>>? connect)
    {
        var loadToken = _lifetime.Token;
        StartMcpConnect(connect, loadToken);

        return Task.Run(() => LoadInBackgroundAsync(loadToken), loadToken);
    }

    /// <summary>
    ///     Releases what a failed construction made: the provider client, the session store and the lifetime token source.
    ///     <see cref="ReplFactory.CreateAsync" /> releases the MCP connections it made. The LSP manager starts no server before the
    ///     first LSP call, so it holds nothing to release yet.
    /// </summary>
    private void ReleaseFailedStart()
    {
        try
        {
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
            DecideInteractiveClaude(interactiveRepl: true);
            _midTurnEnabled = true;

            // The next input when it is not typed: a skill command answered at the plan offer, run once the turn it answered has finished.
            string? pending = null;
            while (!cancellationToken.IsCancellationRequested)
            {
                string? line;

                // A goal set by /goal (typed, or answered at the plan offer) runs its condition as the next prompt.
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
                else if (TakeFollowUp() is { } followUp)
                {
                    var safe = DisplayText.Safe(followUp);
                    _terminal.WriteLine(_terminal.UseColor
                        ? TerminalStyle.StyleSubmittedCommand(Prompt, safe)
                        : $"{Prompt}{safe}");
                    line = followUp;
                    StartChatWindow();
                }
                else
                {
                    // Wake runs come first: the prompt is drawn once none is running or startable, and one preempts its read.
                    await RunWakeRunsBeforePromptAsync(cancellationToken);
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

                // Null input indicates EOF / Ctrl+D
                if (line == null)
                {
                    _terminal.WriteLine();
                    break;
                }

                // A finished sub-agent's tmux pane stays open at the prompt, until the next line is submitted.
                await CloseTmuxPanesAsync(_lifetime.Token);

                InputOutcome outcome;
                using (var activity = _terminal.BeginActivity())
                {
                    BeginRootRun();
                    try
                    {
                        outcome = await HandleInputAsync(line, directive, cancellationToken);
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

            // Warnings kept while the last prompt waited, when the session ends there.
            ShowMcpWarnings();
        }
        finally
        {
            ExitHint = FormatExitHint();
        }

        return 0;
    }

    /// <summary>
    ///     One submitted line: nothing for blank input, a built-in command, or a prompt (typed, a skill command or
    ///     the goal <paramref name="goal" />) whose turn runs with its post-turn path.
    /// </summary>
    private async Task<InputOutcome> HandleInputAsync(string line, (string Condition, string Input)? goal, CancellationToken cancellationToken)
    {
        var trimmed = line.Trim();
        var directive = goal?.Condition;
        if (string.IsNullOrEmpty(trimmed))
        {
            return InputOutcome.Continue;
        }

        // A background start's prompt is shown before the map and catalogs exist; a prompt, a skill command and
        // every command that reads them wait for the load here, not before ReadLine.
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
                return await RunSlashCommandAsync(trimmed, cancellationToken);
            }

            prompt = skillPrompt;
        }

        return await RunPromptAsync(prompt, skillName, directive, goal?.Input ?? line, cancellationToken);
    }

    /// <summary>Runs a built-in command, or reports an unknown one, and whether the session ends.</summary>
    private async Task<InputOutcome> RunSlashCommandAsync(string input, CancellationToken cancellationToken)
    {
        return await HandleSlashCommandAsync(input, cancellationToken) ? InputOutcome.End : InputOutcome.Continue;
    }

    /// <summary>
    ///     A prompt's turn: the UserPromptSubmit hook (a block ends it there), the activation of a skill command's skill, the
    ///     skill hint and the context blocks, then the turn through <see cref="TurnLoop" /> and its post-turn path.
    /// </summary>
    private async Task<InputOutcome> RunPromptAsync(string prompt, string? skillName, string? directive, string editorInput, CancellationToken cancellationToken)
    {
        // UserPromptSubmit hook
        var promptHookResult = await RunUserPromptSubmitHookAsync(prompt, cancellationToken);

        if (promptHookResult.IsBlocked)
        {
            return InputOutcome.Continue;
        }

        // A skill command activates its skill only once the prompt may go ahead.
        AssistantExchangeUnit? skillUnit = null;
        if (skillName != null)
        {
            skillUnit = await ActivateSkillAsync(skillName, cancellationToken);

            if (skillUnit == null)
            {
                return InputOutcome.Continue;
            }
        }

        // Normal user prompt: execute turn through TurnLoop
        var skillHint = await SkillHintAsync(prompt, cancellationToken);
        var contextBlocks = PrepareTurnContextBlocks(promptHookResult, GoalDirectiveBlock(directive), skillHint);

        if (skillUnit != null)
        {
            ShowSkillCall(skillUnit);
        }

        var result = await RunRootTurnAsync(prompt, contextBlocks, skillUnit, cancellationToken: cancellationToken,
            provenance: PromptProvenance.FromEditor(editorInput));

        return await FinishTurnAsync(result, cancellationToken);
    }

    /// <summary>
    ///     The post-turn path, applied to every turn result including an accepted edit turn (whose PlanPath is null): the
    ///     Stop hooks, the goal loop and the plan offer, then the context meter or the too-long offer. A command answered
    ///     at the plan offer can end the session, or become the pending input.
    /// </summary>
    private async Task<InputOutcome> FinishTurnAsync(TurnResult result, CancellationToken cancellationToken)
    {
        var outcome = InputOutcome.Continue;
        while (true)
        {
            result = await HandleStopHooksAsync(result, cancellationToken);
            result = await PursueGoalAsync(result, cancellationToken);

            if (!result.IsSuccess || result.PlanPath is not { } plan)
            {
                break;
            }

            var handoff = await OfferPlanHandoffAsync(plan, cancellationToken);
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

        if (!outcome.EndsSession)
        {
            if (!result.IsSuccess || result.IsCanceled)
            {
                DropMidTurnQueuesOnAbort();
            }

            ShowTurnEnd(result);
        }

        return outcome;
    }

    /// <summary>
    ///     A <c>/</c>-prefixed answer to the plan offer: a skill command becomes the pending input, run once this turn has
    ///     finished; any other command runs now.
    /// </summary>
    private async Task<InputOutcome> AnswerPlanOfferAsync(string command, CancellationToken cancellationToken)
    {
        if (TryParseSkillCommand(command, out _, out _))
        {
            return new InputOutcome(EndsSession: false, PendingInput: command);
        }

        return await RunSlashCommandAsync(command, cancellationToken);
    }

    /// <summary>
    ///     The end of an interactive prompt's post-turn path: the context meter after a success; after a too-long rejection,
    ///     whose error TurnLoop has printed, only the handoff offer, never a handoff.
    /// </summary>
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

    /// <summary>
    ///     The command word of <paramref name="input" />: its text up to the first whitespace character
    ///     (<see cref="char.IsWhiteSpace(char)" />, e.g. a space, tab or line break), so a pasted <c>/command</c> followed by
    ///     a line break names the command alone.
    /// </summary>
    private static string CommandWord(string input)
    {
        return input.Split(null, 2)[0];
    }

    /// <summary>The whitespace-separated words of <paramref name="input" />, the command word first.</summary>
    private static string[] CommandWords(string input)
    {
        return input.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>
    ///     Waits for a background start's load (map, catalogs, MCP tools, prefix and baseline), which is adopted by the time
    ///     its task completes, then prints the MCP warnings kept meanwhile. Prints one line to stderr only when it has to wait:
    ///     <c>connecting MCP servers…</c> while the background connect runs, else <c>loading repository map…</c>; a
    ///     synchronous start and a resume placeholder return at once.
    /// </summary>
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

    /// <summary>
    ///     The background start's load: builds the deferred parts and captures the <c>/diff</c> baseline, then adopts them
    ///     under <see cref="_loadLock" /> unless the REPL was disposed meanwhile. It never writes to the terminal (the line
    ///     editor cannot redraw after a foreign write) and never faults: the map's own failure is logged on adoption,
    ///     cancellation ends it silently, and any other failure leaves the placeholders with one diagnostics record.
    /// </summary>
    private async Task LoadInBackgroundAsync(CancellationToken cancellationToken)
    {
        try
        {
            // The map warning text is dropped: the failure itself is logged once below. The MCP servers connect meanwhile.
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

    /// <summary>
    ///     Whether <paramref name="input" /> is <c>/&lt;skill-name&gt; [text]</c>: its first word, ignoring case, is not a
    ///     built-in command and names a skill in the session's catalog. The prompt is <c>text</c>, or
    ///     <c>Use the &lt;skill-name&gt; skill.</c> when it is blank.
    /// </summary>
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

    /// <summary>
    ///     The user's <c>Skill</c> call for <c>/&lt;skill-name&gt;</c>: an assistant <c>Skill</c> call
    ///     <c>{"name": …}</c> and its result from <see cref="SkillActivation.ActivateAsync" />, the text the model would get
    ///     (<c>Skill already loaded</c> included), as one unit for the turn to commit after its user message. No hook runs
    ///     for it. On an activation error, prints the error to stderr and returns null, so nothing is sent.
    /// </summary>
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

    /// <summary>Shows the user's <c>Skill</c> call as tool activity, like a call the model makes.</summary>
    private void ShowSkillCall(AssistantExchangeUnit unit)
    {
        var call = unit.AssistantMessage.Contents.OfType<FunctionCallContent>().Single();
        if (Tools.OfType<AIFunction>().FirstOrDefault(tool => tool.Name == SkillActivation.Name) is { } function)
        {
            _toolActivity.Started(new ToolCallStarted(new FunctionInvocationContext(), function, new AIFunctionArguments(call.Arguments)));
        }
    }

    /// <summary>
    ///     The root session's context fill: the last provider-reported prompt tokens, or the sum of the estimated parts
    ///     when no request has reported them; the window is the current profile's <c>contextWindow</c>.
    /// </summary>
    private ContextFill CurrentContextFill()
    {
        return ContextFill.Of(_promptTokens.Last, CurrentProfile.ContextWindow, () => ContextUsage.Total(MeasureContextParts()));
    }

    private IReadOnlyList<ContextPart> MeasureContextParts()
    {
        return ContextUsage.MeasureParts(_prefixParts, Tools, _mcpConnections.Tools, Session.Transcript);
    }

    /// <summary>
    ///     After an interactive prompt's post-turn path, one meter line on stderr and, with a window, the warning when
    ///     the fill crosses <c>context.warnPercent</c>, which offers <c>/handoff</c>. Display-only: never in
    ///     the transcript, the session file, a request or a diagnostics record.
    /// </summary>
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

    /// <summary>
    ///     <c>/context</c>: each part of the context with its estimated tokens and window share, and the total, on
    ///     stdout. Display-only.
    /// </summary>
    private void ShowContext()
    {
        var parts = MeasureContextParts();
        var fill = ContextFill.Of(_promptTokens.Last, CurrentProfile.ContextWindow, () => ContextUsage.Total(parts));
        foreach (var line in ContextUsage.FormatLines(CurrentProfileName, parts, fill))
        {
            _terminal.WriteLine(line);
        }
    }

    /// <summary>
    ///     Records a root-session request's prompt tokens for the context meter and, in a jsonl one-shot run, writes its
    ///     <c>usage</c> event.
    /// </summary>
    private void RecordRootProviderCall(ProviderCallRecord record)
    {
        _promptTokens.Record(record);
        RecordStatusTokens();
        JsonLines?.Usage(record);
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

    /// <summary>
    ///     The <c>skill.hint</c> block for a user prompt that starts a turn, or null. Runs after an unblocked
    ///     UserPromptSubmit hook against the current catalog; never for Stop-hook continuations or child turns.
    /// </summary>
    private Task<string?> SkillHintAsync(string prompt, CancellationToken cancellationToken)
    {
        return _skillHinter.HintBlockAsync(prompt, _skillCatalog, cancellationToken);
    }

    /// <param name="skillHint">The turn's <c>skill-hint</c> block, appended after every other block.</param>
    private List<string> PrepareTurnContextBlocks(MergedHookResult? promptHookResult = null, string? extraBlock = null, string? skillHint = null)
    {
        var contextBlocks = BeginTurn().ToList();

        // A session started by /handoff: the handoff block follows the mode block in its first user message, and the goal block of a goal still set follows it.
        if (!string.IsNullOrEmpty(_pendingHandoffContext))
        {
            contextBlocks.Add(_pendingHandoffContext);
            _pendingHandoffContext = null;
            if (CarriedGoalBlock(extraBlock) is { } goalBlock)
            {
                contextBlocks.Add(goalBlock);
            }
        }

        // A chat a handoff carried: main learns of its earlier messages as a joining child does.
        if (_pendingChatJoin > 0)
        {
            contextBlocks.Add(SessionChat.JoinBlock(SessionChat.MainAgent, _chat.Room.RosterLine(SessionChat.MainAgent), _pendingChatJoin));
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

    /// <summary>
    ///     The root session's <c>Stop</c> hooks after a successful turn, each blocking one continuing the turn with its
    ///     reason as the prompt. The result carries the latest plan path any of those turns wrote, and the tool calls of
    ///     them all.
    /// </summary>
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

                // The blocking Stop result's additionalContext rides only on this continuation turn,
                // after any mode block from BeginTurn(); it is rebuilt fresh on every iteration.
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

    /// <summary>
    ///     The plan→edit handoff: asks <see cref="_PlanOffer" />; on acceptance reads the plan, switches to edit mode,
    ///     records <c>planAccepted</c> after the <c>mode</c> event and runs an edit turn whose user message carries the plan
    ///     in a <c>&lt;cn-context kind="plan"&gt;</c> block, returning that turn's result. A decline (or EOF) leaves the mode
    ///     unchanged and runs nothing; a <c>/</c>-prefixed answer declines too and is returned as the slash command to handle.
    ///     A UserPromptSubmit hook that blocks the handoff prompt (or throws) also leaves the mode unchanged and runs nothing.
    /// </summary>
    private async Task<PlanHandoff> OfferPlanHandoffAsync(string planPath, CancellationToken cancellationToken)
    {
        // The offer is never preempted: a child's wake run ends before it is asked.
        await WaitForChildWakeRunsAsync();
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

    /// <summary>The plan file's text; null when it cannot be read, which prints one line.</summary>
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

    /// <summary>
    ///     The accepted plan's edit turn context blocks, with <paramref name="content" /> in the <c>plan</c> block: requests
    ///     edit mode, then runs the UserPromptSubmit hook and the skill hint. The hook runs under the edit permission mode,
    ///     but if it blocks (null) or throws, no edit turn starts, so the mode requested before the handoff is restored; no
    ///     mode event has been recorded at that point.
    /// </summary>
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
            // Only cancellation escapes the hint; no edit turn starts, so the previous mode is restored as for the hook.
            RequestMode(previousMode);

            throw;
        }

        return PrepareTurnContextBlocks(promptHookResult, AgentModes.PlanContextBlock(content), skillHint);
    }

    /// <summary>
    ///     The edit turn's prompt for an offer answer, or null for a decline: empty/<c>y</c>/<c>yes</c> →
    ///     <see cref="_DefaultPlanPrompt" />; <c>n</c>/<c>no</c> or EOF → null; any other text → that text, trimmed.
    /// </summary>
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

    /// <summary>
    ///     Records the mode for the next prompt's turn; a turn in progress keeps the mode it started with.
    /// </summary>
    private void RequestMode(AgentMode mode)
    {
        Mode = mode;
        RefreshStatusView();
    }

    /// <summary>
    ///     Applies the requested mode to the gate for the turn about to start. When it differs from the mode last
    ///     announced to this session's model, records a <c>mode</c> event (before the user message) and returns the
    ///     <c>&lt;cn-context kind="mode"&gt;</c> block for that user message; also includes a
    ///     <c>&lt;cn-context kind="dirs"&gt;</c> block whenever the session's additional directories changed.
    /// </summary>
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
            blocks.Add(mode.ContextBlock(_shellTool));
        }

        if (TakePendingDirsContextBlock() is { } dirsBlock)
        {
            blocks.Add(dirsBlock);
        }

        return blocks;
    }

    /// <summary>
    ///     Creates a provider client for <paramref name="profile" /> over <paramref name="callIds" /> and wraps it in the
    ///     provider-diagnostics decorator (innermost: one <c>provider</c> event per request), the repair decorator and FICC. Returns the pipeline and the raw provider (which the REPL owns and disposes).
    ///     No field is changed; if wrapping fails the new provider is disposed (unless it is the one in use).
    /// </summary>
    /// <param name="onProviderCall">
    ///     Also gets each request's record: root-session pipelines pass one for the context meter
    ///     and the jsonl <c>usage</c> events, and a child's pipeline passes one for its own <c>usage</c> events.
    /// </param>
    private ClientPipeline CreateClient(
        Profile profile,
        ISet<string> callIds,
        ToolInvoker invoker,
        Action<ProviderCallRecord>? onProviderCall = null)
    {
        var provider = _clientFactory(profile, callIds)
                       ?? throw new InvalidOperationException($"The client factory returned no client for profile '{profile.Model}'.");

        try
        {
            IChatClient pipeline = FunctionInvocation.Wrap(
                _providerPipelines.Repair(_providerPipelines.Diagnostics(provider, onProviderCall), _maxRepairs),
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

    /// <summary>
    ///     Disposes a newly created provider client that is not being kept, unless it is the very instance still in use
    ///     (test factories may return one shared client).
    /// </summary>
    private void DisposeIfNotCurrent(IChatClient? provider)
    {
        if (provider != null && !ReferenceEquals(provider, _provider))
        {
            provider.Dispose();
        }
    }

    /// <summary>
    ///     Snapshots the working tree as a new session's <c>/diff</c> baseline and returns its tree id; null outside
    ///     a git work tree, or after a failure, which prints one warning to stderr. The session continues either way.
    /// </summary>
    internal static async Task<string?> CaptureBaselineAsync(string projectRoot, string sessionFolder, ITerminal terminal, CancellationToken cancellationToken)
    {
        var result = await WorkingTreeSnapshots.CaptureAsync(projectRoot, sessionFolder, cancellationToken);
        if (result.Status == SnapshotStatus.Failed)
        {
            terminal.WriteError($"warning: /diff baseline not recorded: {DisplayText.Safe(result.Text)}");
        }

        return result.Status == SnapshotStatus.Ok ? result.Text : null;
    }

    /// <summary>This project's <see cref="CaptureBaselineAsync(string, string, ITerminal, CancellationToken)" />, for a fresh session started by <c>/handoff</c> or <c>/clear</c>.</summary>
    private Task<string?> CaptureBaselineAsync(CancellationToken cancellationToken)
    {
        return CaptureBaselineAsync(_projectRoot, _sessionFolder, _terminal, cancellationToken);
    }

    /// <summary>
    ///     <c>/diff</c>: every change between the current session's baseline (after a resume, the resumed session's
    ///     original one) and the working tree now, as git's unified diff on stdout; one line when the project is not a git
    ///     work tree, the session has no baseline or nothing changed, and one stderr line when the snapshot or the diff fails.
    ///     Display-only: nothing reaches the transcript, a tool result or the session file.
    /// </summary>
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

    /// <summary>
    ///     Marks the REPL disposed, once, and cancels the session-lifetime token under <see cref="_loadLock" />, so a
    ///     background load still in progress can no longer adopt into the store about to be released and the file listing
    ///     stops; the caller then waits for the load (it never faults) so nothing of it outlives the REPL. Returns false
    ///     when the REPL was already disposed.
    /// </summary>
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

    /// <summary>
    ///     A new call-id set holding every call id and result id in <paramref name="units" />.
    /// </summary>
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

    /// <summary>
    ///     Builds a session's hook runner, tool invoker and client pipeline without touching any field. The invoker reports
    ///     its calls to the tool activity renderer and stops repeats at the profile's <c>loopLimit</c>; children build their
    ///     own, unobserved invokers.
    /// </summary>
    private BoundSession BindSession(Session.Session session, Profile profile, string profileName, ISet<string> callIds)
    {
        var hookRunner = _hookRunners.Create(_settings, _askBrake, _hookExecutor);
        var toolInvoker = _toolInvokers.Create(_sessionFolder, session.SessionId, _toolSettings, Gate, hookRunner);

        toolInvoker.SetLoopLimit(profile.LoopLimit, profileName);
        toolInvoker.ResultSuffixWithSteers = RootToolResultSuffix;
        toolInvoker.CallStarted += _toolActivity.Started;
        toolInvoker.CallCompleted += _toolActivity.Completed;
        var (pipeline, provider) = CreateClient(profile, callIds, toolInvoker, RecordRootProviderCall);

        return new BoundSession(hookRunner, toolInvoker, pipeline, provider);
    }

    /// <summary>
    ///     Binds the root log context to <paramref name="sessionId" />'s <c>.log.jsonl</c>: what was buffered drains into
    ///     it, and from now on the REPL's events, and those of the scopes it begins, are written there.
    /// </summary>
    private void BindLog(string sessionId)
    {
        _logContext.Bind(_sessionFolder, sessionId);
        _logger.SessionLogBound(sessionId, _logContext.FilePath ?? string.Empty);
    }

    /// <summary>
    ///     Switches this REPL to <paramref name="session" /> (a resume or a fresh session, never the startup bind). Up to
    ///     the commit point it only assigns fields: the store, session, call-id set, recorded prefix and the
    ///     <paramref name="bound" /> pipeline, then a fill that starts unreported and an armed warning. Then
    ///     <paramref name="committed" /> turns true, the root log context binds the new session's log (closing the old one,
    ///     after which the lines go to the new file), the old session's chat closes and the new one's is opened (loaded from
    ///     its file when it has one, or, with <paramref name="carryChat" />, continuing the closed one), <paramref name="adopt" />
    ///     sets the caller's own fields, and the old store and the provider it replaced are released. The caller has ended
    ///     the old chat's wake runs (<see cref="StopChatWakeRunsAsync" />).
    /// </summary>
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

        // The old session's chat closes (its wake runs have ended), and the new one's takes its place.
        ClearMidTurnQueues();
        SwapChat(session.SessionId, carryChat);
        adopt?.Invoke();

        previousStore.Dispose();
        if (!ReferenceEquals(previousProvider, _provider))
        {
            previousProvider.Dispose();
        }

        RestartStatusSession();
        RestartHerdrSession();
    }

    private PrefixHashes CurrentPrefixHashes()
    {
        return PrefixHashes.Compute(Tools, _prefixParts);
    }

    // The root session's Skill activation: its body-size warning is printed as well as logged (by SkillActivation). A
    // Skill call can warn while sibling calls run, so the printed warning takes the tool activity lock.
    private SkillActivation RootSkillActivation()
    {
        return _skillActivations.Create(() => _skillCatalog, () => _toolSettings.EffectiveMaxResultChars, message => _toolActivity.WriteStatus(message));
    }

    /// <summary>Logs <paramref name="failure" />, the map build's, as the session's <c>repoMapFailed</c> event.</summary>
    private void LogRepoMapFailure(Exception failure)
    {
        _logger.RepoMapFailed(failure.GetType().FullName, failure.Message);
    }

    /// <summary>
    ///     Builds the <see cref="DeferredParts" /> for <paramref name="profile" /> from <paramref name="tools" /> (whose Agent
    ///     tool is replaced, and which <paramref name="addMcp" /> extends once the map is built); the single source of truth
    ///     for the resume and background-load fill-ins. Discovery warnings are collected, not printed; a failed map build
    ///     prints through <paramref name="repoMapWarning" /> only.
    /// </summary>
    private async Task<DeferredParts> BuildDeferredPartsAsync(
        Profile profile,
        IReadOnlyList<AITool> tools,
        Action<string> repoMapWarning,
        CancellationToken cancellationToken,
        Func<IReadOnlyList<AITool>, Task<(IReadOnlyList<AITool> Tools, McpConnections? Connections)>>? addMcp = null)
    {
        var (snapshot, repoMapFailure) = await RepoMapHelper.BuildOrFallbackAsync(_repoMapFactory, _projectRoot, _settings.CodeIntel?.RepoMapTokens ?? 4096, repoMapWarning, cancellationToken);
        McpConnections? connections = null;
        if (addMcp is not null)
        {
            (tools, connections) = await addMcp(tools);
        }

        var skillWarnings = new List<string>();
        var skillCatalog = _skillDiscovery.Discover(_projectRoot, _settings, _userHomeOverride, _xdgConfigHomeOverride, skillWarnings);
        var agentWarnings = new List<string>();
        var agentCatalog = _agentDiscovery.Discover(_projectRoot, _settings, _userHomeOverride, agentWarnings);
        var newTools = PromptAssembler.BuildToolsParameter(tools.Select(t => t.Name == "Agent" ? CreateAgentTool(agentCatalog) : t));
        _agentDiscovery.WarnUnknownReferences(agentCatalog, newTools.Select(t => t.Name), skillCatalog.Entries.Select(s => s.Name), agentWarnings);
        var parts = PromptAssembler.BuildPrefixParts(_projectRoot, profile, _userHomeOverride, snapshot, skillCatalog.Text, prompts: _prompts, shellTool: _shellTool);

        var prefix = PromptAssembler.BuildStablePrefix(parts);
        var hashes = PrefixHashes.Compute(newTools, parts);

        return new DeferredParts(snapshot, repoMapFailure, skillCatalog, skillWarnings, agentCatalog, agentWarnings, newTools, parts, prefix, hashes, connections);
    }

    /// <summary>
    ///     Records the adopted parts' warnings in the current session's log: the map failure first, then skill warnings,
    ///     then agent and reference warnings, matching discovery order. Nothing is written to the terminal, for the
    ///     background load and for a resume alike.
    /// </summary>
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

    /// <summary>
    ///     What <see cref="ReplFactory.CreateAsync" /> prepares before it constructs the REPL: the map's failure, whether the
    ///     REPL owns the connections, the new session's <c>/diff</c> baseline tree (null for a deferred start, outside a
    ///     git work tree or after a failure), whether the REPL owns its log context (one the factory made), and, for a
    ///     background start that connects its own servers, the connect it starts (null otherwise).
    /// </summary>
    internal sealed record AsyncStartup(
        Exception? RepoMapFailure,
        bool OwnsMcpConnections,
        string? BaselineTree,
        bool OwnsLogContext,
        Func<Action<string>, CancellationToken, Task<McpConnections>>? McpConnect = null);

    /// <summary>What <see cref="BindSession" /> builds for one session, before any field holds it.</summary>
    private sealed record BoundSession(
        HookRunner HookRunner,
        ToolInvoker ToolInvoker,
        IChatClient Client,
        IChatClient Provider);

    /// <summary>What <see cref="CreateClient" /> builds: the wrapped pipeline and the raw provider under it.</summary>
    private sealed record ClientPipeline(IChatClient Pipeline, IChatClient Provider);

    /// <summary>
    ///     The end of <see cref="OfferPlanHandoffAsync" />: the edit turn's result when one ran, or the slash command the
    ///     answer was; both null for a decline.
    /// </summary>
    private sealed record PlanHandoff(TurnResult? Result, string? Command)
    {
        public static readonly PlanHandoff Declined = new(null, null);
    }

    /// <summary>
    ///     How one line of input ended: <see cref="EndsSession" /> ends the REPL; otherwise <see cref="PendingInput" />,
    ///     when set, is a skill command answered at the plan offer, to run as the next input.
    /// </summary>
    private sealed record InputOutcome(bool EndsSession, string? PendingInput)
    {
        public static readonly InputOutcome Continue = new(EndsSession: false, PendingInput: null);
        public static readonly InputOutcome End = new(EndsSession: true, PendingInput: null);
    }

    /// <summary>
    ///     Everything a deferred start leaves as placeholders, built for one profile: the map (empty after a failure, which
    ///     is kept for the log), both catalogs with their discovery and reference warnings, the tools with the Agent tool
    ///     rebuilt for the discovered types (and a background start's MCP tools), the prefix with its hashes, and the MCP
    ///     connections the background start made (null otherwise).
    /// </summary>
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
