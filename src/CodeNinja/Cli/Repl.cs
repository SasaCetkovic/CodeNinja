using CodeNinja.Agents;
using CodeNinja.Config;
using CodeNinja.CodeIntel;
using CodeNinja.Hooks;
using CodeNinja.Jev;
using CodeNinja.Mcp;
using CodeNinja.Prompts;
using CodeNinja.Providers;
using CodeNinja.Providers.ChatGpt;
using CodeNinja.Session;
using CodeNinja.Search;
using CodeNinja.Skills;
using CodeNinja.Tools;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.AI;

namespace CodeNinja.Cli;

/// <summary>
/// Interactive REPL loop for CodeNinja sessions (FR1, AC).
/// Supports streaming answers, reasoning visibility toggle, profile switching, session resume,
/// help, and session exit. Each session is persisted to its JSONL file (AD-14); disposing the REPL
/// releases the file lock.
/// </summary>
public partial class Repl : IDisposable, IAsyncDisposable
{
    private readonly string _projectRoot;
    private readonly Settings _settings;
    private readonly ITerminal _terminal;
    private readonly Func<Profile, ISet<string>, IChatClient> _clientFactory;
    private readonly Lazy<ChatGptSignIn> _chatGptSignIn;
    private readonly string _sessionFolder;
    private readonly IChildRouter _childRouter;
    private readonly JevDecisions _jevDecisions;
    private readonly JevSkillHinter _skillHinter;
    private readonly JevAskBrake _askBrake;
    // The sensitive-file denylist (defaults plus search.sensitiveFiles) every ask brake filters its state with.
    private readonly SensitiveFiles _sensitiveFiles;
    // Shared by the session's Search and Symbols tools and by each child's Search tool (one definition cache).
    private readonly SymbolIndex _symbolIndex = new();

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
    // Resolves the prompt variant at every prefix build: startup, /profile, resume and fresh children.
    private readonly PromptLibrary _prompts;
    /// <summary>The display-read budget given to every tool invoker this REPL builds; null means <see cref="DisplayReadBudget.Shared"/>.</summary>
    private readonly DisplayReadBudget? _displayReads;
    private readonly JsonLinesOutput? _jsonLines;
    private readonly Func<string, int, CancellationToken, Task<RepoMapSnapshot>> _repoMapFactory;
    private ChatMessage _currentPrefix;
    private PrefixHashes? _recordedPrefix;
    private IReadOnlyList<AITool> _tools;
    private readonly McpConnections _mcpConnections;
    private readonly bool _ownsMcpConnections;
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
    // The <cn-context kind="handoff"> block a session started by /handoff carries in its first user message (FR27).
    private string? _pendingHandoffContext;
    // FR28: during a one-shot run, asked after each answered round whether to stop the turn for a handoff; null in the REPL.
    private Func<bool>? _handOffAfterRound;
    private readonly AITool _invalidToolCall;
    private readonly int _maxRepairs;
    private readonly ModeGate _gate;
    // Shows the main session's tool calls and owns the lock child status lines share (FR21).
    private readonly ToolActivityRenderer _toolActivity;
    private AgentMode _requestedMode;
    private AgentMode? _announcedMode;
    // FR26: the root session's last provider-reported prompt tokens. Only pipelines built by BindSession and
    // SwitchProfile record into it, never a child's; a /profile switch keeps it and a committed resume resets it.
    private readonly PromptTokenTracker _promptTokens = new();
    // Armed for each new or resumed session; warns once each time the fill crosses context.warnPercent. It re-arms when
    // the fill falls below the threshold after a prompt, or right after a /profile switch that puts it there, through the
    // new profile's window or, for an estimated fill, its prompt (DW-170).
    private readonly ContextWarningLatch _contextWarning = new();
    // The background startup load: the deferred parts built off the critical path, adopted under _loadLock exactly once.
    // Null when the REPL started synchronously or as a resume placeholder.
    private readonly CancellationTokenSource? _loadCts;
    private readonly Task? _loadTask;
    private readonly object _loadLock = new();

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
    /// Why <paramref name="profile"/> cannot be used for want of a ChatGPT sign-in: null when it does not sign its
    /// requests with one (<c>provider.auth: "chatgpt"</c>), or when <paramref name="signIn"/> can be tried
    /// (<see cref="ChatGptSignIn.FindProblem"/>). It reads the credential files and nothing else: no network, no
    /// refresh, no write. A missing sign-in is treated wherever an unset <c>${VAR}</c> key is.
    /// </summary>
    public static ChatGptSignInException? SignInProblem(Profile profile, Func<ChatGptSignIn> signIn)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(signIn);
        return ProtocolClientSupport.UsesChatGptSignIn(profile) ? signIn().FindProblem() : null;
    }

    /// <summary><see cref="SignInProblem(Profile, Func{ChatGptSignIn})"/> against this REPL's one sign-in.</summary>
    private ChatGptSignInException? SignInProblem(Profile profile) => SignInProblem(profile, () => _chatGptSignIn.Value);

    /// <summary>
    /// The default provider client, and the one place that picks the protocol client: a <see cref="ResponsesClient"/>
    /// for a profile whose <c>protocol</c> is <c>responses</c> (ignoring case), and a <see cref="ChatCompletionsClient"/>
    /// for every other value. The client owns (and disposes) its <see cref="HttpClient"/> and synthesizes ids against
    /// <paramref name="sessionCallIds"/>.
    /// </summary>
    /// <param name="handler">The HTTP handler (disposed with the client); a default handler when null.</param>
    /// <param name="chatGptSignIn">The sign-in a <c>provider.auth: "chatgpt"</c> profile signs its requests with;
    /// <see cref="ChatGptSignIn.CreateDefault"/> when null. Other profiles never use it.</param>
    public static IChatClient CreateDefaultClient(Profile profile, ISet<string> sessionCallIds, HttpMessageHandler? handler = null,
        ChatGptSignIn? chatGptSignIn = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(sessionCallIds);
        var httpClient = handler == null ? new HttpClient() : new HttpClient(handler, disposeHandler: true);
        try
        {
            if (ProtocolClientSupport.IsResponses(profile))
            {
                Func<CancellationToken, Task<ChatGptAccess>>? access = ProtocolClientSupport.UsesChatGptSignIn(profile)
                    ? (chatGptSignIn ?? ChatGptSignIn.CreateDefault()).GetAccessAsync
                    : null;
                return new ResponsesClient(httpClient, profile, access, sessionCallIds: sessionCallIds, disposeHttpClient: true);
            }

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
    /// <param name="backgroundLoad">For the interactive new-session start: the map, the catalogs and the <c>/diff</c>
    /// baseline are built on a background task started right after construction, and adopted before the first turn or
    /// anything else that reads them. None of the map, the catalogs or the baseline is built synchronously (MCP connection,
    /// tools, provider client and hook runner still are), and the load's warnings are logged, never printed.</param>
    /// <param name="repoMapFactory">Optional map-builder seam; invoked once at root startup and once per resume.</param>
    /// <param name="cancellationToken">Cancellation for root map discovery, reads and graph computation.</param>
    /// <param name="userHomeOverride">Optional hermetic user home for instruction and skill discovery.</param>
    /// <param name="xdgConfigHomeOverride">Optional XDG configuration directory for native user skills.</param>
    /// <param name="childRouter">Optional child router for subagent profile/effort routing.</param>
    /// <param name="mcpConnections">Optional pre-connected MCP connections (DW-65).</param>
    /// <param name="jevClient">Optional Jev client (test seam): when set, every Jev decision point uses it instead of the
    /// client built from <c>jev.apiKey</c>. <c>jev.enabled</c> still gates it: decisions fall back with <c>disabled</c>
    /// unless <c>_settings.Jev.Enabled</c> is <c>true</c>.</param>
    /// <param name="prompts">The prompt library every prefix build resolves the variant through, read fresh each time.
    /// Null means <see cref="PromptLibrary.BuiltIn"/>: the shipped text only, so no prompt folder is read.</param>
    /// <param name="chatGptSignIn">The one ChatGPT sign-in of this REPL: its default clients sign their requests with it,
    /// and resume, <c>/profile</c>, child resolution and the sub-agent route candidates check it
    /// (<see cref="SignInProblem(Profile)"/>). Null means <see cref="ChatGptSignIn.CreateDefault"/>, made when the first
    /// profile that needs it is used, with its warnings on the terminal's error output.</param>
    /// <param name="displayReads">The budget given to every tool invoker this REPL builds. The session's invoker reads
    /// Write/Edit targets within it for the live diff; a child's invoker is unobserved, so it makes no display reads.
    /// Null means <see cref="DisplayReadBudget.Shared"/>.</param>
    /// <param name="jsonLines">The one-shot run's <c>--output-format jsonl</c> event stream, the same instance the
    /// terminal forwards response text to; null in text mode and in the REPL.</param>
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
        IChildRouter? childRouter = null,
        McpConnections? mcpConnections = null,
        IJevClient? jevClient = null,
        PromptLibrary? prompts = null,
        ChatGptSignIn? chatGptSignIn = null,
        bool backgroundLoad = false,
        DisplayReadBudget? displayReads = null,
        JsonLinesOutput? jsonLines = null)
        : this(
            projectRoot,
            settings,
            initialProfile,
            terminal,
            clientFactory,
            sessionFolder,
            profileName,
            initialMode,
            hookExecutor,
            hookRunner,
            sessionClientFactory,
            repoMap,
            deferRepoMap,
            backgroundLoad,
            repoMapFactory,
            cancellationToken,
            diagnosticsBuffer,
            userHomeOverride,
            xdgConfigHomeOverride,
            childRouter,
            mcpConnections,
            mcpDiagnostics: null,
            repoMapFailure: null,
            ownsMcpConnections: mcpConnections == null,
            jevClient: jevClient,
            prompts: prompts,
            chatGptSignIn: chatGptSignIn,
            displayReads: displayReads,
            jsonLines: jsonLines)
    {
    }

    internal Repl(
        string projectRoot,
        Settings settings,
        Profile initialProfile,
        ITerminal terminal,
        Func<Profile, IChatClient>? clientFactory,
        string? sessionFolder,
        string? profileName,
        AgentMode initialMode,
        IHookProcessExecutor? hookExecutor,
        HookRunner? hookRunner,
        Func<Profile, ISet<string>, IChatClient>? sessionClientFactory,
        RepoMapSnapshot? repoMap,
        bool deferRepoMap,
        bool backgroundLoad,
        Func<string, int, CancellationToken, Task<RepoMapSnapshot>>? repoMapFactory,
        CancellationToken cancellationToken,
        BufferedHookDiagnostics? diagnosticsBuffer,
        string? userHomeOverride,
        string? xdgConfigHomeOverride,
        IChildRouter? childRouter,
        McpConnections? mcpConnections,
        McpDiagnosticRouter? mcpDiagnostics,
        Exception? repoMapFailure,
        bool ownsMcpConnections,
        IJevClient? jevClient,
        PromptLibrary? prompts,
        ChatGptSignIn? chatGptSignIn,
        DisplayReadBudget? displayReads,
        JsonLinesOutput? jsonLines)
    {
        if (clientFactory != null && sessionClientFactory != null)
        {
            throw new ArgumentException($"Pass either {nameof(clientFactory)} or {nameof(sessionClientFactory)}, not both.", nameof(sessionClientFactory));
        }

        _projectRoot = projectRoot ?? throw new ArgumentNullException(nameof(projectRoot));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _currentProfile = initialProfile ?? throw new ArgumentNullException(nameof(initialProfile));
        _terminal = terminal ?? throw new ArgumentNullException(nameof(terminal));
        _toolActivity = new ToolActivityRenderer(_terminal, _projectRoot);
        // DW-153: a given name is stored as its settings key, like the switch line and resume.
        _profileName = profileName != null ? CanonicalProfileName(profileName) : FindProfileName(initialProfile);
        _hookExecutor = hookExecutor;
        _customHookRunner = hookRunner;
        _earlyDiagnostics = diagnosticsBuffer ?? new BufferedHookDiagnostics();
        _mcpDiagnostics = mcpDiagnostics ?? new McpDiagnosticRouter(_earlyDiagnostics);
        // Jev decisions (search.rerank FR10, subagent.route FR11, skill.hint FR12, hook.askBrake FR7) log through the
        // router, which buffers until a session log binds.
        _jevDecisions = jevClient != null
            ? new JevDecisions(jevClient, _settings.Jev, _mcpDiagnostics)
            : JevDecisions.Create(_settings, _mcpDiagnostics);
        // A profile that needs a ChatGPT sign-in nobody made is no route candidate, like one whose ${VAR} is unset.
        _childRouter = childRouter ?? new JevChildRouter(_jevDecisions, _settings, p => SignInProblem(p) is null);
        _skillHinter = new JevSkillHinter(_jevDecisions);
        _sensitiveFiles = SensitiveFiles.FromSettings(_projectRoot, _settings);
        _askBrake = new JevAskBrake(_jevDecisions, _sensitiveFiles);
        _userHomeOverride = userHomeOverride;
        _xdgConfigHomeOverride = xdgConfigHomeOverride;
        _prompts = prompts ?? PromptLibrary.BuiltIn;
        _displayReads = displayReads;
        // The terminal writes response text and the second Ctrl+C's error to its own stream, so it must be this one.
        if (terminal is OneShotTerminal oneShot && !ReferenceEquals(oneShot.JsonLines, jsonLines))
        {
            throw new ArgumentException("The one-shot terminal's event stream must be the one passed to the Repl.", nameof(jsonLines));
        }
        _jsonLines = jsonLines;

        // One sign-in for every client this REPL creates (the session's, each /profile switch's and each child's) and
        // for every sign-in check. Unless the caller passed one, it is made when the first profile that needs it is
        // used, and its warnings go to the terminal's error output.
        _chatGptSignIn = new Lazy<ChatGptSignIn>(
            () => chatGptSignIn ?? ChatGptSignIn.CreateDefault(line => _terminal.WriteError(DisplayText.Safe(line))));
        _clientFactory = sessionClientFactory
            ?? (clientFactory != null
                ? (p, _) => clientFactory(p)
                : (p, ids) => CreateDefaultClient(p, ids,
                    chatGptSignIn: ProtocolClientSupport.UsesChatGptSignIn(p) ? _chatGptSignIn.Value : null));
        _sessionFolder = sessionFolder ?? SessionPaths.GetSessionFolder(_projectRoot);
        _ownsMcpConnections = ownsMcpConnections;

        _mcpConnections = mcpConnections ?? McpConnections.ConnectAsync(_projectRoot, _settings.Mcp,
            _terminal.WriteError, _mcpDiagnostics, cancellationToken).GetAwaiter().GetResult();
        // Both deferred starts construct with placeholders; only the background one fills them in itself.
        bool placeholders = deferRepoMap || backgroundLoad;
        try
        {
            // Tools and the choke point are built once per session (AD-5, AD-7).
            _toolSettings = _settings.Tools ?? new ToolSettings();
            var skillTool = SkillToolFactory.Create(
                () => _skillCatalog,
                () => _toolSettings.MaxResultChars,
                message => SkillWarningSink(_diagnostics)(message),
                () => _session?.Transcript ?? []);
            _agentCatalog = placeholders ? AgentTypeCatalog.Default : DiscoverAgents(_earlyDiagnostics);
            var searchRanker = new JevSearchRanker(_jevDecisions, _projectRoot);
            _tools = PromptAssembler.BuildToolsParameter(BuiltInTools.Create(_projectRoot, _settings, _currentProfile.EditFormat,
                    searchRanker, _symbolIndex)
                .Append(skillTool).Append(CreateAgentTool(_agentCatalog)).Concat(McpTools.Create(_mcpConnections)));
            _invalidToolCall = InvalidToolCallTool.Create(_tools.Select(t => t.Name));
            _maxRepairs = _settings.Providers?.MaxRepairs ?? ProvidersSettings.DefaultMaxRepairs;
            _gate = new ModeGate(_projectRoot, _toolSettings.Bash?.ReadOnlyPrefixes) { Mode = initialMode };
            _requestedMode = initialMode;

            _repoMapFactory = repoMapFactory ?? BuildRepoMapAsync;
            // DW-43: a failed map build never stops the session; its diagnostic is logged once the session is bound.
            var (snapshot, failure) = repoMap is not null ? (repoMap, repoMapFailure)
                : placeholders ? (RepoMapSnapshot.Empty, null)
                : BuildRepoMapOrFallbackAsync(cancellationToken).GetAwaiter().GetResult();
            // DW-96/DW-187: startup skill warnings stay off the terminal; they are buffered with the startup agent
            // warnings, so they drain into the new session log when _mcpDiagnostics binds.
            _skillCatalog = placeholders ? SkillCatalog.Empty : DiscoverSkills(SkillWarningLog(_earlyDiagnostics));
            if (!placeholders) WarnUnknownAgentReferences(_agentCatalog, _tools, _skillCatalog, _earlyDiagnostics);
            _prefixParts = PromptAssembler.BuildPrefixParts(_projectRoot, _currentProfile, _userHomeOverride, snapshot, _skillCatalog.Text,
                prompts: _prompts);
            _currentPrefix = PromptAssembler.BuildStablePrefix(_prefixParts);

            // FR22: a new session's /diff baseline; a resume placeholder adopts the resumed session's instead, and a
            // background start supplies it on adoption, before the file exists.
            string? baselineTree = placeholders ? null : CaptureBaseline(cancellationToken);

            // A new session: its file is created lazily, with a header describing the state at that moment (AD-14).
            string sessionId = Guid.CreateVersion7().ToString();
            _store = SessionStore.Create(_sessionFolder, sessionId, () =>
            {
                var hashes = CurrentPrefixHashes();
                _recordedPrefix = hashes;
                return new SessionHeader(sessionId, _projectRoot, _profileName, hashes);
            }, baselineTree);
            _session = new Session.Session(_projectRoot, _currentProfile, sessionId, _store, snapshot);
            _sessionCallIds = new HashSet<string>(StringComparer.Ordinal);
            if (_terminal is ConsoleTerminal console)
            {
                console.Suggestions = new ReplSuggestions(_projectRoot, _settings, () => _skillCatalog,
                    p => SignInProblem(p) is null, _sessionFolder, () => _session?.SessionId, _sensitiveFiles);
            }
            var bound = BindSession(_session, _currentProfile, _profileName, _sessionCallIds);
            _diagnostics = bound.Diagnostics;
            _hookRunner = bound.HookRunner;
            _toolInvoker = bound.ToolInvoker;
            _currentClient = bound.Client;
            _provider = bound.Provider;
            if (failure is not null)
            {
                WriteRepoMapFailure(_diagnostics, failure);
            }

            // A background start is a normal new session: its MCP diagnostics bind now, and the startup warnings
            // discovered later go straight to this log. Only a resume placeholder waits for the adopted session.
            if (!deferRepoMap)
            {
                _mcpDiagnostics.Bind(_diagnostics);
            }

            if (backgroundLoad)
            {
                _loadCts = new CancellationTokenSource();
                var loadToken = _loadCts.Token;
                _loadTask = Task.Run(() => LoadInBackgroundAsync(loadToken), loadToken);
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
                    if (mcpConnections == null)
                    {
                        try
                        {
                            (cancellationToken.IsCancellationRequested ? _mcpConnections.AbortAsync() : _mcpConnections.DisposeAsync())
                                .AsTask().GetAwaiter().GetResult();
                        }
                        catch { }
                    }
                }
            }
            throw;
        }
    }

    /// <summary>
    /// Asynchronously creates and initializes a <see cref="Repl"/> instance, establishing MCP connections
    /// and composing tools without synchronous constructor blocking (DW-65). <paramref name="prompts"/> is as for the
    /// constructor: null means the shipped prompt text only. <paramref name="chatGptSignIn"/> and
    /// <paramref name="jsonLines"/> are as for the constructor too.
    /// </summary>
    public static async Task<Repl> CreateAsync(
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
        IChildRouter? childRouter = null,
        McpConnections? mcpConnections = null,
        IJevClient? jevClient = null,
        PromptLibrary? prompts = null,
        ChatGptSignIn? chatGptSignIn = null,
        bool backgroundLoad = false,
        JsonLinesOutput? jsonLines = null)
    {
        ArgumentNullException.ThrowIfNull(projectRoot);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(initialProfile);
        ArgumentNullException.ThrowIfNull(terminal);

        if (clientFactory != null && sessionClientFactory != null)
        {
            throw new ArgumentException($"Pass either {nameof(clientFactory)} or {nameof(sessionClientFactory)}, not both.", nameof(sessionClientFactory));
        }

        cancellationToken.ThrowIfCancellationRequested();

        var earlyDiagnostics = diagnosticsBuffer ?? new BufferedHookDiagnostics();
        var mcpDiagnostics = new McpDiagnosticRouter(earlyDiagnostics);

        McpConnections? connections = mcpConnections;
        bool ownsConnections = false;

        if (connections is null)
        {
            connections = await McpConnections.ConnectAsync(
                projectRoot,
                settings.Mcp,
                terminal.WriteError,
                mcpDiagnostics,
                cancellationToken).ConfigureAwait(false);
            ownsConnections = true;
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            RepoMapSnapshot? snapshot = repoMap;
            Exception? repoMapFailure = null;
            if (snapshot is null && !deferRepoMap && !backgroundLoad)
            {
                var mapFactory = repoMapFactory ?? ((root, tokens, ct) => RepoMapHelper.BuildAsync(root, tokens, ct));
                (snapshot, repoMapFailure) = await RepoMapHelper.BuildOrFallbackAsync(
                    mapFactory,
                    projectRoot,
                    settings.CodeIntel?.RepoMapTokens ?? 4096,
                    terminal,
                    cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();

            return new Repl(
                projectRoot,
                settings,
                initialProfile,
                terminal,
                clientFactory,
                sessionFolder,
                profileName,
                initialMode,
                hookExecutor,
                hookRunner,
                sessionClientFactory,
                snapshot,
                deferRepoMap,
                backgroundLoad,
                repoMapFactory,
                cancellationToken,
                earlyDiagnostics,
                userHomeOverride,
                xdgConfigHomeOverride,
                childRouter,
                mcpConnections: connections,
                mcpDiagnostics: mcpDiagnostics,
                repoMapFailure: repoMapFailure,
                ownsMcpConnections: ownsConnections,
                jevClient: jevClient,
                prompts: prompts,
                chatGptSignIn: chatGptSignIn,
                displayReads: null,
                jsonLines: jsonLines);
        }
        catch (Exception ex)
        {
            if (ownsConnections)
            {
                try
                {
                    await (ex is OperationCanceledException || cancellationToken.IsCancellationRequested
                        ? connections.AbortAsync()
                        : connections.DisposeAsync()).ConfigureAwait(false);
                }
                catch
                {
                    // Suppress secondary cleanup errors to avoid masking initialization exceptions
                }
            }
            throw;
        }
    }

    public async Task<int> RunAsync(CancellationToken cancellationToken = default)
    {
        // FR28: handoffs written by unattended runs come first.
        ShowUnreviewedHandoffs();
        _terminal.WriteLine($"CodeNinja interactive session started ({DisplayText.Safe(_currentProfile.ModelId ?? string.Empty)}). Type /help for commands, Ctrl+D or /exit to quit.");

        await EnsureSessionStartAsync("startup", cancellationToken).ConfigureAwait(false);

        // The next input when it is not typed: a skill command or /edit answered at the plan offer, run once the turn it
        // answered has finished, or the text saved by /edit.
        string? pending = null;
        while (!cancellationToken.IsCancellationRequested)
        {
            string? line;
            if (pending != null)
            {
                line = pending;
                pending = null;
            }
            else
            {
                _terminal.Write("> ");
                line = _terminal.ReadLine();
            }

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

            // A background start's prompt is shown before the map and catalogs exist; a prompt, a skill command and
            // every command that reads them wait for the load here, not before ReadLine.
            if (!trimmed.StartsWith("/") || !RunsBeforeLoad(trimmed))
            {
                await EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
            }

            // The text saved in the editor is the next input, dispatched as if typed.
            if (IsEditCommand(trimmed))
            {
                pending = EditPrompt(trimmed);
                continue;
            }

            string prompt = trimmed;
            string? skillName = null;
            if (trimmed.StartsWith("/"))
            {
                if (!TryParseSkillCommand(trimmed, out skillName, out string? skillPrompt))
                {
                    bool shouldExit = await HandleSlashCommandAsync(trimmed, cancellationToken).ConfigureAwait(false);
                    if (shouldExit)
                    {
                        break;
                    }
                    continue;
                }
                prompt = skillPrompt;
            }

            // UserPromptSubmit hook
            var promptHookResult = await RunUserPromptSubmitHookAsync(prompt, cancellationToken).ConfigureAwait(false);
            if (promptHookResult.IsBlocked)
            {
                continue;
            }

            // A skill command activates its skill only once the prompt may go ahead.
            AssistantExchangeUnit? skillUnit = null;
            if (skillName != null)
            {
                skillUnit = await ActivateSkillAsync(skillName, cancellationToken).ConfigureAwait(false);
                if (skillUnit == null)
                {
                    continue;
                }
            }

            // Normal user prompt: execute turn through TurnLoop (AD-2, AD-5)
            string? skillHint = await SkillHintAsync(prompt, cancellationToken).ConfigureAwait(false);
            var contextBlocks = PrepareTurnContextBlocks(promptHookResult, skillHint: skillHint);

            if (skillUnit != null)
            {
                ShowSkillCall(skillUnit);
            }
            var turnLoop = new TurnLoop(_session, _currentClient, _terminal, _tools, _toolInvoker);
            var result = await turnLoop.RunTurnAsync(prompt, _currentPrefix, cancellationToken, contextBlocks, skillUnit).ConfigureAwait(false);

            // Post-turn path, applied to every turn result including an accepted edit turn (whose PlanPath is null).
            while (true)
            {
                result = await HandleStopHooksAsync(result, cancellationToken).ConfigureAwait(false);

                if (!result.IsSuccess || result.PlanPath is not { } plan)
                {
                    break;
                }

                var (editResult, command) = await OfferPlanHandoffAsync(plan, cancellationToken).ConfigureAwait(false);
                if (command != null && (TryParseSkillCommand(command, out _, out _) || IsEditCommand(command)))
                {
                    pending = command;
                    break;
                }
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

            if (result.IsSuccess && !result.IsCancelled)
            {
                ShowContextMeter();
            }
            else if (!result.IsCancelled && ContextOverflow.IsContextTooLong(result.Error))
            {
                // FR28: TurnLoop has printed the error; only offer the handoff, never start one here.
                _terminal.WriteError(ContextTooLongOffer);
            }
        }

        return 0;
    }

    /// <summary>The line after an interactive turn the provider rejected as too long (FR28).</summary>
    public const string ContextTooLongOffer = "the context is too long for the model; type /handoff to continue in a fresh session";

    /// <summary>
    /// Whether <paramref name="input"/> is a built-in command that reads nothing the background load builds (no prefix,
    /// map, catalog, tools or baseline), so it runs at once while the load is still in progress.
    /// </summary>
    private static bool RunsBeforeLoad(string input) =>
        CommandWord(input).ToLowerInvariant() is "/exit" or "/quit" or "/help" or "/reasoning" or "/mode" or "/edit";

    /// <summary>Whether the command word of <paramref name="input"/> is <c>/edit</c>, ignoring case.</summary>
    private static bool IsEditCommand(string input) =>
        string.Equals(CommandWord(input), "/edit", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The command word of <paramref name="input"/>: its text up to the first whitespace character
    /// (<see cref="char.IsWhiteSpace(char)"/>, e.g. a space, tab or line break), so a pasted <c>/command</c> followed by
    /// a line break names the command alone.
    /// </summary>
    private static string CommandWord(string input) => input.Split((char[]?)null, 2)[0];

    /// <summary>The whitespace-separated words of <paramref name="input"/>, the command word first.</summary>
    private static string[] CommandWords(string input) => input.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    /// <summary>
    /// Waits for a background start's load (map, catalogs, tools, prefix and baseline), which is adopted by the time its
    /// task completes. Prints one <c>loading repository map…</c> line to stderr only when it has to wait; a synchronous
    /// start, a resume placeholder and a completed load return at once.
    /// </summary>
    private async Task EnsureLoadedAsync(CancellationToken cancellationToken)
    {
        if (_loadTask is null || _loadTask.IsCompleted)
        {
            return;
        }

        _terminal.WriteError("loading repository map…");
        await _loadTask.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The background start's load: builds the deferred parts and captures the <c>/diff</c> baseline, then adopts them
    /// under <see cref="_loadLock"/> unless the REPL was disposed meanwhile. It never writes to the terminal (the line
    /// editor cannot redraw after a foreign write) and never faults: the map's own failure is logged on adoption
    /// (DW-43), cancellation ends it silently, and any other failure leaves the placeholders with one diagnostics record.
    /// </summary>
    private async Task LoadInBackgroundAsync(CancellationToken cancellationToken)
    {
        try
        {
            // The map warning text is dropped: the failure itself is logged once below.
            var parts = await BuildDeferredPartsAsync(_currentProfile, _tools, repoMapWarning: _ => { }, cancellationToken)
                .ConfigureAwait(false);
            var baseline = await WorkingTreeSnapshots.CaptureAsync(_projectRoot, _sessionFolder, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            lock (_loadLock)
            {
                if (_disposed)
                {
                    return;
                }
                // The baseline reaches the store before anything can create the file: every writer waits for this task.
                _store.SetBaselineTree(baseline.Status == SnapshotStatus.Ok ? baseline.Text : null);
                _session.AdoptRepoMap(parts.Snapshot);
                _skillCatalog = parts.Skills;
                _agentCatalog = parts.Agents;
                _tools = parts.Tools;
                _prefixParts = parts.Parts;
                _currentPrefix = parts.Prefix;
                LogDeferredWarnings(parts);
                if (baseline.Status == SnapshotStatus.Failed)
                {
                    _diagnostics.Write("baseline-warning", new { message = $"/diff baseline not recorded: {baseline.Text}" });
                }
            }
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
                    _diagnostics.Write("startupLoadFailed", new { exception = ex.GetType().FullName, message = ex.Message });
                }
            }
        }
    }

    /// <summary>
    /// Whether <paramref name="input"/> is <c>/&lt;skill-name&gt; [text]</c>: its first word, ignoring case, is not a
    /// built-in command and names a skill in the session's catalog. The prompt is <c>text</c>, or
    /// <c>Use the &lt;skill-name&gt; skill.</c> when it is blank.
    /// </summary>
    private bool TryParseSkillCommand(string input, [NotNullWhen(true)] out string? name, [NotNullWhen(true)] out string? prompt)
    {
        name = null;
        prompt = null;
        string word = CommandWord(input);
        string command = word.ToLowerInvariant();
        if (command.Length < 2 || ReplSuggestions.IsBuiltInCommand(command))
        {
            return false;
        }

        string skill = command[1..];
        if (!_skillCatalog.Entries.Any(entry => entry.Name == skill))
        {
            return false;
        }

        string text = input[word.Length..].Trim();
        name = skill;
        prompt = text.Length == 0 ? $"Use the {skill} skill." : text;
        return true;
    }

    /// <summary>
    /// The user's <c>Skill</c> call for <c>/&lt;skill-name&gt;</c> (AD-15): an assistant <c>Skill</c> call
    /// <c>{"name": …}</c> and its result from <see cref="SkillActivation.ActivateAsync"/>, the text the model would get
    /// (<c>Skill already loaded</c> included), as one unit for the turn to commit after its user message. No hook runs
    /// for it. On an activation error, prints the error to stderr and returns null, so nothing is sent.
    /// </summary>
    private async Task<AssistantExchangeUnit?> ActivateSkillAsync(string name, CancellationToken cancellationToken)
    {
        var activation = new SkillActivation(() => _skillCatalog, () => _toolSettings.MaxResultChars, SkillWarningSink(_diagnostics));
        string result = await activation.ActivateAsync(name, null, _session.Transcript, cancellationToken).ConfigureAwait(false);
        if (result.StartsWith("error:", StringComparison.Ordinal))
        {
            _terminal.WriteError(DisplayText.Safe(result));
            return null;
        }

        string callId;
        lock (_sessionCallIds)
        {
            do
            {
                callId = $"call_{Guid.NewGuid():N}";
            }
            while (!_sessionCallIds.Add(callId));
        }

        var call = new FunctionCallContent(callId, SkillActivation.Name, new Dictionary<string, object?> { ["name"] = name });
        var assistant = new ChatMessage(ChatRole.Assistant, [call])
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [ProtocolClientSupport.OriginKey] = ProtocolClientSupport.OriginFor(_currentProfile)
            }
        };
        var results = new ChatMessage(ChatRole.Tool, [new FunctionResultContent(callId, result)]);
        return new AssistantExchangeUnit(assistant, [results]);
    }

    /// <summary>Shows the user's <c>Skill</c> call as tool activity, like a call the model makes.</summary>
    private void ShowSkillCall(AssistantExchangeUnit unit)
    {
        var call = unit.AssistantMessage.Contents.OfType<FunctionCallContent>().Single();
        if (_tools.OfType<AIFunction>().FirstOrDefault(tool => tool.Name == SkillActivation.Name) is { } function)
        {
            _toolActivity.Started(new ToolCallStarted(new FunctionInvocationContext(), function,
                new AIFunctionArguments(call.Arguments)));
        }
    }

    /// <summary>
    /// The root session's context fill: the last provider-reported prompt tokens, or the sum of the estimated parts
    /// when no request has reported them; the window is the current profile's <c>contextWindow</c>.
    /// </summary>
    private ContextFill CurrentContextFill() =>
        ContextFill.Of(_promptTokens.Last, _currentProfile.ContextWindow, () => ContextUsage.Total(MeasureContextParts()));

    private IReadOnlyList<ContextPart> MeasureContextParts() =>
        ContextUsage.MeasureParts(_prefixParts, _tools, _mcpConnections.Tools, _session.Transcript);

    /// <summary>The effective <c>context.warnPercent</c>: the setting, or its default.</summary>
    private int WarnPercent => _settings.Context?.WarnPercent ?? ContextSettings.DefaultWarnPercent;

    /// <summary>
    /// FR26: after an interactive prompt's post-turn path, one meter line on stderr and, with a window, the warning when
    /// the fill crosses <c>context.warnPercent</c>, which offers <c>/handoff</c> (FR28). Display-only (NFR18): never in
    /// the transcript, the session file, a request or a diagnostics record.
    /// </summary>
    private void ShowContextMeter()
    {
        var fill = CurrentContextFill();
        _terminal.WriteError(ContextMeter.MeterLine(fill));
        int warnPercent = WarnPercent;
        if (fill.Percent is long percent && _contextWarning.ShouldWarn(percent, warnPercent))
        {
            _terminal.WriteError(ContextMeter.WarningLine(percent, warnPercent));
        }
    }

    /// <summary>
    /// <c>/context</c> (FR26): each part of the context with its estimated tokens and window share, and the total, on
    /// stdout. Display-only (NFR18).
    /// </summary>
    private void ShowContext()
    {
        var parts = MeasureContextParts();
        var fill = ContextFill.Of(_promptTokens.Last, _currentProfile.ContextWindow, () => ContextUsage.Total(parts));
        foreach (string line in ContextUsage.FormatLines(_profileName, parts, fill))
        {
            _terminal.WriteLine(line);
        }
    }

    /// <summary>
    /// Executes a single one-shot prompt turn over <see cref="TurnLoop"/> (AD-14), persisting the exchange
    /// units to <see cref="SessionStore"/>.
    /// Returns 0 on success (with the final answer delivered to stdout via terminal) or 1 on turn failure/cancellation.
    /// With <c>--output-format jsonl</c>, the event stream starts here and ends with exactly one <c>result</c> or
    /// <c>error</c>, also when an exception escapes. A run whose context fills up hands off to a fresh session and
    /// continues there (FR28); the stream's tool events follow it.
    /// </summary>
    public async Task<int> RunOneShotAsync(string prompt, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        string trimmedPrompt = prompt.Trim();

        var jsonLines = JsonLines;
        if (jsonLines == null)
        {
            return await RunOneShotCoreAsync(trimmedPrompt, null, onSessionSwitched: null, cancellationToken).ConfigureAwait(false);
        }

        jsonLines.Start(_session.SessionId, _profileName, _requestedMode);
        Action<ToolCallStarted> onStarted = call => jsonLines.ToolCallStarted(call);
        Action<ToolCallCompleted> onCompleted = call => jsonLines.ToolCallCompleted(call);
        var invoker = _toolInvoker;
        invoker.CallStarted += onStarted;
        invoker.CallCompleted += onCompleted;

        // A handoff binds a fresh session with its own tool invoker; the stream moves to it.
        void FollowToolInvoker()
        {
            invoker.CallStarted -= onStarted;
            invoker.CallCompleted -= onCompleted;
            invoker = _toolInvoker;
            invoker.CallStarted += onStarted;
            invoker.CallCompleted += onCompleted;
        }

        try
        {
            return await RunOneShotCoreAsync(trimmedPrompt, jsonLines, FollowToolInvoker, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The stream is closed already when the run ended normally; this only covers an escaping exception.
            bool cancelled = ex is OperationCanceledException;
            jsonLines.Error(cancelled ? "Turn cancelled." : ex.Message, cancelled);
            throw;
        }
        finally
        {
            invoker.CallStarted -= onStarted;
            invoker.CallCompleted -= onCompleted;
        }
    }

    /// <summary>
    /// The one-shot run: the prompt's turn and its Stop hooks, then, while a turn stops for a handoff or fails as too
    /// long, an automatic handoff (at most <c>context.maxHandoffs</c>) and <see cref="Handoff.ContinuePrompt"/> in the
    /// fresh session, which follows the same rules (FR28). The last turn's answer is delivered.
    /// </summary>
    /// <param name="onSessionSwitched">Called after each handoff, once the fresh session is bound.</param>
    private async Task<int> RunOneShotCoreAsync(string trimmedPrompt, JsonLinesOutput? jsonLines, Action? onSessionSwitched,
        CancellationToken cancellationToken)
    {
        await EnsureSessionStartAsync("startup", cancellationToken).ConfigureAwait(false);

        var promptHookResult = await RunUserPromptSubmitHookAsync(trimmedPrompt, cancellationToken).ConfigureAwait(false);
        if (promptHookResult.IsBlocked)
        {
            jsonLines?.Error(PromptBlockReason(promptHookResult), cancelled: false);
            return 1;
        }

        string? skillHint = await SkillHintAsync(trimmedPrompt, cancellationToken).ConfigureAwait(false);
        string prompt = trimmedPrompt;
        var contextBlocks = PrepareTurnContextBlocks(promptHookResult, skillHint: skillHint);

        int maxHandoffs = _settings.Context?.MaxHandoffs ?? ContextSettings.DefaultMaxHandoffs;
        int handoffs = 0;
        TurnResult result;
        // Only a one-shot run's turns, Stop-hook continuations included, stop for a handoff.
        _handOffAfterRound = IsOverHandoffPercent;
        try
        {
            while (true)
            {
                var turnLoop = new TurnLoop(_session, _currentClient, _terminal, _tools, _toolInvoker, _handOffAfterRound);
                result = await turnLoop.RunTurnAsync(prompt, _currentPrefix, cancellationToken, contextBlocks).ConfigureAwait(false);

                result = await HandleStopHooksAsync(result, cancellationToken).ConfigureAwait(false);

                bool tooLong = !result.IsSuccess && !result.IsCancelled && ContextOverflow.IsContextTooLong(result.Error);
                if (!result.IsHandedOff && !tooLong)
                {
                    break;
                }

                if (handoffs >= maxHandoffs)
                {
                    string message = string.Create(System.Globalization.CultureInfo.InvariantCulture,
                        $"the run reached context.maxHandoffs ({maxHandoffs}) and cannot hand off again");
                    _terminal.WriteError("Error: " + message);
                    jsonLines?.Error(message, cancelled: false);
                    return 1;
                }
                handoffs++;

                if (tooLong)
                {
                    // Text the rejected response streamed was never committed, so it gets no assistant event.
                    jsonLines?.ResponseDiscarded();
                }

                // The notes request carries the same transcript, so it is skipped when the context is already full.
                var outcome = await AutoHandoffAsync(skipNotes: tooLong || IsContextFull(), jsonLines, cancellationToken)
                    .ConfigureAwait(false);
                if (outcome.Cancelled)
                {
                    jsonLines?.Error("Handoff cancelled.", cancelled: true);
                    return 1;
                }
                if (!outcome.Continued)
                {
                    jsonLines?.Error(outcome.Failure ?? "Handoff failed.", cancelled: false);
                    return 1;
                }

                onSessionSwitched?.Invoke();
                // No UserPromptSubmit hook and no skill hint: the blocks are the mode, the handoff and SessionStart's.
                prompt = Handoff.ContinuePrompt;
                contextBlocks = PrepareTurnContextBlocks();
            }
        }
        finally
        {
            _handOffAfterRound = null;
        }

        if (result.IsSuccess)
        {
            string answer = result.AssistantMessage?.Text ?? string.Empty;
            if (jsonLines != null)
            {
                // The stream is the Repl's own, so its result does not depend on which terminal this is.
                jsonLines.Result(answer);
            }
            else if (_terminal is OneShotTerminal oneShotTerminal)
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

        jsonLines?.Error(result.IsCancelled ? "Turn cancelled." : result.Error?.Message ?? "Turn failed.",
            cancelled: result.IsCancelled);
        return 1;
    }

    /// <summary>The effective <c>context.handoffPercent</c>: the setting, or its default.</summary>
    private int HandoffPercent => _settings.Context?.HandoffPercent ?? ContextSettings.DefaultHandoffPercent;

    /// <summary>
    /// FR28: whether the last provider-reported prompt tokens are over <c>context.handoffPercent</c> of the current
    /// profile's <c>contextWindow</c>; false without a window or a report.
    /// </summary>
    private bool IsOverHandoffPercent() =>
        _currentProfile.ContextWindow is int window and > 0 && _promptTokens.Last is long tokens &&
        tokens * 100 > (long)HandoffPercent * window;

    /// <summary>Whether the last provider-reported prompt tokens already fill the current profile's <c>contextWindow</c>.</summary>
    private bool IsContextFull() =>
        _currentProfile.ContextWindow is int window and > 0 && _promptTokens.Last is long tokens && tokens >= window;

    /// <summary>The one-shot event stream with <c>--output-format jsonl</c>; null in text mode and in the REPL.</summary>
    private JsonLinesOutput? JsonLines => _jsonLines;

    /// <summary>
    /// Records a root-session request's prompt tokens for the context meter and, in a jsonl one-shot run, writes its
    /// <c>usage</c> event.
    /// </summary>
    private void RecordRootProviderCall(ProviderCallRecord record)
    {
        _promptTokens.Record(record);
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
            _terminal.WriteError(PromptBlockReason(promptHookResult));
        }

        return promptHookResult;
    }

    private static string PromptBlockReason(MergedHookResult result) =>
        !string.IsNullOrWhiteSpace(result.Reason) ? result.Reason : "Prompt blocked by hook.";

    /// <summary>
    /// The <c>skill.hint</c> block (FR12) for a user prompt that starts a turn, or null. Runs after an unblocked
    /// UserPromptSubmit hook against the current catalog; never for Stop-hook continuations or child turns.
    /// </summary>
    private Task<string?> SkillHintAsync(string prompt, CancellationToken cancellationToken) =>
        _skillHinter.HintBlockAsync(prompt, _skillCatalog, cancellationToken);

    /// <param name="skillHint">The turn's <c>skill-hint</c> block, appended after every other block.</param>
    private List<string> PrepareTurnContextBlocks(MergedHookResult? promptHookResult = null, string? extraBlock = null,
        string? skillHint = null)
    {
        var contextBlocks = BeginTurn().ToList();
        // A session started by /handoff: the handoff block follows the mode block in its first user message.
        if (!string.IsNullOrEmpty(_pendingHandoffContext))
        {
            contextBlocks.Add(_pendingHandoffContext);
            _pendingHandoffContext = null;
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

            // DW-97: the reason becomes the user prompt after the real context blocks, so it cannot forge one.
            string continuationPrompt = !string.IsNullOrWhiteSpace(stopResult.Reason)
                ? HookModels.EscapeContextTags(stopResult.Reason)
                : "Stop hook continuation";

            var turnLoop = new TurnLoop(_session, _currentClient, _terminal, _tools, _toolInvoker, _handOffAfterRound);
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

        string? skillHint;
        try
        {
            skillHint = await SkillHintAsync(prompt, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Only cancellation escapes the hint; no edit turn starts, so the previous mode is restored as for the hook.
            RequestMode(previousMode);
            throw;
        }

        var contextBlocks = PrepareTurnContextBlocks(promptHookResult, AgentModes.PlanContextBlock(content), skillHint);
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
    /// provider-diagnostics decorator (innermost: one <c>provider</c> event per request), the repair decorator and FICC. Returns the pipeline and the raw provider (which the REPL owns and disposes).
    /// No field is changed; if wrapping fails the new provider is disposed (unless it is the one in use).
    /// </summary>
    /// <param name="onProviderCall">Also gets each request's record: root-session pipelines pass one for the context meter
    /// (FR26) and the jsonl <c>usage</c> events, and a child's pipeline passes one for its own <c>usage</c> events.</param>
    private (IChatClient Pipeline, IChatClient Provider) CreateClient(
        Profile profile, ISet<string> callIds, ToolInvoker invoker, DiagnosticsLog diagnostics,
        Action<ProviderCallRecord>? onProviderCall = null)
    {
        IChatClient provider = _clientFactory(profile, callIds)
            ?? throw new InvalidOperationException($"The client factory returned no client for profile '{profile.ModelId}'.");
        try
        {
            IChatClient pipeline = FunctionInvocation.Wrap(
                new RepairChatClient(
                    new ProviderDiagnosticsChatClient(provider, r =>
                    {
                        onProviderCall?.Invoke(r);
                        diagnostics.Write("provider", r);
                    }),
                    _maxRepairs,
                    a => diagnostics.Write("retry", a)),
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
    /// and only then commits and disposes the replaced provider. Any failure keeps the current profile. A committed
    /// switch re-arms the context warning when it puts the fill below <c>context.warnPercent</c> (DW-170).
    /// </summary>
    private void SwitchProfile(string profileName)
    {
        IChatClient? newProvider = null;
        Profile resolved;
        // DW-152: the settings key (or the typed text when none matches) names the profile in success and failure.
        string canonicalName = CanonicalProfileName(profileName);
        PrefixParts parts;
        ChatMessage prefix;
        IChatClient pipeline;
        try
        {
            resolved = ProfileResolver.ResolveProfile(_settings, canonicalName);
            if (SignInProblem(resolved) is { } signInProblem) throw signInProblem;
            parts = PromptAssembler.BuildPrefixParts(_projectRoot, resolved, _userHomeOverride, _session.RepoMap, _skillCatalog.Text,
                prompts: _prompts);
            prefix = PromptAssembler.BuildStablePrefix(parts);
            (pipeline, newProvider) = CreateClient(resolved, _sessionCallIds, _toolInvoker, _diagnostics, RecordRootProviderCall);
        }
        catch (Exception ex)
        {
            DisposeIfNotCurrent(newProvider);
            _terminal.WriteError($"Cannot switch to profile '{DisplayText.Safe(canonicalName)}': {DisplayText.Safe(ex.Message)}");
            _terminal.WriteLine("Available profiles:");
            if (_settings.Profiles != null)
            {
                foreach (var name in _settings.Profiles.Keys)
                {
                    _terminal.WriteLine($"  - {DisplayText.Safe(name)}");
                }
            }
            return;
        }

        // Before the file exists nothing is persisted: its lazily built header captures the committed state.
        PrefixHashes? recordedPrefix = _recordedPrefix;
        if (_store.IsCreated)
        {
            var hashes = PrefixHashes.Compute(_tools, parts);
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
        _toolInvoker.SetLoopLimit(resolved.LoopLimit, canonicalName);
        _prefixParts = parts;
        _currentPrefix = prefix;
        _recordedPrefix = recordedPrefix;
        _currentClient = pipeline;
        _provider = newProvider;
        if (!ReferenceEquals(previousProvider, newProvider))
        {
            previousProvider.Dispose();
        }

        // DW-170: a switch can drop the fill below context.warnPercent without a turn (through the new window or, for an
        // estimated fill, the new prompt), so evaluate the committed profile's fill as the meter does and re-arm then. A
        // switch only re-arms: it never disarms and prints nothing, and a window-less profile (no percent) leaves the
        // latch as it is. Only a disarmed latch needs the measurement.
        if (!_contextWarning.IsArmed && CurrentContextFill().Percent is long percent && percent < WarnPercent)
        {
            _contextWarning.Rearm();
        }

        _terminal.WriteLine($"Switched to profile '{DisplayText.Safe(canonicalName)}' for the next turn.");
    }

    /// <summary>
    /// <c>/edit</c>: opens <c>$VISUAL</c>, else <c>$EDITOR</c>, on a new empty <c>codeninja-prompt-&lt;guid&gt;.md</c> (mode
    /// 0600) in the temp folder and returns the saved text, trimmed, as the next input. Returns null, sending nothing,
    /// for an argument, no editor, an editor that fails or cannot start (one stderr line), a Ctrl+C while it runs, and an
    /// empty file. The file is deleted on every path.
    /// </summary>
    private string? EditPrompt(string input)
    {
        if (CommandWords(input).Length > 1)
        {
            _terminal.WriteLine("Usage: /edit");
            return null;
        }

        string? editor = ExternalEditor.Resolve();
        if (editor is null)
        {
            _terminal.WriteLine("/edit needs an editor: set $VISUAL or $EDITOR (for example, export EDITOR=nano)");
            return null;
        }

        string path = Path.Combine(Path.GetTempPath(), $"codeninja-prompt-{Guid.NewGuid()}.md");
        try
        {
            try
            {
                var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
                if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                using var created = new FileStream(path, options);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _terminal.WriteError(DisplayText.Safe($"cannot create '{path}': {ex.Message}"));
                return null;
            }

            if (RunEditor(editor, path) != EditorRun.Saved)
            {
                return null;
            }

            string text;
            try
            {
                text = File.ReadAllText(path, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false)).Trim();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _terminal.WriteError(DisplayText.Safe($"cannot read '{path}': {ex.Message}"));
                return null;
            }
            if (text.Length == 0)
            {
                _terminal.WriteLine("Nothing sent: the edited prompt is empty.");
                return null;
            }
            return text;
        }
        finally
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best effort: the file is in the temp folder and readable only by this user.
            }
        }
    }

    /// <summary>How an editor run by <see cref="RunEditor"/> ended.</summary>
    private enum EditorRun
    {
        Saved,
        Failed,
        Cancelled
    }

    /// <summary>
    /// Runs <paramref name="editor"/> on <paramref name="path"/> and waits for it. A Ctrl+C while it runs is
    /// <see cref="EditorRun.Cancelled"/>, as it would cancel a turn, instead of exiting CodeNinja; an editor that cannot
    /// start or exits with a non-zero code prints one stderr line and is <see cref="EditorRun.Failed"/>.
    /// </summary>
    private EditorRun RunEditor(string editor, string path)
    {
        using var cts = new CancellationTokenSource();
        int exitCode;
        using (_terminal.RegisterTurnCancellation(cts))
        {
            try
            {
                exitCode = ExternalEditor.Run(editor, path);
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
            {
                _terminal.WriteError(DisplayText.Safe($"cannot start editor '{editor}': {ex.Message}"));
                return EditorRun.Failed;
            }
        }
        if (cts.IsCancellationRequested)
        {
            return EditorRun.Cancelled;
        }
        if (exitCode != 0)
        {
            _terminal.WriteError(DisplayText.Safe($"editor '{editor}' exited with code {exitCode}"));
            return EditorRun.Failed;
        }
        return EditorRun.Saved;
    }

    private async Task<bool> HandleSlashCommandAsync(string input, CancellationToken cancellationToken = default)
    {
        string[] parts = CommandWords(input);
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
                    _terminal.WriteLine($"Current profile: {DisplayText.Safe(_profileName)} ({DisplayText.Safe(_currentProfile.ModelId ?? string.Empty)})");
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

            case "/diff":
                if (parts.Length > 1)
                {
                    _terminal.WriteLine("Usage: /diff");
                    return false;
                }

                await ShowDiffAsync(cancellationToken).ConfigureAwait(false);
                return false;

            case "/context":
                if (parts.Length > 1)
                {
                    _terminal.WriteLine("Usage: /context");
                    return false;
                }

                ShowContext();
                return false;

            case "/handoff":
                if (parts.Length == 3 && string.Equals(parts[1], "review", StringComparison.OrdinalIgnoreCase))
                {
                    ReviewHandoff(parts[2]);
                    return false;
                }
                if (parts.Length > 1)
                {
                    _terminal.WriteLine(HandoffUsage);
                    return false;
                }

                await HandoffAsync(cancellationToken).ConfigureAwait(false);
                return false;

            case "/resume":
                string resumeArg = input.Length > command.Length ? input.Substring(command.Length).Trim() : string.Empty;
                if (await ResumeAsync(string.IsNullOrEmpty(resumeArg) ? null : resumeArg, profileOverride: null, cancellationToken: cancellationToken).ConfigureAwait(false))
                {
                    ShowUnreviewedHandoffs();
                }
                return false;

            default:
                // Unknown command prints /help's list without sending anything to the model (AC)
                _terminal.WriteLine($"Unknown command: {DisplayText.Safe(command)}");
                PrintHelp();
                return false;
        }
    }

    /// <summary>
    /// Snapshots the working tree as the new session's <c>/diff</c> baseline (FR22) and returns its tree id; null outside
    /// a git work tree, or after a failure, which prints one warning to stderr. The session continues either way.
    /// </summary>
    private string? CaptureBaseline(CancellationToken cancellationToken) =>
        CaptureBaselineAsync(cancellationToken).GetAwaiter().GetResult();

    /// <summary><see cref="CaptureBaseline"/> without blocking, for a session started by <c>/handoff</c>.</summary>
    private async Task<string?> CaptureBaselineAsync(CancellationToken cancellationToken)
    {
        var result = await WorkingTreeSnapshots.CaptureAsync(_projectRoot, _sessionFolder, cancellationToken).ConfigureAwait(false);
        if (result.Status == SnapshotStatus.Failed)
        {
            _terminal.WriteError($"warning: /diff baseline not recorded: {DisplayText.Safe(result.Text)}");
        }
        return result.Status == SnapshotStatus.Ok ? result.Text : null;
    }

    /// <summary>
    /// <c>/diff</c> (FR22): every change between the current session's baseline (after a resume, the resumed session's
    /// original one) and the working tree now, as git's unified diff on stdout; one line when the project is not a git
    /// work tree, the session has no baseline or nothing changed, and one stderr line when the snapshot or the diff fails.
    /// Display-only: nothing reaches the transcript, a tool result or the session file (NFR18).
    /// </summary>
    private async Task ShowDiffAsync(CancellationToken cancellationToken)
    {
        var check = await WorkingTreeSnapshots.CheckAsync(_projectRoot, cancellationToken).ConfigureAwait(false);
        var result = check.Status != SnapshotStatus.Ok ? check
            : _store.BaselineTree is { } baseline
                ? await WorkingTreeSnapshots.DiffAsync(_projectRoot, _sessionFolder, baseline, cancellationToken).ConfigureAwait(false)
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
                foreach (string line in WorkingTreeSnapshots.DisplayLines(result.Text))
                {
                    _terminal.WriteLine(line);
                }
                break;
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
                _terminal.WriteError($"session not found: {DisplayText.Safe(id)}");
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
                _terminal.WriteError($"profile '{DisplayText.Safe(requestedName)}' not found; available profiles: {string.Join(", ", (_settings.Profiles?.Keys ?? Enumerable.Empty<string>()).Select(DisplayText.Safe))}");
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
                _terminal.WriteError($"Cannot use profile '{DisplayText.Safe(chosenName)}': {ex.Message}");
                return false;
            }

            if (SignInProblem(profile) is { } signInProblem)
            {
                _terminal.WriteError($"Cannot use profile '{DisplayText.Safe(chosenName)}': {DisplayText.Safe(signInProblem.Message)}");
                return false;
            }

            // DW-72/DW-89/DW-95: skill discovery, agent discovery and reference warnings are buffered until the commit
            // point, so a failed resume emits none and a successful one logs them to the resumed session in that order:
            // skills, then agents, then references.
            var deferred = await BuildDeferredPartsAsync(profile, _tools, _terminal.WriteError, cancellationToken).ConfigureAwait(false);
            var (snapshot, _, skillCatalog, _, agentCatalog, _, tools, parts, prefix, hashes) = deferred;
            changed = loaded.Prefix.ChangedParts(hashes);

            // AD-3: stripping applies to the in-memory history only; the file keeps the originals.
            string targetOrigin = ProtocolClientSupport.OriginFor(profile);
            var units = loaded.Units.Select(u => u is AssistantExchangeUnit a
                    ? new AssistantExchangeUnit(ReasoningStripper.Strip(a.AssistantMessage, targetOrigin), a.FunctionResults)
                    : u)
                .ToList();

            // DW-2: the resumed session's call ids are unique against everything it already contains.
            var callIds = SeedCallIds(loaded.Units);

            session = new Session.Session(_projectRoot, profile, loaded.Header.SessionId, store, snapshot);
            session.Restore(units);

            var bound = BindSession(session, profile, chosenName, callIds);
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
            // A handoff not yet sent belongs to the session it started, not to the resumed one.
            _pendingHandoffContext = null;
            _requestedMode = modeOverride ?? recordedMode ?? _requestedMode;
            _sessionCallIds = callIds;
            _diagnostics = bound.Diagnostics;
            _hookRunner = bound.HookRunner;
            _toolInvoker = bound.ToolInvoker;
            _currentClient = bound.Client;
            _provider = bound.Provider;
            // FR26: the resumed session's fill starts unreported and its warning armed.
            _promptTokens.Reset();
            _contextWarning.Rearm();
            committed = true;
            // DW-72/DW-89/DW-95: discovery and reference warnings belong to the adopted catalogs and the resumed
            // session's log only (DW-187); skill warnings replay before agent warnings, matching discovery order.
            LogDeferredWarnings(deferred);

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
            _terminal.WriteError($"cannot resume session {path}: {DisplayText.Safe(ex.Message)}");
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

        _terminal.WriteLine($"Resumed session {DisplayText.Safe(session.SessionId)} ({session.Transcript.Count} messages, profile '{DisplayText.Safe(chosenName)}', mode '{_requestedMode.ToWire()}').");

        _sessionStartExecuted = false;
        await EnsureSessionStartAsync("resume", cancellationToken).ConfigureAwait(false);

        return true;
    }

    /// <summary>
    /// Disposes the current provider client, then the session store (releasing the file lock).
    /// </summary>
    public void Dispose()
    {
        if (!BeginDispose())
        {
            return;
        }
        if (_loadTask is not null)
        {
            // The task never faults; a cancelled one is observed here, so no exception goes unobserved.
            try { _loadTask.GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { }
            _loadCts!.Dispose();
        }
        try
        {
            _provider.Dispose();
        }
        finally
        {
            try { _store.Dispose(); }
            finally
            {
                if (_ownsMcpConnections)
                {
                    _mcpConnections.DisposeAsync().AsTask().GetAwaiter().GetResult();
                }
            }
        }
        GC.SuppressFinalize(this);
    }

    public async ValueTask DisposeAsync()
    {
        if (!BeginDispose())
        {
            return;
        }
        if (_loadTask is not null)
        {
            try { await _loadTask.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            _loadCts!.Dispose();
        }
        try
        {
            if (_provider is IAsyncDisposable asyncProvider)
            {
                await asyncProvider.DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                _provider.Dispose();
            }
        }
        finally
        {
            try { _store.Dispose(); }
            finally
            {
                if (_ownsMcpConnections)
                {
                    await _mcpConnections.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Marks the REPL disposed, once, and cancels a background load still in progress under <see cref="_loadLock"/>, so
    /// it can no longer adopt into the store about to be released; the caller then waits for the task (it never faults)
    /// so nothing of it outlives the REPL. Returns false when the REPL was already disposed.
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
            _loadCts?.Cancel();
        }
        return true;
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
    /// The invoker reports its calls to the tool activity renderer and stops repeats at the profile's <c>loopLimit</c>;
    /// children build their own, unobserved invokers.
    /// </summary>
    private (DiagnosticsLog Diagnostics, HookRunner HookRunner, ToolInvoker ToolInvoker, IChatClient Client, IChatClient Provider) BindSession(
        Session.Session session, Profile profile, string profileName, ISet<string> callIds)
    {
        var diagnostics = new DiagnosticsLog(_sessionFolder, session.SessionId);
        var hookRunner = _customHookRunner ?? new HookRunner(_settings, executor: _hookExecutor, diagnostics: diagnostics, askBrake: _askBrake);
        var toolInvoker = new ToolInvoker(_sessionFolder, session.SessionId, _toolSettings, _gate, hookRunner,
            displayReads: _displayReads, diagnostics: diagnostics);
        toolInvoker.SetLoopLimit(profile.LoopLimit, profileName);
        toolInvoker.CallStarted += _toolActivity.Started;
        toolInvoker.CallCompleted += _toolActivity.Completed;
        var (pipeline, provider) = CreateClient(profile, callIds, toolInvoker, diagnostics, RecordRootProviderCall);
        return (diagnostics, hookRunner, toolInvoker, pipeline, provider);
    }

    private PrefixHashes CurrentPrefixHashes() => PrefixHashes.Compute(_tools, _prefixParts);

    internal sealed class McpDiagnosticRouter(BufferedHookDiagnostics buffer) : IHookDiagnostics
    {
        private readonly object _lock = new();
        private IHookDiagnostics? _target;
        // Servers whose stderr presence is already recorded, per session log. A log is identified by
        // its file path because each bind creates a new DiagnosticsLog instance for the same file.
        // Records buffered before the first bind drain into that log, so the buffer's set carries over.
        private readonly Dictionary<object, HashSet<string>> _stderrServersByLog = [];
        private HashSet<string> _stderrServers = new(StringComparer.Ordinal);

        public void Write(string kind, object fields)
        {
            lock (_lock)
            {
                if (fields is McpStderrDiagnostic stderr && !_stderrServers.Add(stderr.Server)) return;
                (_target ?? buffer).Write(kind, fields);
            }
        }

        internal void Bind(IHookDiagnostics target)
        {
            lock (_lock)
            {
                object key = target is DiagnosticsLog log ? log.FilePath : target;
                if (_stderrServersByLog.TryGetValue(key, out var existing))
                {
                    if (_target is null) existing.UnionWith(_stderrServers);
                    _stderrServers = existing;
                }
                else
                {
                    if (_target is not null) _stderrServers = new(StringComparer.Ordinal);
                    _stderrServersByLog[key] = _stderrServers;
                }
                buffer.DrainTo(target);
                _target = target;
            }
        }
    }

    private AgentTypeCatalog DiscoverAgents(IHookDiagnostics? diagnostics) => DiscoverAgents(AgentWarningLog(diagnostics));

    private AgentTypeCatalog DiscoverAgents(Action<string> warning) =>
        AgentTypeCatalog.Discover(_projectRoot, _settings, _userHomeOverride, warning);

    // DW-72: discovery cannot see the tool registry or skill catalog, so references are checked once both exist.
    private void WarnUnknownAgentReferences(AgentTypeCatalog agents, IEnumerable<AITool> tools,
        SkillCatalog skills, IHookDiagnostics? diagnostics) =>
        agents.WarnUnknownReferences(tools.Select(t => t.Name), skills.Entries.Select(s => s.Name),
            AgentWarningLog(diagnostics));

    // DW-187: discovery and reference warnings are written to the session log only, never to the terminal.
    private static Action<string> AgentWarningLog(IHookDiagnostics? diagnostics) => message =>
        diagnostics?.Write("agent-warning", new { message });

    private static Action<string> SkillWarningLog(IHookDiagnostics? diagnostics) => message =>
        diagnostics?.Write("skill-warning", new { message });

    private SkillCatalog DiscoverSkills(Action<string> warning) =>
        SkillCatalog.Discover(_projectRoot, _settings, _userHomeOverride, _xdgConfigHomeOverride, warning);

    // The Skill tool's body-size warning only: it is printed and logged. A Skill call can warn while sibling calls
    // run, so the warning takes the tool activity lock (FR21).
    private Action<string> SkillWarningSink(IHookDiagnostics? diagnostics) => message =>
    {
        _toolActivity.WriteStatus(message);
        diagnostics?.Write("skill-warning", new { message });
    };

    /// <summary>
    /// Delegating forwarder to <see cref="RepoMapHelper.BuildAsync"/> so callers continue working without breakage.
    /// </summary>
    public static Task<RepoMapSnapshot> BuildRepoMapAsync(string projectRoot, int tokenBudget,
        CancellationToken cancellationToken = default) =>
        RepoMapHelper.BuildAsync(projectRoot, tokenBudget, cancellationToken);

    /// <summary>
    /// Runs the map factory; any non-cancellation failure prints one warning and yields an empty map (DW-43).
    /// The failure is returned so the caller can log it once a diagnostics log exists.
    /// </summary>
    private Task<(RepoMapSnapshot Snapshot, Exception? Failure)> BuildRepoMapOrFallbackAsync(
        CancellationToken cancellationToken) =>
        RepoMapHelper.BuildOrFallbackAsync(_repoMapFactory, _projectRoot, _settings.CodeIntel?.RepoMapTokens ?? 4096, _terminal, cancellationToken);

    private static void WriteRepoMapFailure(DiagnosticsLog diagnostics, Exception failure) =>
        RepoMapHelper.WriteRepoMapFailure(diagnostics, failure);

    /// <summary>
    /// Everything a deferred start leaves as placeholders, built for one profile: the map (empty after a failure, which
    /// is kept for the log), both catalogs with their discovery and reference warnings, the tools with the Agent tool
    /// rebuilt for the discovered types, and the prefix with its hashes.
    /// </summary>
    private sealed record DeferredParts(RepoMapSnapshot Snapshot, Exception? RepoMapFailure, SkillCatalog Skills,
        IReadOnlyList<string> SkillWarnings, AgentTypeCatalog Agents, IReadOnlyList<string> AgentWarnings,
        IReadOnlyList<AITool> Tools, PrefixParts Parts, ChatMessage Prefix, PrefixHashes Hashes);

    /// <summary>
    /// Builds the <see cref="DeferredParts"/> for <paramref name="profile"/> from <paramref name="tools"/> (whose Agent
    /// tool is replaced); the single source of truth for the resume and background-load fill-ins. Discovery warnings
    /// are collected, not printed; a failed map build prints through <paramref name="repoMapWarning"/> only (DW-43).
    /// </summary>
    private async Task<DeferredParts> BuildDeferredPartsAsync(Profile profile, IReadOnlyList<AITool> tools,
        Action<string> repoMapWarning, CancellationToken cancellationToken)
    {
        var (snapshot, repoMapFailure) = await RepoMapHelper.BuildOrFallbackAsync(_repoMapFactory, _projectRoot,
            _settings.CodeIntel?.RepoMapTokens ?? 4096, repoMapWarning, cancellationToken).ConfigureAwait(false);
        var skillWarnings = new List<string>();
        var skillCatalog = DiscoverSkills(skillWarnings.Add);
        var agentWarnings = new List<string>();
        var agentCatalog = DiscoverAgents(agentWarnings.Add);
        var newTools = PromptAssembler.BuildToolsParameter(tools.Select(t => t.Name == "Agent" ? CreateAgentTool(agentCatalog) : t));
        agentCatalog.WarnUnknownReferences(newTools.Select(t => t.Name), skillCatalog.Entries.Select(s => s.Name), agentWarnings.Add);
        var parts = PromptAssembler.BuildPrefixParts(_projectRoot, profile, _userHomeOverride, snapshot, skillCatalog.Text,
            prompts: _prompts);
        var prefix = PromptAssembler.BuildStablePrefix(parts);
        var hashes = PrefixHashes.Compute(newTools, parts);
        return new DeferredParts(snapshot, repoMapFailure, skillCatalog, skillWarnings, agentCatalog, agentWarnings,
            newTools, parts, prefix, hashes);
    }

    /// <summary>
    /// Records the adopted parts' warnings in the current session's log: the map failure first, then skill warnings,
    /// then agent and reference warnings, matching discovery order. Nothing is written to the terminal, for the
    /// background load and for a resume alike (DW-187).
    /// </summary>
    private void LogDeferredWarnings(DeferredParts parts)
    {
        if (parts.RepoMapFailure is not null)
        {
            WriteRepoMapFailure(_diagnostics, parts.RepoMapFailure);
        }
        var skillWarning = SkillWarningLog(_diagnostics);
        var agentWarning = AgentWarningLog(_diagnostics);
        foreach (string warning in parts.SkillWarnings) skillWarning(warning);
        foreach (string warning in parts.AgentWarnings) agentWarning(warning);
    }

    private string CanonicalProfileName(string name) => ProfileResolver.CanonicalProfileName(_settings, name);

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
        _terminal.WriteLine("  /diff                 Show every change since the session started (git repositories only)");
        _terminal.WriteLine("  /context              Show what fills the model's context and how full it is");
        _terminal.WriteLine("  /handoff              Write a handoff file and offer to continue in a fresh session");
        _terminal.WriteLine("                        /handoff review <file> opens a handoff in $VISUAL or $EDITOR and marks it reviewed");
        _terminal.WriteLine("  /edit                 Write a multi-line prompt in $VISUAL or $EDITOR");
        _terminal.WriteLine("  /reasoning on|off     Toggle reasoning display (always stored in transcript)");
        _terminal.WriteLine("  /<skill-name> [text]  Run a skill (Tab after / lists them)");
        _terminal.WriteLine("  /help                 Show this help message");
        _terminal.WriteLine("  /exit                 Exit the session");
    }
}
