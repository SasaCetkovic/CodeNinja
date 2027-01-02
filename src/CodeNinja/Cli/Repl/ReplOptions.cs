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

public sealed record ReplOptions
{
    public static ReplOptions Default { get; } = new();

    /// <summary>
    ///     Use only one client factory. This legacy factory cannot receive the session's call IDs.
    ///     The REPL owns clients from either factory and disposes them on replacement or shutdown.
    /// </summary>
    public Func<Profile, IChatClient>? ClientFactory { get; init; }

    public string? SessionFolder { get; init; }

    public string? ProfileName { get; init; }

    internal string? SystemPromptOverride { get; init; }

    public AgentMode InitialMode { get; init; } = AgentMode.Ask;

    public IHookProcessExecutor? HookExecutor { get; init; }

    public Func<Profile, ISet<string>, IChatClient>? SessionClientFactory { get; init; }

    public RepoMapSnapshot? RepoMap { get; init; }

    /// <summary>For CLI resume placeholders only: ResumeAsync builds the map and catalog for the adopted session.</summary>
    public bool DeferRepoMap { get; init; }

    // Interactive startup can show the prompt early, but the first turn must wait for the load.
    public bool BackgroundLoad { get; init; }

    public Func<string, int, CancellationToken, Task<RepoMapSnapshot>>? RepoMapFactory { get; init; }

    // Reuse the caller's context so diagnostics recorded before REPL creation reach the first session log.
    public SessionLogContext? LogContext { get; init; }

    public string? UserHomeOverride { get; init; }

    public string? XdgConfigHomeOverride { get; init; }

    // The caller retains ownership of supplied connections.
    public McpConnections? McpConnections { get; init; }

    // An injected engine still requires jev.enabled.
    public IDecisionEngine? DecisionEngine { get; init; }

    public PromptLibrary? Prompts { get; init; }

    public ChatGptSignIn? ChatGptSignIn { get; init; }

    // Events and terminal response text must share the same JSONL stream.
    public JsonLinesOutput? JsonLines { get; init; }

    public Func<string, string?>? ResolveExecutable { get; init; }

    public IChildRouter? ChildRouter { get; init; }

    public ITmuxRunner? TmuxRunner { get; init; }

    public Func<string, string?>? TmuxEnvironment { get; init; }

    public IHerdrRunner? HerdrRunner { get; init; }

    internal ITmuxRunner? HerdrPaneRunner { get; init; }

    public Func<string, string?>? HerdrEnvironment { get; init; }

    public TimeProvider? InteractiveTime { get; init; }

    // Tests can exercise agents.questions.timeoutMinutes without waiting full minutes.
    public TimeSpan? QuestionMinute { get; init; }
    internal TimeProvider QuestionTime { get; init; } = TimeProvider.System;

    public string? WorktreeName { get; init; }

    public IReadOnlyList<string>? AdditionalDirectories { get; init; }

    internal Func<string, bool> AdditionalDirectoryTrusted { get; init; } = ProjectTrust.IsGrantedIdentity;
}
