using System.Diagnostics.CodeAnalysis;
using System.Security;
using System.Text;
using CodeNinja.Agents;
using CodeNinja.CodeIntel;
using CodeNinja.Config;
using CodeNinja.Hooks;
using CodeNinja.Jev;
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

namespace CodeNinja.Cli;

/// <summary>
///     Interactive REPL loop for CodeNinja sessions (FR1, AC).
///     Supports streaming answers, reasoning visibility toggle, profile switching, session resume,
///     help, and session exit. Each session is persisted to its JSONL file (AD-14).
/// </summary>
/// <remarks>
///     A REPL is built only by <see cref="CreateAsync" />, which <see cref="ReplFactory" /> calls: it connects the MCP
///     servers, builds the repository map and captures the <c>/diff</c> baseline without blocking. It owns a
///     session-lifetime token, linked to the token <see cref="CreateAsync" /> was given: the background startup load and the line editor's file listing run under it.
///     Ending the session (Ctrl+D or end of input, <c>/exit</c>, Ctrl+C on an empty line) unwinds the caller's
///     <c>await using</c>: <see cref="DisposeAsync" /> cancels that token, waits for the background load, and then releases
///     the provider client, the session file lock, owned MCP connections, the language servers and the diagnostics log.
/// </remarks>
public partial class Repl : IAsyncDisposable
{
    /// <summary>The line after an interactive turn the provider rejected as too long (FR28).</summary>
    private const string _ContextTooLongOffer = "the context is too long for the model; type /handoff to continue in a fresh session";
    private const string _PlanOffer = "Implement in edit mode? [Y/n or type instructions]";
    private const string _DefaultPlanPrompt = "Implement the plan.";
    private readonly JevAskBrake _askBrake;
    private readonly Lazy<ChatGptSignIn> _chatGptSignIn;
    private readonly IChildRouter _childRouter;

    private readonly Func<Profile, ISet<string>, IChatClient> _clientFactory;

    // Armed for each new or resumed session; warns once each time the fill crosses context.warnPercent. It re-arms when
    // the fill falls below the threshold after a prompt, or right after a /profile switch that puts it there, through the
    // new profile's window or, for an estimated fill, its prompt (DW-170).
    private readonly ContextWarningLatch _contextWarning = new();

    // The display-only reads of Write/Edit targets of every invoker this REPL builds, the session's and each child's.
    private readonly DisplayReadBudget _displayReads;

    private readonly IHookProcessExecutor _hookExecutor;
    private readonly AITool _invalidToolCall;
    private readonly JevDecisions _jevDecisions;

    // The session lifetime: linked to CreateAsync's token and canceled when disposal begins (BeginDispose). The background
    // load and the line editor's file listing run under it.
    private readonly CancellationTokenSource _lifetime;

    // The background startup load: the deferred parts built off the critical path, adopted under _loadLock exactly once.
    // Null unless the REPL was created with a background load.
    private readonly Lock _loadLock = new();
    private readonly Task? _loadTask;

    // The session's language servers (AD-18), shared by the LSP tool of the session and its children; started lazily.
    private readonly LspManager _lspManager;
    private readonly int _maxRepairs;
    private readonly McpConnections _mcpConnections;
    private readonly McpDiagnosticRouter _mcpDiagnostics;
    private readonly bool _ownsMcpConnections;

    private readonly string _projectRoot;

    // FR26: the root session's last provider-reported prompt tokens. Only pipelines built by BindSession and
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

    private readonly JevSkillHinter _skillHinter;

    // Shared by the session's Search and Symbols tools and by each child's Search tool (one definition cache).
    private readonly SymbolIndex _symbolIndex = new();

    private readonly ITerminal _terminal;

    // Shows the main session's tool calls and owns the lock child status lines share (FR21).
    private readonly ToolActivityRenderer _toolActivity;
    private readonly ToolSettings _toolSettings;
    private readonly string? _userHomeOverride;
    private readonly string? _xdgConfigHomeOverride;
    private AgentTypeCatalog _agentCatalog = AgentTypeCatalog.Default;
    private AgentMode? _announcedMode;
    private ChatMessage _currentPrefix;

    private DiagnosticsLog _diagnostics;

    private bool _disposed;

    // FR28: during a one-shot run, asked after each answered round whether to stop the turn for a handoff; null in the REPL.
    private Func<bool>? _handOffAfterRound;

