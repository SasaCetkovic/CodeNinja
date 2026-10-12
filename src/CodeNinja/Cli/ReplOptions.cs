using CodeNinja.Agents;
using CodeNinja.CodeIntel;
using CodeNinja.Config;
using CodeNinja.Hooks;
using CodeNinja.Jev;
using CodeNinja.Mcp;
using CodeNinja.Prompts;
using CodeNinja.Providers.ChatGpt;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Cli;

/// <summary>
///     The optional parts of a <see cref="Repl" />, for <see cref="Repl.CreateAsync" />.
///     Every property defaults to what an omitted argument used to mean.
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

    /// <summary>The hook process executor every hook runner the REPL builds uses; the default executor when null.</summary>
    public IHookProcessExecutor? HookExecutor { get; init; }

    /// <summary>A hook runner the root session uses instead of building its own.</summary>
    public HookRunner? HookRunner { get; init; }

    /// <summary>
    ///     Session-aware provider-client factory, called with the profile and the session's call-id set
    ///     (<see cref="Repl.SessionCallIds" />). The REPL owns and disposes the clients it returns, as for
    ///     <see cref="ClientFactory" />. When neither factory is given, <see cref="Repl.CreateDefaultClient" /> is used, which
    ///     also receives the session call-id set.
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

    /// <summary>Optional map-builder seam; invoked once at root startup and once per resume.</summary>
    public Func<string, int, CancellationToken, Task<RepoMapSnapshot>>? RepoMapFactory { get; init; }

    /// <summary>Diagnostics recorded before the REPL exists (settings and hook warnings), drained into the first session log.</summary>
    public BufferedHookDiagnostics? DiagnosticsBuffer { get; init; }

    /// <summary>Optional hermetic user home for instruction and skill discovery.</summary>
    public string? UserHomeOverride { get; init; }

    /// <summary>Optional XDG configuration directory for native user skills.</summary>
    public string? XdgConfigHomeOverride { get; init; }

    /// <summary>Optional child router for subagent profile/effort routing.</summary>
    public IChildRouter? ChildRouter { get; init; }

    /// <summary>
    ///     Optional pre-connected MCP connections (DW-65), which the caller keeps owning; <see cref="Repl.CreateAsync" />
    ///     connects, and the REPL then owns, its own when null.
    /// </summary>
    public McpConnections? McpConnections { get; init; }

    /// <summary>
    ///     Optional Jev client (test seam): when set, every Jev decision point uses it instead of the client built from
    ///     <c>jev.apiKey</c>. <c>jev.enabled</c> still gates it: decisions fall back with <c>disabled</c> unless
    ///     <c>jev.enabled</c> is <c>true</c>.
    /// </summary>
    public IJevClient? JevClient { get; init; }

    /// <summary>
    ///     The prompt library every prefix build resolves the variant through, read fresh each time. Null means
    ///     <see cref="PromptLibrary.BuiltIn" />: the shipped text only, so no prompt folder is read.
    /// </summary>
    public PromptLibrary? Prompts { get; init; }

    /// <summary>
    ///     The one ChatGPT sign-in of this REPL: its default clients sign their requests with it, and resume,
    ///     <c>/profile</c>, child resolution and the sub-agent route candidates check it (<see cref="Repl.SignInProblem(Profile, Func{ChatGptSignIn})" />).
    ///     Null means <see cref="ChatGptSignIn.CreateDefault" />, made when the first profile that needs it is used, with its
    ///     warnings on the terminal's error output.
    /// </summary>
    public ChatGptSignIn? ChatGptSignIn { get; init; }

    /// <summary>
    ///     The budget given to every tool invoker this REPL builds. The session's invoker reads Write/Edit targets within
    ///     it for the live diff; a child's invoker is unobserved, so it makes no display reads. Null means
    ///     <see cref="DisplayReadBudget.Shared" />.
    /// </summary>
    public DisplayReadBudget? DisplayReads { get; init; }

    /// <summary>
    ///     The one-shot run's <c>--output-format jsonl</c> event stream, the same instance the terminal forwards response
    ///     text to; null in text mode and in the REPL.
    /// </summary>
    public JsonLinesOutput? JsonLines { get; init; }

    /// <summary>Finds an external runner's binary by name; <see cref="ExternalRunner.DefaultResolver" /> when null.</summary>
    public Func<string, string?>? ResolveExecutable { get; init; }
}
