using CodeNinja.Agents;
using CodeNinja.CodeIntel;
using CodeNinja.Decisions;
using CodeNinja.Hooks;
using CodeNinja.Mcp;
using CodeNinja.Prompts;
using CodeNinja.Providers.ChatGpt;
using CodeNinja.Session;
using Microsoft.Extensions.AI;

namespace CodeNinja.Cli;

/// <summary>
///     The optional parts of a <see cref="Repl" />, for <see cref="ReplFactory.CreateAsync" />.
///     Every property defaults to what an omitted argument used to mean; a member that stands for one of the process's
///     services (<see cref="ReplFactory" />) uses that service when null.
/// </summary>
public sealed record ReplOptions
{
    /// <summary>The options with every property at its default.</summary>
    public static ReplOptions Default { get; } = new();

    /// <summary>
    ///     Legacy provider-client factory. Its clients do not receive <see cref="Repl.SessionCallIds" />. The REPL owns
    ///     every client it returns and disposes it when replaced or when the REPL is disposed (a client reference-equal to
    ///     the one in use is never disposed early). Cannot be combined with <see cref="SessionClientFactory" />.
    /// </summary>
    public Func<Profile, IChatClient>? ClientFactory { get; init; }

    /// <summary>The session folder; <see cref="SessionPaths.GetSessionFolder" /> of the project root when null.</summary>
    public string? SessionFolder { get; init; }

    /// <summary>The initial profile's name (settings key); found among the settings' profiles when null.</summary>
    public string? ProfileName { get; init; }

    /// <summary>The mode the first prompt's turn runs in.</summary>
    public AgentMode InitialMode { get; init; } = AgentMode.Ask;

    /// <summary>The hook process executor every hook runner the REPL builds uses; the injected executor when null.</summary>
    public IHookProcessExecutor? HookExecutor { get; init; }

    /// <summary>
    ///     Session-aware provider-client factory, called with the profile and the session's call-id set.
    ///     The REPL owns and disposes the clients it returns, as for
    ///     <see cref="ClientFactory" />. When neither factory is given, the injected <see cref="IChatClientFactory" /> is used
    ///     (<see cref="Repl.CreateDefaultClient" /> in production), which also receives the session call-id set.
    /// </summary>
    public Func<Profile, ISet<string>, IChatClient>? SessionClientFactory { get; init; }

    /// <summary>An existing immutable root snapshot to share without discovery or parsing.</summary>
    public RepoMapSnapshot? RepoMap { get; init; }

    /// <summary>For CLI resume placeholders only: ResumeAsync builds the map and catalog for the adopted session.</summary>
    public bool DeferRepoMap { get; init; }

    /// <summary>
    ///     For the interactive new-session start: the map, the catalogs and the <c>/diff</c> baseline are built on a
    ///     background task started right after construction, and adopted before the first turn or anything else that reads
    ///     them, under the REPL's session-lifetime token. None of the map, the catalogs or the baseline is built before the
    ///     REPL exists (MCP connection, tools, provider client and hook runner still are), and the load's warnings are logged,
    ///     never printed.
    /// </summary>
    public bool BackgroundLoad { get; init; }

    /// <summary>
    ///     Optional map-builder seam; invoked once at root startup and once per resume. The injected
    ///     <see cref="IRepoMapSource" /> when null.
    /// </summary>
    public Func<string, int, CancellationToken, Task<RepoMapSnapshot>>? RepoMapFactory { get; init; }

    /// <summary>
    ///     The REPL's root session-log context: the one the session action's log scope already holds, so the diagnostics
    ///     recorded before the REPL exists (settings and hook warnings, the start note) drain into the first session log.
    ///     The REPL makes its own when null.
    /// </summary>
    public SessionLogContext? LogContext { get; init; }

    /// <summary>Optional hermetic user home for instruction and skill discovery.</summary>
    public string? UserHomeOverride { get; init; }

    /// <summary>Optional XDG configuration directory for native user skills.</summary>
    public string? XdgConfigHomeOverride { get; init; }

    /// <summary>
    ///     Optional pre-connected MCP connections, which the caller keeps owning; <see cref="ReplFactory.CreateAsync" />
    ///     connects, and the REPL then owns, its own when null.
    /// </summary>
    public McpConnections? McpConnections { get; init; }