    // The <cn-context kind="handoff"> block a session started by /handoff carries in its first user message (FR27).
    private string? _pendingHandoffContext;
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
    ///     Composes the REPL from what <see cref="CreateAsync" /> prepared; it never blocks. Only <see cref="CreateAsync" />
    ///     calls it.
    /// </summary>
    /// <param name="services">The process's services; each set <see cref="ReplOptions" /> member wins over its service.</param>
    /// <param name="options">
    ///     The optional parts, with <see cref="ReplOptions.McpConnections" /> connected, and <see cref="ReplOptions.RepoMap" />
    ///     built unless the start defers the map or loads it in the background.
    /// </param>
    /// <param name="cancellationToken"><see cref="CreateAsync" />'s token, which the session-lifetime token is linked to.</param>
    /// <param name="startup">
    ///     What <see cref="CreateAsync" /> prepared: the MCP diagnostics router it connected through, the map's failure,
    ///     whether the REPL owns the connections and the <c>/diff</c> baseline.
    /// </param>
    private Repl(ReplServices services, string projectRoot, Settings settings, Profile initialProfile, ITerminal terminal, ReplOptions options, CancellationToken cancellationToken, AsyncStartup startup)
    {
        var clientFactory = options.ClientFactory;
        var sessionClientFactory = options.SessionClientFactory;
        var mcpConnections = options.McpConnections;
        var jsonLines = options.JsonLines;
        var chatGptSignIn = options.ChatGptSignIn;
        var initialMode = options.InitialMode;
        var deferRepoMap = options.DeferRepoMap;
        var backgroundLoad = options.BackgroundLoad;
        var repoMap = options.RepoMap;
        var repoMapFailure = startup.RepoMapFailure;

        if (clientFactory != null && sessionClientFactory != null)
        {
            throw new ArgumentException($"Pass either {nameof(ReplOptions.ClientFactory)} or {nameof(ReplOptions.SessionClientFactory)}, not both.", nameof(options));
        }

        _projectRoot = projectRoot ?? throw new ArgumentNullException(nameof(projectRoot));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        CurrentProfile = initialProfile ?? throw new ArgumentNullException(nameof(initialProfile));
        _terminal = terminal ?? throw new ArgumentNullException(nameof(terminal));
        _toolActivity = new ToolActivityRenderer(_terminal, _projectRoot);

        // DW-153: a given name is stored as its settings key, like the switch line and resume.
        CurrentProfileName = options.ProfileName != null ? CanonicalProfileName(options.ProfileName) : FindProfileName(initialProfile);
        _hookExecutor = options.HookExecutor ?? services.HookExecutor;
        _displayReads = services.DisplayReads;
        var earlyDiagnostics = options.DiagnosticsBuffer ?? new BufferedHookDiagnostics();
        _mcpDiagnostics = startup.McpDiagnostics;

        // Jev decisions (search.rerank FR10, subagent.route FR11, skill.hint FR12, hook.askBrake FR7) log through the
        // router, which buffers until a session log binds.
        _jevDecisions = options.JevClient is { } jevClient
            ? new JevDecisions(jevClient, _settings.Jev, _mcpDiagnostics)
            : JevDecisions.Create(_settings, _mcpDiagnostics, services.JevHttpClient);

        // A profile that needs a ChatGPT sign-in nobody made is no route candidate, like one whose ${VAR} is unset.
        _childRouter = new JevChildRouter(_jevDecisions, _settings, p => SignInProblem(p) is null);
        _skillHinter = new JevSkillHinter(_jevDecisions);
        _sensitiveFiles = SensitiveFiles.FromSettings(_projectRoot, _settings);
        _askBrake = new JevAskBrake(_jevDecisions, _sensitiveFiles);
        _userHomeOverride = options.UserHomeOverride;
        _xdgConfigHomeOverride = options.XdgConfigHomeOverride;
        _prompts = options.Prompts ?? PromptLibrary.BuiltIn;
        _resolveExecutable = options.ResolveExecutable ?? services.ExecutableResolver.Resolve;

        // The terminal writes response text and the second Ctrl+C's error to its own stream, so it must be this one.
        if (terminal is OneShotTerminal oneShot && !ReferenceEquals(oneShot.JsonLines, jsonLines))
        {
            throw new ArgumentException("The one-shot terminal's event stream must be the one passed to the Repl.", nameof(jsonLines));
        }

        JsonLines = jsonLines;

        // One sign-in for every client this REPL creates (the session's, each /profile switch's and each child's) and
        // for every sign-in check. Unless the caller passed one, it is made when the first profile that needs it is
        // used, and its warnings go to the terminal's error output.
        _chatGptSignIn = new Lazy<ChatGptSignIn>(() => chatGptSignIn ?? services.SignInFactory.Create(line => _terminal.WriteError(DisplayText.Safe(line))));
        _clientFactory = sessionClientFactory
                         ?? (clientFactory != null
                             ? (p, _) => clientFactory(p)
                             : (p, ids) => services.ClientFactory.Create(p, ids,
                                 ProtocolClientSupport.UsesChatGptSignIn(p) ? _chatGptSignIn.Value : null));

        _sessionFolder = options.SessionFolder ?? SessionPaths.GetSessionFolder(_projectRoot);
        _ownsMcpConnections = startup.OwnsMcpConnections;
        _mcpConnections = mcpConnections ?? throw new ArgumentException("CreateAsync connects the MCP servers first.", nameof(options));
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _lspManager = new LspManager(_projectRoot, _settings.Lsp);

        // Both deferred starts construct with placeholders; only the background one fills them in itself.
        var placeholders = deferRepoMap || backgroundLoad;
        try
        {
            // Tools and the choke point are built once per session (AD-5, AD-7).
            _toolSettings = _settings.Tools ?? new ToolSettings();
            _shellTool = BuiltInTools.ShellToolName(_toolSettings);
            var skillTool = SkillToolFactory.Create(
                () => _skillCatalog,
                () => _toolSettings.EffectiveMaxResultChars,
                message => SkillWarningSink(_diagnostics)(message),
                () => Session?.Transcript ?? [],
                SkillToolFactory.Description(_shellTool));

            _agentCatalog = placeholders ? AgentTypeCatalog.Default : DiscoverAgents(earlyDiagnostics);
            var searchRanker = new JevSearchRanker(_jevDecisions, _projectRoot);
            Tools = PromptAssembler.BuildToolsParameter(BuiltInTools.Create(_projectRoot, _settings, CurrentProfile.EditFormat,
                    searchRanker, _symbolIndex, _lspManager)
                .Append(skillTool).Append(CreateAgentTool(_agentCatalog)).Concat(McpTools.Create(_mcpConnections)));

            _invalidToolCall = InvalidToolCallTool.Create(Tools.Select(t => t.Name));
            _maxRepairs = _settings.Providers?.MaxRepairs ?? ProvidersSettings.DefaultMaxRepairs;
            Gate = new ModeGate(_projectRoot, _toolSettings.Bash?.ReadOnlyPrefixes,
                powerShellReadOnlyPrefixes: _toolSettings.PowerShell?.ReadOnlyPrefixes) { Mode = initialMode };

            Mode = initialMode;

            _repoMapFactory = options.RepoMapFactory ?? services.RepoMapSource.BuildAsync;

            // DW-43: a failed map build never stops the session; its diagnostic is logged once the session is bound.
            // CreateAsync built the map unless this start defers it, which constructs with the empty placeholder.
            var snapshot = repoMap ?? RepoMapSnapshot.Empty;

            // DW-96/DW-187: startup skill warnings stay off the terminal; they are buffered with the startup agent
            // warnings, so they drain into the new session log when _mcpDiagnostics binds.
            _skillCatalog = placeholders ? SkillCatalog.Empty : DiscoverSkills(SkillWarningLog(earlyDiagnostics));
            if (!placeholders)
            {
                WarnUnknownAgentReferences(_agentCatalog, Tools, _skillCatalog, earlyDiagnostics);
            }

            _prefixParts = PromptAssembler.BuildPrefixParts(_projectRoot, CurrentProfile, _userHomeOverride, snapshot, _skillCatalog.Text,
                prompts: _prompts, shellTool: _shellTool);

            _currentPrefix = PromptAssembler.BuildStablePrefix(_prefixParts);

            // FR22: a new session's /diff baseline, captured by CreateAsync; a resume placeholder adopts the resumed
            // session's instead, and a background start supplies it on adoption, before the file exists.
            var baselineTree = placeholders ? null : startup.BaselineTree;

            // A new session: its file is created lazily, with a header describing the state at that moment (AD-14).
            var sessionId = Guid.CreateVersion7().ToString();
            _store = SessionStore.Create(_sessionFolder, sessionId, () =>
            {
                var hashes = CurrentPrefixHashes();
                _recordedPrefix = hashes;

                return new SessionHeader(sessionId, _projectRoot, CurrentProfileName, hashes);
            }, baselineTree);

            Session = new Session.Session(_projectRoot, CurrentProfile, sessionId, _store, snapshot);
            SessionCallIds = new HashSet<string>(StringComparer.Ordinal);
            if (_terminal is ConsoleTerminal console)
            {
                console.Suggestions = new ReplSuggestions(_projectRoot, _settings, () => _skillCatalog,
                    p => SignInProblem(p) is null, _sessionFolder, () => Session?.SessionId, _sensitiveFiles,
                    effectiveSettings: ConfigSuggestionSettings, lifetime: _lifetime.Token);

                console.Rotate = RotatePrompt;
                console.Editor = EditText;
            }

            var bound = BindSession(Session, CurrentProfile, CurrentProfileName, SessionCallIds);
            _diagnostics = bound.Diagnostics;
            HookRunner = bound.HookRunner;
            ToolInvoker = bound.ToolInvoker;
            Client = bound.Client;
            _provider = bound.Provider;
            if (repoMapFailure is not null)
            {
                WriteRepoMapFailure(_diagnostics, repoMapFailure);
            }

            // A background start is a normal new session: its MCP diagnostics bind now, and the startup warnings
            // discovered later go straight to this log. Only a resume placeholder waits for the adopted session.
            if (!deferRepoMap)
            {
                _mcpDiagnostics.Bind(_diagnostics);
            }

            if (backgroundLoad)
            {
                var loadToken = _lifetime.Token;
                _loadTask = Task.Run(() => LoadInBackgroundAsync(loadToken), loadToken);
            }
        }
        catch
        {
            // CreateAsync releases the MCP connections it made. The LSP manager starts no server before the first LSP
            // call, so it holds nothing to release yet.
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
    ///     The current session's tool-call id set (DW-2): passed to every provider client created by the default factory or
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
    ///     waits for a background load (it never faults; a canceled one is observed here, so no exception goes unobserved),
    ///     then disposes the provider client, the session store (releasing the file lock), owned MCP connections, the
    ///     language servers and the diagnostics log.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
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
                _diagnostics?.Dispose();
            }
        }

        GC.SuppressFinalize(this);
    }

    /// <summary>
    ///     Why <paramref name="profile" /> cannot be used for want of a ChatGPT sign-in: null when it does not sign its
    ///     requests with one (<c>provider.auth: "chatgpt"</c>), or when <paramref name="signIn" /> can be tried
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
    ///     The sign-in a <c>provider.auth: "chatgpt"</c> profile signs its requests with, required for such a profile.
    ///     Other profiles never use it.
    /// </param>
    /// <exception cref="ArgumentNullException">A <c>provider.auth: "chatgpt"</c> profile and no <paramref name="chatGptSignIn" />.</exception>
    public static IChatClient CreateDefaultClient(Profile profile, ISet<string> sessionCallIds, HttpMessageHandler? handler = null,
        ChatGptSignIn? chatGptSignIn = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(sessionCallIds);
        if (ProtocolClientSupport.UsesChatGptSignIn(profile))
        {
            ArgumentNullException.ThrowIfNull(chatGptSignIn);
        }

        var httpClient = handler == null ? new HttpClient() : new HttpClient(handler, true);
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
    ///     Creates a <see cref="Repl" />, the only way to build one: connects the MCP servers (unless
    ///     <see cref="ReplOptions.McpConnections" /> are given), builds the repository map and captures the new session's
    ///     <c>/diff</c> baseline (unless the start defers the map or loads it in the background), all without blocking
    ///     (DW-65), then composes the tools and the session. For example, null <see cref="ReplOptions.Prompts" /> means the
    ///     shipped prompt text only. The caller disposes the REPL with <c>await using</c>. <see cref="ReplFactory" /> calls
    ///     it with the process's <paramref name="services" />.
    /// </summary>
    /// <param name="services">The process's services; each set <see cref="ReplOptions" /> member wins over its service.</param>
    /// <param name="options">The optional parts; <see cref="ReplOptions.Default" /> when null.</param>
    /// <param name="cancellationToken">
    ///     Cancels the startup; the REPL's session-lifetime token stays linked to it, so cancelling it later also stops the
    ///     background load and the file listing.
    /// </param>
    internal static async Task<Repl> CreateAsync(ReplServices services, string projectRoot, Settings settings, Profile initialProfile, ITerminal terminal, ReplOptions? options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(projectRoot);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(initialProfile);
        ArgumentNullException.ThrowIfNull(terminal);
        options ??= ReplOptions.Default;

        if (options.ClientFactory != null && options.SessionClientFactory != null)
        {
            throw new ArgumentException($"Pass either {nameof(ReplOptions.ClientFactory)} or {nameof(ReplOptions.SessionClientFactory)}, not both.", nameof(options));
        }

        cancellationToken.ThrowIfCancellationRequested();

        var earlyDiagnostics = options.DiagnosticsBuffer ?? new BufferedHookDiagnostics();
        var mcpDiagnostics = new McpDiagnosticRouter(earlyDiagnostics);

        var connections = options.McpConnections;
        var ownsConnections = false;

        if (connections is null)
        {
            connections = await McpConnections.ConnectAsync(projectRoot, settings.Mcp, terminal.WriteError, mcpDiagnostics, cancellationToken);
            ownsConnections = true;
        }

        Repl repl;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            var snapshot = options.RepoMap;
            Exception? repoMapFailure = null;
            if (snapshot is null && !options.DeferRepoMap && !options.BackgroundLoad)
            {
                var mapFactory = options.RepoMapFactory ?? services.RepoMapSource.BuildAsync;
                (snapshot, repoMapFailure) = await RepoMapHelper.BuildOrFallbackAsync(
                    mapFactory,
                    projectRoot,
                    settings.CodeIntel?.RepoMapTokens ?? 4096,
                    terminal,
                    cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();

            // FR22: a new session's /diff baseline, before anything can create its file. A deferred start has none yet: a
            // resume adopts the resumed session's, and a background load captures it before adoption.
            var baselineTree = options.DeferRepoMap || options.BackgroundLoad
                ? null
                : await CaptureBaselineAsync(projectRoot, options.SessionFolder ?? SessionPaths.GetSessionFolder(projectRoot),
                    terminal, cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();

            repl = new Repl(services, projectRoot, settings, initialProfile, terminal,
                options with { RepoMap = snapshot, DiagnosticsBuffer = earlyDiagnostics, McpConnections = connections },
                cancellationToken, new AsyncStartup(mcpDiagnostics, repoMapFailure, ownsConnections, baselineTree));
        }
        catch (Exception ex)
        {
            if (ownsConnections)
            {
                try
                {
                    await (ex is OperationCanceledException || cancellationToken.IsCancellationRequested
                        ? connections.AbortAsync()
                        : connections.DisposeAsync());
                }
                catch
                {
                    // Suppress secondary cleanup errors to avoid masking initialization exceptions
                }
            }

            throw;
        }

        // Canceled while the REPL was being composed: its lifetime is over before it began, so it is no session to run.
        if (!cancellationToken.IsCancellationRequested)
        {
            return repl;
        }

        await repl.DisposeAsync();
        cancellationToken.ThrowIfCancellationRequested();

        return repl;
    }

    public async Task<int> RunAsync(CancellationToken cancellationToken = default)
    {
        ShowLogo();

        // FR28: handoffs written by unattended runs come first.
        ShowUnreviewedHandoffs();
        _terminal.WriteLine($"CodeNinja interactive session started ({DisplayText.Safe(CurrentProfile.ModelId ?? string.Empty)}). Type /help for commands, Ctrl+D or /exit to quit.");

        await EnsureSessionStartAsync("startup", cancellationToken);

        // The next input when it is not typed: a skill command answered at the plan offer, run once the turn it answered has finished.
        string? pending = null;
        while (!cancellationToken.IsCancellationRequested)
        {
            string? line;

            // A goal set by /goal (typed, or answered at the plan offer) runs its condition as the next prompt.
            var directive = TakeGoalDirective();
            if (directive != null)
            {
                line = directive;
            }
            else if (pending != null)
            {
                line = pending;
                pending = null;
            }
            else
            {
                _atPrompt = true;
                _terminal.Write(Prompt);
                line = _terminal.ReadLine();
                _atPrompt = false;
            }

            // Null input indicates EOF / Ctrl+D (AC)
            if (line == null)
            {
                _terminal.WriteLine();
                break;
            }

            var trimmed = line.Trim();

            if (string.IsNullOrEmpty(trimmed))
            {
                continue;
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
                    var shouldExit = await HandleSlashCommandAsync(trimmed, cancellationToken);

                    if (shouldExit)
                    {
                        break;
                    }

                    continue;
                }

                prompt = skillPrompt;
            }

            // UserPromptSubmit hook
            var promptHookResult = await RunUserPromptSubmitHookAsync(prompt, cancellationToken);

            if (promptHookResult.IsBlocked)
            {
                continue;
            }

            // A skill command activates its skill only once the prompt may go ahead.
            AssistantExchangeUnit? skillUnit = null;
            if (skillName != null)
            {
                skillUnit = await ActivateSkillAsync(skillName, cancellationToken);

                if (skillUnit == null)
                {
                    continue;
                }
            }

            // Normal user prompt: execute turn through TurnLoop (AD-2, AD-5)
            var skillHint = await SkillHintAsync(prompt, cancellationToken);
            var contextBlocks = PrepareTurnContextBlocks(promptHookResult, GoalDirectiveBlock(directive), skillHint);

            if (skillUnit != null)
            {
                ShowSkillCall(skillUnit);
            }

            var turnLoop = new TurnLoop(Session, Client, _terminal, Tools, ToolInvoker);
            var result = await turnLoop.RunTurnAsync(prompt, _currentPrefix, cancellationToken, contextBlocks, skillUnit);

            // Post-turn path, applied to every turn result including an accepted edit turn (whose PlanPath is null).
            while (true)
            {
                result = await HandleStopHooksAsync(result, cancellationToken);
                result = await PursueGoalAsync(result, cancellationToken);

                if (!result.IsSuccess || result.PlanPath is not { } plan)
                {
                    break;
                }

                var (editResult, command) = await OfferPlanHandoffAsync(plan, cancellationToken);
                if (command != null && TryParseSkillCommand(command, out _, out _))
                {
                    pending = command;
                    break;
                }

                if (command != null && await HandleSlashCommandAsync(command, cancellationToken))
                {
                    return 0;
                }

                if (editResult == null)
                {
                    break;
                }

                result = editResult;
            }

            if (result.IsSuccess && !result.IsCanceled)
            {
                ShowContextMeter();
            }
            else if (!result.IsCanceled && ContextOverflow.IsContextTooLong(result.Error))

                // FR28: TurnLoop has printed the error; only offer the handoff, never start one here.
            {
                _terminal.WriteError(_ContextTooLongOffer);
            }
        }

        return 0;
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
    ///     Waits for a background start's load (map, catalogs, tools, prefix and baseline), which is adopted by the time its
    ///     task completes. Prints one <c>loading repository map…</c> line to stderr only when it has to wait; a synchronous
    ///     start, a resume placeholder and a completed load return at once.
    /// </summary>
    private async Task EnsureLoadedAsync(CancellationToken cancellationToken)
    {
        if (_loadTask is null || _loadTask.IsCompleted)
        {
            return;
        }

        _terminal.WriteError("loading repository map…");
        await _loadTask.WaitAsync(cancellationToken);
    }

    /// <summary>
    ///     The background start's load: builds the deferred parts and captures the <c>/diff</c> baseline, then adopts them
    ///     under <see cref="_loadLock" /> unless the REPL was disposed meanwhile. It never writes to the terminal (the line
    ///     editor cannot redraw after a foreign write) and never faults: the map's own failure is logged on adoption
    ///     (DW-43), cancellation ends it silently, and any other failure leaves the placeholders with one diagnostics record.
    /// </summary>
    private async Task LoadInBackgroundAsync(CancellationToken cancellationToken)
    {
        try
        {
            // The map warning text is dropped: the failure itself is logged once below.
            var parts = await BuildDeferredPartsAsync(CurrentProfile, Tools, _ => { }, cancellationToken)
                ;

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
    ///     The user's <c>Skill</c> call for <c>/&lt;skill-name&gt;</c> (AD-15): an assistant <c>Skill</c> call
    ///     <c>{"name": …}</c> and its result from <see cref="SkillActivation.ActivateAsync" />, the text the model would get
    ///     (<c>Skill already loaded</c> included), as one unit for the turn to commit after its user message. No hook runs
    ///     for it. On an activation error, prints the error to stderr and returns null, so nothing is sent.
    /// </summary>
    private async Task<AssistantExchangeUnit?> ActivateSkillAsync(string name, CancellationToken cancellationToken)
    {
        var activation = new SkillActivation(() => _skillCatalog, () => _toolSettings.EffectiveMaxResultChars, SkillWarningSink(_diagnostics));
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
            _toolActivity.Started(new ToolCallStarted(new FunctionInvocationContext(), function,
                new AIFunctionArguments(call.Arguments)));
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
    ///     FR26: after an interactive prompt's post-turn path, one meter line on stderr and, with a window, the warning when
    ///     the fill crosses <c>context.warnPercent</c>, which offers <c>/handoff</c> (FR28). Display-only (NFR18): never in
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
    ///     <c>/context</c> (FR26): each part of the context with its estimated tokens and window share, and the total, on
    ///     stdout. Display-only (NFR18).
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
            _diagnostics?.Write("hook", new { @event = "SessionStart", error = ex.Message });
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
    ///     The <c>skill.hint</c> block (FR12) for a user prompt that starts a turn, or null. Runs after an unblocked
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
    ///     The root session's <c>Stop</c> hooks after a successful turn (AD-8), each blocking one continuing the turn with its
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
        var result = await RunStopHookLoopAsync(initialResult, HookRunner, _diagnostics, "Stop",
            stopHookActive => new HookContext(
                Session.SessionId,
                _store.FilePath,
                _projectRoot,
                Mode.ToPermissionMode(),
                StopHookActive: stopHookActive),
            current => !current.IsSuccess || current.IsCanceled,
            null,
            async (_, stopResult) =>
            {
                // DW-97: the reason becomes the user prompt after the real context blocks, so it cannot forge one.
                var continuationPrompt = !string.IsNullOrWhiteSpace(stopResult.Reason)
                    ? HookModels.EscapeContextTags(stopResult.Reason)
                    : "Stop hook continuation";

                var turnLoop = new TurnLoop(Session, Client, _terminal, Tools, ToolInvoker, _handOffAfterRound);

                // AD-8: the blocking Stop result's additionalContext rides only on this continuation turn,
                // after any mode block from BeginTurn(); it is rebuilt fresh on every iteration.
                var contextBlocks = BeginTurn().ToList();
                if (!string.IsNullOrWhiteSpace(stopResult.AdditionalContext))
                {
                    contextBlocks.Add(HookModels.FormatHookContextBlock(stopResult.AdditionalContext));
                }

                var continued = await turnLoop.RunTurnAsync(continuationPrompt, _currentPrefix, cancellationToken, contextBlocks);

                if (continued.PlanPath != null)
                {
                    planPath = continued.PlanPath;
                }

                toolCalls += continued.ToolCalls;

                return continued;
            },
            cancellationToken);

        return result with { PlanPath = planPath, ToolCalls = toolCalls };
    }

    /// <summary>
    ///     The plan→edit handoff (FR17): asks <see cref="_PlanOffer" />; on acceptance reads the plan, switches to edit mode,
    ///     records <c>planAccepted</c> after the <c>mode</c> event and runs an edit turn whose user message carries the plan
    ///     in a <c>&lt;cn-context kind="plan"&gt;</c> block, returning that turn's result. A decline (or EOF) leaves the mode
    ///     unchanged and runs nothing; a <c>/</c>-prefixed answer declines too and is returned as the slash command to handle.
    ///     A UserPromptSubmit hook that blocks the handoff prompt (or throws) also leaves the mode unchanged and runs nothing.
    /// </summary>
    private async Task<PlanHandoff> OfferPlanHandoffAsync(string planPath, CancellationToken cancellationToken)
    {
        _terminal.Write(_PlanOffer + " ");
        var answer = _terminal.ReadLine();

        if (answer?.Trim() is { } command && command.StartsWith('/'))
        {
            return new PlanHandoff(null, command);
        }

        var prompt = ParsePlanAnswer(answer);

        if (prompt == null)
        {
            return new PlanHandoff(null, null);
        }

        var relative = Path.GetRelativePath(Gate.ProjectRoot, planPath).Replace(Path.DirectorySeparatorChar, '/');
        string content;
        try
        {
            content = File.ReadAllText(planPath, Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or SecurityException)
        {
            _terminal.WriteError($"cannot read plan {relative}: {ex.Message}");

            return new PlanHandoff(null, null);
        }

        // DW-38: the UserPromptSubmit hook runs under the edit permission mode, but if it blocks (or throws) no edit turn
        // starts, so the mode requested before the handoff is restored; no mode event has been recorded at that point.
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

            return new PlanHandoff(null, null);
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

        var contextBlocks = PrepareTurnContextBlocks(promptHookResult, AgentModes.PlanContextBlock(content), skillHint);
        try
        {
            _store.AppendPlanAcceptedEvent(relative);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _terminal.WriteError($"cannot record planAccepted in {_store.FilePath}: {ex.Message}");
        }

        var turnLoop = new TurnLoop(Session, Client, _terminal, Tools, ToolInvoker);
        var result = await turnLoop.RunTurnAsync(prompt, _currentPrefix, cancellationToken, contextBlocks);

        return new PlanHandoff(result, null);
    }

    /// <summary>
    ///     The edit turn's prompt for an offer answer, or null for a decline: empty/<c>y</c>/<c>yes</c> →
    ///     <see cref="_DefaultPlanPrompt" />; <c>n</c>/<c>no</c> or EOF → null; any other text → that text, trimmed.
    /// </summary>
    private static string? ParsePlanAnswer(string? answer)
    {
        if (answer == null)
        {
            return null;
        }

        var trimmed = answer.Trim();

        return trimmed.ToLowerInvariant() switch
        {
            "" or "y" or "yes" => _DefaultPlanPrompt,
            "n" or "no" => null,
            _ => trimmed
        };
    }

    /// <summary>
    ///     Records the mode for the next prompt's turn; a turn in progress keeps the mode it started with.
    /// </summary>
    private void RequestMode(AgentMode mode)
    {
        Mode = mode;
    }

    /// <summary>
    ///     Applies the requested mode to the gate for the turn about to start (AD-7). When it differs from the mode last
    ///     announced to this session's model, records a <c>mode</c> event (before the user message) and returns the
    ///     <c>&lt;cn-context kind="mode"&gt;</c> block for that user message; otherwise returns no blocks.
    /// </summary>
    private IReadOnlyList<string> BeginTurn()
    {
        var mode = Mode;
        Gate.Mode = mode;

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

        return [mode.ContextBlock(_shellTool)];
    }

    /// <summary>
    ///     Creates a provider client for <paramref name="profile" /> over <paramref name="callIds" /> and wraps it in the
    ///     provider-diagnostics decorator (innermost: one <c>provider</c> event per request), the repair decorator and FICC. Returns the pipeline and the raw provider (which the REPL owns and disposes).
    ///     No field is changed; if wrapping fails the new provider is disposed (unless it is the one in use).
    /// </summary>
    /// <param name="onProviderCall">
    ///     Also gets each request's record: root-session pipelines pass one for the context meter
    ///     (FR26) and the jsonl <c>usage</c> events, and a child's pipeline passes one for its own <c>usage</c> events.
    /// </param>
    private ClientPipeline CreateClient(Profile profile, ISet<string> callIds, ToolInvoker invoker, DiagnosticsLog diagnostics, Action<ProviderCallRecord>? onProviderCall = null)
    {
        var provider = _clientFactory(profile, callIds)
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
    ///     <c>/profile &lt;name&gt;</c> (AD-14): builds the new profile, prefix and provider into locals, persists the
    ///     <c>profile</c> (and, if the prefix changed, <c>prefix</c>) event in one append when the session file exists,
    ///     and only then commits and disposes the replaced provider. Any failure keeps the current profile. A committed
    ///     switch re-arms the context warning when it puts the fill below <c>context.warnPercent</c> (DW-170).
    /// </summary>
    private void SwitchProfile(string profileName)
    {
        IChatClient? newProvider = null;
        Profile resolved;

        // DW-152: the settings key (or the typed text when none matches) names the profile in success and failure.
        var canonicalName = CanonicalProfileName(profileName);
        PrefixParts parts;
        ChatMessage prefix;
        IChatClient pipeline;
        try
        {
            resolved = ProfileResolver.ResolveProfile(_settings, canonicalName);

            if (SignInProblem(resolved) is { } signInProblem)
            {
                throw signInProblem;
            }

            parts = PromptAssembler.BuildPrefixParts(_projectRoot, resolved, _userHomeOverride, Session.RepoMap, _skillCatalog.Text, prompts: _prompts, shellTool: _shellTool);

            prefix = PromptAssembler.BuildStablePrefix(parts);
            (pipeline, newProvider) = CreateClient(resolved, SessionCallIds, ToolInvoker, _diagnostics, RecordRootProviderCall);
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
        var recordedPrefix = _recordedPrefix;
        if (_store.IsCreated)
        {
            var hashes = PrefixHashes.Compute(Tools, parts);
            var prefixEvent = _recordedPrefix == null || _recordedPrefix.ChangedParts(hashes).Count > 0 ? hashes : null;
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
        CurrentProfile = resolved;
        CurrentProfileName = canonicalName;
        Session.CurrentProfile = resolved;
        ToolInvoker.SetLoopLimit(resolved.LoopLimit, canonicalName);
        _prefixParts = parts;
        _currentPrefix = prefix;
        _recordedPrefix = recordedPrefix;
        Client = pipeline;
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
    ///     Snapshots the working tree as a new session's <c>/diff</c> baseline (FR22) and returns its tree id; null outside
    ///     a git work tree, or after a failure, which prints one warning to stderr. The session continues either way.
    /// </summary>
    private static async Task<string?> CaptureBaselineAsync(string projectRoot, string sessionFolder, ITerminal terminal,
        CancellationToken cancellationToken)
    {
        var result = await WorkingTreeSnapshots.CaptureAsync(projectRoot, sessionFolder, cancellationToken);
        if (result.Status == SnapshotStatus.Failed)
        {
            terminal.WriteError($"warning: /diff baseline not recorded: {DisplayText.Safe(result.Text)}");
        }

        return result.Status == SnapshotStatus.Ok ? result.Text : null;
    }

    /// <summary>This project's <see cref="CaptureBaselineAsync(string, string, ITerminal, CancellationToken)" />, for a session started by <c>/handoff</c>.</summary>
    private Task<string?> CaptureBaselineAsync(CancellationToken cancellationToken)
    {
        return CaptureBaselineAsync(_projectRoot, _sessionFolder, _terminal, cancellationToken);
    }

    /// <summary>
    ///     <c>/diff</c> (FR22): every change between the current session's baseline (after a resume, the resumed session's
    ///     original one) and the working tree now, as git's unified diff on stdout; one line when the project is not a git
    ///     work tree, the session has no baseline or nothing changed, and one stderr line when the snapshot or the diff fails.
    ///     Display-only: nothing reaches the transcript, a tool result or the session file (NFR18).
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
                    _terminal.WriteLine(line);
                }

                break;
        }
    }

    /// <summary>
    ///     Resumes a saved session of this project (AD-14): the latest one when <paramref name="id" /> is null
    ///     (excluding the currently open session). Restores its history with reasoning, applies AD-3 stripping
    ///     for the target origin, rebuilds the prefix, reports changed prefix parts and runs the SessionStart hooks. On
    ///     failure an error is written to stderr and the current session is kept.
    /// </summary>
    /// <param name="id">The unique identifier of the session to resume, or null for the latest session.</param>
    /// <param name="profileOverride">An explicit profile name (<c>--profile</c>); otherwise the recorded profile is used.</param>
    /// <param name="modeOverride">
    ///     An explicit mode (<c>--mode</c>); otherwise the latest recorded mode is restored
    ///     (the current mode is kept when none is recorded).
    /// </param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    public async Task<bool> ResumeAsync(string? id, string? profileOverride, AgentMode? modeOverride = null, CancellationToken cancellationToken = default)
    {
        string path;
        if (id == null)
        {
            string? latest;
            try
            {
                latest = SessionStore.FindLatest(_sessionFolder, Session.SessionId);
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
        var committed = false;
        Session.Session session;
        string chosenName;
        IReadOnlyList<string> changed;

        try
        {
            var recordedName = loaded.ProfileName;
            var requestedName = profileOverride ?? recordedName;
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
            var deferred = await BuildDeferredPartsAsync(profile, Tools, _terminal.WriteError, cancellationToken);
            var (snapshot, _, skillCatalog, _, agentCatalog, _, tools, parts, prefix, hashes) = deferred;
            changed = loaded.Prefix.ChangedParts(hashes);

            // AD-3: stripping applies to the in-memory history only; the file keeps the originals.
            var targetOrigin = ProtocolClientSupport.OriginFor(profile);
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
            AgentMode? recordedMode = AgentModes.TryParse(loaded.Mode, out var parsedMode) ? parsedMode : null;
            SwitchSession(store, session, callIds, hashes, bound, ref committed, () =>
            {
                // A parent may have gained children while inactive, including on an earlier adoption by this REPL.
                lock (_childAllocationLock)
                {
                    _childNumbersToRefresh.Add(session.SessionId);
                }

                CurrentProfile = profile;
                CurrentProfileName = chosenName;
                _skillCatalog = skillCatalog;
                _agentCatalog = agentCatalog;
                Tools = tools;
                _prefixParts = parts;
                _currentPrefix = prefix;
                _announcedMode = recordedMode;

                // A handoff not yet sent belongs to the session it started, not to the resumed one.
                _pendingHandoffContext = null;

                // The goal is the resumed session's own: the one it recorded as still active, if any.
                RestoreGoal(loaded.Goal);
                Mode = modeOverride ?? recordedMode ?? Mode;

                // DW-72/DW-89/DW-95: discovery and reference warnings belong to the adopted catalogs and the resumed
                // session's log only (DW-187); skill warnings replay before agent warnings, matching discovery order.
                LogDeferredWarnings(deferred);
            });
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

        _terminal.WriteLine($"Resumed session {DisplayText.Safe(session.SessionId)} ({session.Transcript.Count} messages, profile '{DisplayText.Safe(chosenName)}', mode '{Mode.ToWire()}').");
        ShowRestoredGoal();

        _sessionStartExecuted = false;
        await EnsureSessionStartAsync("resume", cancellationToken);

        return true;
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
    ///     Builds a session's diagnostics log, hook runner, tool invoker and client pipeline without touching any field.
    ///     The invoker reports its calls to the tool activity renderer and stops repeats at the profile's <c>loopLimit</c>;
    ///     children build their own, unobserved invokers.
    /// </summary>
    private BoundSession BindSession(Session.Session session, Profile profile, string profileName, ISet<string> callIds)
    {
        var diagnostics = new DiagnosticsLog(_sessionFolder, session.SessionId);
        var hookRunner = new HookRunner(_settings, _hookExecutor, diagnostics, _askBrake);
        var toolInvoker = new ToolInvoker(_sessionFolder, session.SessionId, _toolSettings, _displayReads, Gate, hookRunner,
            diagnostics: diagnostics);

        toolInvoker.SetLoopLimit(profile.LoopLimit, profileName);
        toolInvoker.CallStarted += _toolActivity.Started;
        toolInvoker.CallCompleted += _toolActivity.Completed;
        var (pipeline, provider) = CreateClient(profile, callIds, toolInvoker, diagnostics, RecordRootProviderCall);

        return new BoundSession(diagnostics, hookRunner, toolInvoker, pipeline, provider);
    }

    /// <summary>
    ///     Switches this REPL to <paramref name="session" /> (a resume or a fresh session, never the startup bind). Up to
    ///     the commit point it only assigns fields: the store, session, call-id set, recorded prefix and the
    ///     <paramref name="bound" /> pipeline, then a fill that starts unreported and an armed warning (FR26). Then
    ///     <paramref name="committed" /> turns true, <paramref name="adopt" /> sets the caller's own fields, the buffered MCP
    ///     diagnostics drain into the new log, and the old store and the provider it replaced are released.
    /// </summary>
    private void SwitchSession(SessionStore store, Session.Session session, ISet<string> callIds, PrefixHashes hashes, BoundSession bound, ref bool committed, Action? adopt = null)
    {
        var previousStore = _store;
        var previousProvider = _provider;
        var previousDiagnostics = _diagnostics;
        _store = store;
        Session = session;
        SessionCallIds = callIds;
        _recordedPrefix = hashes;
        _diagnostics = bound.Diagnostics;
        HookRunner = bound.HookRunner;
        ToolInvoker = bound.ToolInvoker;
        Client = bound.Client;
        _provider = bound.Provider;
        _promptTokens.Reset();
        _contextWarning.Rearm();
        committed = true;
        adopt?.Invoke();

        _mcpDiagnostics.Bind(_diagnostics);
        previousStore.Dispose();
        if (!ReferenceEquals(previousProvider, _provider))
        {
            previousProvider.Dispose();
        }

        // A late write to the old log (a straggling hook or MCP stderr line) still reaches its file.
        if (!ReferenceEquals(previousDiagnostics, _diagnostics))
        {
            previousDiagnostics?.Dispose();
        }
    }

    private PrefixHashes CurrentPrefixHashes()
    {
        return PrefixHashes.Compute(Tools, _prefixParts);
    }

    private AgentTypeCatalog DiscoverAgents(IHookDiagnostics? diagnostics)
    {
        return DiscoverAgents(AgentWarningLog(diagnostics));
    }

    private AgentTypeCatalog DiscoverAgents(Action<string> warning)
    {
        return AgentTypeCatalog.Discover(_projectRoot, _settings, _userHomeOverride, warning, _resolveExecutable);
    }

    // DW-72: discovery cannot see the tool registry or skill catalog, so references are checked once both exist.
    private void WarnUnknownAgentReferences(AgentTypeCatalog agents, IEnumerable<AITool> tools, SkillCatalog skills, IHookDiagnostics? diagnostics)
    {
        agents.WarnUnknownReferences(tools.Select(t => t.Name), skills.Entries.Select(s => s.Name), AgentWarningLog(diagnostics));
    }

    // DW-187: discovery and reference warnings are written to the session log only, never to the terminal.
    private static Action<string> AgentWarningLog(IHookDiagnostics? diagnostics)
    {
        return message => diagnostics?.Write("agent-warning", new { message });
    }

    private static Action<string> SkillWarningLog(IHookDiagnostics? diagnostics)
    {
        return message => diagnostics?.Write("skill-warning", new { message });
    }

    private SkillCatalog DiscoverSkills(Action<string> warning)
    {
        return SkillCatalog.Discover(_projectRoot, _settings, _userHomeOverride, _xdgConfigHomeOverride, warning);
    }

    // The Skill tool's body-size warning only: it is printed and logged. A Skill call can warn while sibling calls
    // run, so the warning takes the tool activity lock (FR21).
    private Action<string> SkillWarningSink(IHookDiagnostics? diagnostics)
    {
        return message =>
        {
            _toolActivity.WriteStatus(message);
            diagnostics?.Write("skill-warning", new { message });
        };
    }

    private static void WriteRepoMapFailure(DiagnosticsLog diagnostics, Exception failure)
    {
        RepoMapHelper.WriteRepoMapFailure(diagnostics, failure);
    }

    /// <summary>
    ///     Builds the <see cref="DeferredParts" /> for <paramref name="profile" /> from <paramref name="tools" /> (whose Agent
    ///     tool is replaced); the single source of truth for the resume and background-load fill-ins. Discovery warnings
    ///     are collected, not printed; a failed map build prints through <paramref name="repoMapWarning" /> only (DW-43).
    /// </summary>
    private async Task<DeferredParts> BuildDeferredPartsAsync(Profile profile, IReadOnlyList<AITool> tools, Action<string> repoMapWarning, CancellationToken cancellationToken)
    {
        var (snapshot, repoMapFailure) = await RepoMapHelper.BuildOrFallbackAsync(_repoMapFactory, _projectRoot, _settings.CodeIntel?.RepoMapTokens ?? 4096, repoMapWarning, cancellationToken);

        var skillWarnings = new List<string>();
        var skillCatalog = DiscoverSkills(skillWarnings.Add);
        var agentWarnings = new List<string>();
        var agentCatalog = DiscoverAgents(agentWarnings.Add);
        var newTools = PromptAssembler.BuildToolsParameter(tools.Select(t => t.Name == "Agent" ? CreateAgentTool(agentCatalog) : t));
        agentCatalog.WarnUnknownReferences(newTools.Select(t => t.Name), skillCatalog.Entries.Select(s => s.Name), agentWarnings.Add);
        var parts = PromptAssembler.BuildPrefixParts(_projectRoot, profile, _userHomeOverride, snapshot, skillCatalog.Text, prompts: _prompts, shellTool: _shellTool);

        var prefix = PromptAssembler.BuildStablePrefix(parts);
        var hashes = PrefixHashes.Compute(newTools, parts);

        return new DeferredParts(snapshot, repoMapFailure, skillCatalog, skillWarnings, agentCatalog, agentWarnings, newTools, parts, prefix, hashes);
    }

    /// <summary>
    ///     Records the adopted parts' warnings in the current session's log: the map failure first, then skill warnings,
    ///     then agent and reference warnings, matching discovery order. Nothing is written to the terminal, for the
    ///     background load and for a resume alike (DW-187).
    /// </summary>
    private void LogDeferredWarnings(DeferredParts parts)
    {
        if (parts.RepoMapFailure is not null)
        {
            WriteRepoMapFailure(_diagnostics, parts.RepoMapFailure);
        }

        var skillWarning = SkillWarningLog(_diagnostics);
        var agentWarning = AgentWarningLog(_diagnostics);
        foreach (var warning in parts.SkillWarnings)
        {
            skillWarning(warning);
        }

        foreach (var warning in parts.AgentWarnings)
        {
            agentWarning(warning);
        }
    }

    private string CanonicalProfileName(string name)
    {
        return ProfileResolver.CanonicalProfileName(_settings, name);
    }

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

    /// <summary>
    ///     What <see cref="CreateAsync" /> prepares before it constructs the REPL: the MCP diagnostics router it connected
    ///     through, the map's failure, whether the REPL owns the connections, and the new session's <c>/diff</c> baseline
    ///     tree (null for a deferred start, outside a git work tree or after a failure).
    /// </summary>
    private sealed record AsyncStartup(
        McpDiagnosticRouter McpDiagnostics,
        Exception? RepoMapFailure,
        bool OwnsMcpConnections,
        string? BaselineTree);

    /// <summary>What <see cref="BindSession" /> builds for one session, before any field holds it.</summary>
    private sealed record BoundSession(
        DiagnosticsLog Diagnostics,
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
    private sealed record PlanHandoff(TurnResult? Result, string? Command);

    internal sealed class McpDiagnosticRouter(BufferedHookDiagnostics buffer) : IHookDiagnostics
    {
        private readonly Lock _lock = new();

        // Servers whose stderr presence is already recorded, per session log. A log is identified by
        // its file path because each bind creates a new DiagnosticsLog instance for the same file.
        // Records buffered before the first bind drain into that log, so the buffer's set carries over.
        private readonly Dictionary<object, HashSet<string>> _stderrServersByLog = [];
        private HashSet<string> _stderrServers = new(StringComparer.Ordinal);
        private IHookDiagnostics? _target;

        public void Write(string kind, object fields)
        {
            lock (_lock)
            {
                if (fields is McpStderrDiagnostic stderr && !_stderrServers.Add(stderr.Server))
                {
                    return;
                }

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
                    if (_target is null)
                    {
                        existing.UnionWith(_stderrServers);
                    }

                    _stderrServers = existing;
                }
                else
                {
                    if (_target is not null)
                    {
                        _stderrServers = new HashSet<string>(StringComparer.Ordinal);
                    }

                    _stderrServersByLog[key] = _stderrServers;
                }

                buffer.DrainTo(target);
                _target = target;
            }
        }
    }

    /// <summary>
    ///     Everything a deferred start leaves as placeholders, built for one profile: the map (empty after a failure, which
    ///     is kept for the log), both catalogs with their discovery and reference warnings, the tools with the Agent tool
    ///     rebuilt for the discovered types, and the prefix with its hashes.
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
        PrefixHashes Hashes);
}