    /// <summary>
    ///     Optional decision engine (test seam): when set, every decision point uses it instead of the engine the settings
    ///     make (<see cref="IDecisionEngineFactory" />). <c>jev.enabled</c> still gates it: decisions fall back with
    ///     <c>disabled</c> unless <c>jev.enabled</c> is <c>true</c>.
    /// </summary>
    public IDecisionEngine? DecisionEngine { get; init; }

    /// <summary>
    ///     The prompt library every prefix build resolves the variant through, read fresh each time. Null means
    ///     <see cref="PromptLibrary.BuiltIn" />: the shipped text only, so no prompt folder is read.
    /// </summary>
    public PromptLibrary? Prompts { get; init; }

    /// <summary>
    ///     The one ChatGPT sign-in of this REPL: its default clients sign their requests with it, and resume,
    ///     <c>/profile</c>, child resolution and the sub-agent route candidates check it (<see cref="Repl.SignInProblem(Profile, Func{ChatGptSignIn})" />).
    ///     Null means one from the injected <see cref="ChatGptSignInFactory" />, made when the first profile that needs it is
    ///     used, with its warnings on the terminal's error output.
    /// </summary>
    public ChatGptSignIn? ChatGptSignIn { get; init; }

    /// <summary>
    ///     The one-shot run's <c>--output-format jsonl</c> event stream, the same instance the terminal forwards response
    ///     text to; null in text mode and in the REPL.
    /// </summary>
    public JsonLinesOutput? JsonLines { get; init; }

    /// <summary>Finds an external runner's binary by name; the injected <see cref="IExecutableResolver" /> when null.</summary>
    public Func<string, string?>? ResolveExecutable { get; init; }

    /// <summary>
    ///     The router open-ended children are routed with (test seam); the <c>subagent.route</c> decision
    ///     (<see cref="DecisionChildRouter" />) when null.
    /// </summary>
    public IChildRouter? ChildRouter { get; init; }

    /// <summary>
    ///     Test seam for the sub-agent tmux panes (<c>tmux.enabled</c>): the runner every tmux command goes through. Null
    ///     means the <c>tmux</c> executable that <see cref="ResolveExecutable" /> finds.
    /// </summary>
    public ITmuxRunner? TmuxRunner { get; init; }

    /// <summary>
    ///     Test seam for the sub-agent tmux panes: what the startup check reads for <c>TMUX</c> (whether CodeNinja runs
    ///     inside tmux) and <c>TMUX_PANE</c> (the main pane, which the first pane splits). Null means: detect both from the
    ///     process environment.
    /// </summary>
    public Func<string, string?>? TmuxEnvironment { get; init; }

    /// <summary>
    ///     Test seam for the Herdr reports (<c>herdr.enabled</c>): the runner every herdr command goes through. Null means
    ///     the <c>herdr</c> executable <c>HERDR_BIN_PATH</c> names.
    /// </summary>
    public IHerdrRunner? HerdrRunner { get; init; }

    /// <summary>
    ///     Test seam for the Herdr reports: what the check reads for the <c>HERDR_*</c> variables (whether CodeNinja runs
    ///     inside Herdr, its pane, the executable). Null means: the process environment.
    /// </summary>
    public Func<string, string?>? HerdrEnvironment { get; init; }

    /// <summary>
    ///     Test seam for interactive claude children (<c>agents.claude.interactive</c>): the clock of their start timeout,
    ///     their polling, the grace after <c>/exit</c> and their idle timers. Null means <see cref="TimeProvider.System" />.
    /// </summary>
    public TimeProvider? ClaudeTime { get; init; }

    /// <summary>
    ///     Test seam for the question panes: how long one minute of <c>agents.questions.timeoutMinutes</c> lasts. Null means
    ///     one minute.
    /// </summary>
    public TimeSpan? QuestionMinute { get; init; }

    /// <summary>
    ///     The name of the worktree the session runs in (<c>--worktree</c>), which the command that resumes it names
    ///     (<c>-w &lt;name&gt;</c>); null outside a worktree.
    /// </summary>
    public string? WorktreeName { get; init; }

    /// <summary>
    ///     Additional working directories added at startup (<c>--add-dir</c>); null or empty for none.
    /// </summary>
    public IReadOnlyList<string>? AdditionalDirectories { get; init; }
}
