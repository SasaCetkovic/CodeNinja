using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodeNinja.Agents;
using CodeNinja.Config;
using CodeNinja.Exceptions;
using CodeNinja.Hooks;
using CodeNinja.Providers;
using CodeNinja.Search;
using CodeNinja.Session;
using CodeNinja.Skills;
using CodeNinja.Tools;
using CodeNinja.Utilities;
using Microsoft.Extensions.AI;

namespace CodeNinja.Cli;

public partial class Repl
{
    private const string _DefaultSubagentPrompt = "You are a fresh sub-agent working on an independent delegated task. " +
                                                  "You have no parent conversation history. Complete the task using the available tools and return a final answer " +
                                                  "for the parent agent. Respect the supplied mode and write scope. You cannot spawn further sub-agents.";

    private readonly Lock _childAllocationLock = new();
    private readonly Dictionary<string, long> _childNumbers = new(StringComparer.Ordinal);
    private readonly HashSet<string> _childNumbersToRefresh = new(StringComparer.Ordinal);

    private ToolFunction CreateAgentTool(AgentTypeCatalog catalog)
    {
        return new ToolFunction(
            "Agent",
            "Delegate a task to a sub-agent and return its final answer. Context defaults to fresh (no parent history); fork inherits committed parent history. Delegation depth is one. Optional model is a configured profile name; effort is a nonempty provider-specific reasoning effort; writeScope is an array of project-relative globs. Named types supply defaults and restrictions.\n" + catalog.Text,
            """
            {"type":"object","properties":{
              "description":{"type":"string","minLength":1},
              "prompt":{"type":"string","minLength":1},
              "subagent_type":{"type":"string"},
              "context":{"type":"string","enum":["fresh","fork"],"description":"Omit or use fresh for independent history (a named type may set another default); fork inherits committed parent history."},
              "model":{"type":"string"},
              "effort":{"type":"string","minLength":1},
              "writeScope":{"type":"array","items":{"type":"string","minLength":1}}
            },"required":["description","prompt"],"additionalProperties":false}
            """,
            ToolAccess.Read,
            RunChildAsync,
            managesOwnTimeout: true);
    }

    /// <summary>
    ///     Consults the router as advisory input only: a router fault other than cancellation of this call, or a routed
    ///     model naming no configured profile, is logged to the parent diagnostics and treated as no opinion.
    /// </summary>
    private async Task<ChildRouteOpinion> RouteChildAsync(ChildRouteRequest request, DiagnosticsLog? diagnostics, CancellationToken cancellationToken)
    {
        ChildRouteOpinion route;
        try
        {
            route = await _childRouter.RouteAsync(request, cancellationToken);
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            diagnostics?.Write("agent-route", new JsonObject { ["outcome"] = "router-fault", ["error"] = $"{ex.GetType().Name}: {ex.Message}" });

            return new ChildRouteOpinion();
        }

        if (route.Model is not null && _settings.Profiles?.Keys.Any(k =>
                string.Equals(k, route.Model, StringComparison.OrdinalIgnoreCase)) != true)
        {
            diagnostics?.Write("agent-route", new JsonObject { ["outcome"] = "unknown-model", ["model"] = route.Model });

            return new ChildRouteOpinion();
        }

        return route;
    }

    /// <summary>
    ///     The <c>Agent</c> tool: checks the call, hands a type with a <c>runner</c> to its external CLI, and otherwise
    ///     resolves the child's profile and write scope and runs a CodeNinja child. A rejected call's result is an
    ///     <c>error:</c> line.
    /// </summary>
    private async Task<string> RunChildAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        if (!TryReadChildCall(arguments, out var call, out var error))
        {
            return error;
        }

        // agents.runners "*" also sends a call without a type to a CLI, as an unnamed type with no defaults.
        var runnerType = call.Type ?? (_agentCatalog.DefaultRunner is { } defaultRunner
            ? new AgentTypeDefinition("", "", "", Runner: defaultRunner)
            : null);

        if (runnerType?.Runner is not null)
        {
            return await RunExternalChildAsync(runnerType, arguments, call, cancellationToken);
        }

        // Capture only committed history, before yielding. The entire active spawn unit is absent,
        // so sibling forks receive the same history even while their calls run concurrently.
        var parent = CaptureChildParent(call);
        ChildProfileResolution resolution;
        try
        {
            resolution = await ResolveChildProfileAsync(call, parent, cancellationToken);
        }
        catch (Exception ex) when (ex is KeyNotFoundException or UnsetEnvironmentVariableException)
        {
            return "error: " + ex.Message;
        }

        // A profile without its ChatGPT sign-in is refused like one whose ${VAR} is unset: no child starts.
        if (SignInProblem(resolution.Profile) is { } signInProblem)
        {
            return "error: " + signInProblem.Message;
        }

        if (ReadWriteScope(arguments, call.Type, out var scope) is { } scopeError)
        {
            return scopeError;
        }

        cancellationToken.ThrowIfCancellationRequested();

        return await RunCodeNinjaChildAsync(PlanChild(call, parent, resolution, scope), cancellationToken);
    }

    /// <summary>
    ///     Reads and checks an <c>Agent</c> call's arguments: its named type, context, description, prompt, model and
    ///     effort. False with <paramref name="error" />, the call's result, for the first that is invalid.
    /// </summary>
    private bool TryReadChildCall(AIFunctionArguments arguments, [NotNullWhen(true)] out ChildCall? call, [NotNullWhen(false)] out string? error)
    {
        call = null;
        var typeName = ToolArgs.GetString(arguments, "subagent_type");
        var type = string.IsNullOrEmpty(typeName) ? null : _agentCatalog.Find(typeName);

        if (!string.IsNullOrEmpty(typeName) && type is null)
        {
            error = $"error: unknown Agent subagent_type '{typeName}'; available types: {string.Join(", ", _agentCatalog.Entries.Select(e => e.Name))}";

            return false;
        }

        var context = ToolArgs.GetString(arguments, "context") ?? type?.Context;

        if (context is not null && context is not ("fresh" or "fork"))
        {
            error = $"error: Agent context '{context}' is unsupported; supported contexts are fresh and fork";

            return false;
        }

        var description = ToolArgs.GetString(arguments, "description");
        var prompt = ToolArgs.GetString(arguments, "prompt");

        if (string.IsNullOrWhiteSpace(description) || string.IsNullOrWhiteSpace(prompt))
        {
            error = "error: Agent description and prompt must be nonempty";

            return false;
        }

        if (!TryReadEffort(arguments, out var effort))
        {
            error = "error: Agent effort must be a nonempty string";

            return false;
        }

        call = new ChildCall(type, context, description, prompt, ToolArgs.GetString(arguments, "model"), effort);
        error = null;

        return true;
    }

    /// <summary>The call's <c>effort</c>: null when it is absent; false when it is not a nonempty string.</summary>
    private static bool TryReadEffort(AIFunctionArguments arguments, out string? effort)
    {
        effort = null;
        if (!arguments.TryGetValue("effort", out var effortValue))
        {
            return true;
        }

        JsonElement effortElement;
        try
        {
            effortElement = JsonFreeForm.ToElement(effortValue);
        }
        catch (NotSupportedException)
        {
            return false;
        }

        if (effortElement.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(effortElement.GetString()))
        {
            return false;
        }

        effort = effortElement.GetString();

        return true;
    }

    /// <summary>
    ///     The child's write scope: the call's <c>writeScope</c>, else its type's. Null when it is usable, else the call's
    ///     <c>error:</c> result: the call's value is not an array of strings (an item that is not a string, or of a type
    ///     that cannot be read as JSON), or it holds a blank glob.
    /// </summary>
    internal static string? ReadWriteScope(AIFunctionArguments arguments, AgentTypeDefinition? type, out string[]? scope)
    {
        scope = type?.WriteScope?.ToArray();
        if (!arguments.TryGetValue("writeScope", out var value))
        {
            return null;
        }

        try
        {
            scope = JsonFreeForm.ToElement(value).EnumerateArray().Select(v => v.GetString()!).ToArray();
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException)
        {
            // An item of a type with no JSON form, a value that is not an array, or an item that is not a string.
            return "error: Agent writeScope must be an array of strings";
        }

        return scope.Any(string.IsNullOrWhiteSpace) ? "error: Agent writeScope globs must be nonempty" : null;
    }

    /// <summary>The parent's state a CodeNinja child starts from, captured before the call first yields.</summary>
    private ChildParent CaptureChildParent(ChildCall call)
    {
        var parent = Session;

        return new ChildParent(
            parent,
            _store,
            call.Fork ? _skillCatalog : _skillCatalog.Filter(call.Type?.Skills),
            call.Fork ? parent.ForkSnapshot() : [],
            _prefixParts,
            _currentPrefix,
            CurrentProfileName,
            CurrentProfile,
            _diagnostics);
    }

    /// <summary>
    ///     The child's profile and effort from the call, its type, the router and the parent. A call- or type-fixed model
    ///     makes the resolver ignore both route fields, so the router is not asked then.
    /// </summary>
    private async Task<ChildProfileResolution> ResolveChildProfileAsync(ChildCall call, ChildParent parent, CancellationToken cancellationToken)
    {
        var route = (call.Model ?? call.Type?.Model) is null
            ? await RouteChildAsync(new ChildRouteRequest(call.Prompt, call.Type?.Name, parent.ProfileName), parent.Diagnostics, cancellationToken)
            : new ChildRouteOpinion();

        return ChildProfileResolver.Resolve(_settings, parent.ProfileName, parent.Profile, call.Model, call.Effort, call.Type, route);
    }

    /// <summary>
    ///     The child's mode, gate and prefix parts. The default child's mode is edit; taking the minimum with the parent's
    ///     preserves every parent restriction. A fork keeps the parent's prefix parts.
    /// </summary>
    private ChildPlan PlanChild(ChildCall call, ChildParent parent, ChildProfileResolution resolution, string[]? scope)
    {
        var mode = ChildMode(call.Type);
        var gate = new ModeGate(
            _projectRoot,
            Gate.ReadOnlyPrefixes,
            scope,
            delegationDepth: 1,
            Gate.WriteScopes,
            call.Type?.Tools,
            Gate.PowerShellReadOnlyPrefixes) { Mode = mode };

        var parts = call.Fork
            ? parent.Parts
            : parent.Parts with
            {
                // Read fresh, like every prefix build; an unknown or unreadable prompt becomes this call's error: result.
                Variant = PromptAssembler.ResolveVariant(resolution.Profile, _prompts, _shellTool),
                TypePrompt = call.Type?.Body ?? _DefaultSubagentPrompt,
                Catalog = parent.Catalog.Text
            };

        return new ChildPlan(call, parent, resolution, scope, gate, parts);
    }

    /// <summary>A child's mode: its type's (edit by default), capped by the parent's current one.</summary>
    private AgentMode ChildMode(AgentTypeDefinition? type)
    {
        var typeMode = AgentModes.TryParse(type?.Mode, out var parsedMode) ? parsedMode : AgentMode.Edit;

        return (AgentMode)Math.Min((int)Gate.Mode, (int)typeMode);
    }

    /// <summary>
    ///     Starts the planned CodeNinja child (its file, events, log and hook runner), builds its invoker, tools and client,
    ///     and runs its turns between its status lines.
    /// </summary>
    private async Task<string> RunCodeNinjaChildAsync(ChildPlan plan, CancellationToken cancellationToken)
    {
        var parent = plan.Parent;
        var profile = plan.Resolution.Profile;
        var profileName = plan.Resolution.ProfileName;
        var start = new ChildStart(
            Parent: parent.Session,
            ParentStore: parent.Store,
            ProfileOrRunner: profileName,
            Profile: profile,
            Parts: plan.Parts,
            RepoMap: parent.Session.RepoMap,
            History: ForkExchangeUnits(ReasoningStripper.Strip(parent.Snapshot, ProtocolClientSupport.OriginFor(profile))),
            Mode: plan.Gate.Mode,
            AgentType: plan.Call.Type?.Name ?? "",
            DiagnosticsKind: "agent-resolution",
            DiagnosticsFields: new JsonObject
            {
                ["profile"] = profileName,
                ["effort"] = profile.ReasoningEffort,
                ["profileSource"] = plan.Resolution.ProfileSource,
                ["effortSource"] = plan.Resolution.EffortSource
            });

        using var childScope = BeginChild(start, cancellationToken);
        var run = BuildChildRun(plan, childScope);

        return await RunChildScopeAsync(
            childScope,
            plan.Call.Description,
            $"profile '{DisplayText.Safe(profileName)}'",
            profileName,
            () => RunChildTurnsAsync(run, cancellationToken),
            () => DisposeIfNotCurrent(run.Client.Provider),
            cancellationToken);
    }

    /// <summary>
    ///     The started child's invoker (behind its own gate, counting repeats against its own profile's limit and logging
    ///     them to its own log), its tools and its client pipeline.
    /// </summary>
    private ChildRun BuildChildRun(ChildPlan plan, ChildScope childScope)
    {
        var child = childScope.Child;
        var diagnostics = childScope.Diagnostics;
        var profile = plan.Resolution.Profile;
        var invoker = new ToolInvoker(
            _sessionFolder,
            child.SessionId,
            _toolSettings,
            _displayReads,
            plan.Gate,
            childScope.Hooks,
            agentIdentity: childScope.Identity,
            diagnostics: diagnostics);

        invoker.SetLoopLimit(profile.LoopLimit, plan.Resolution.ProfileName);

        // In a jsonl one-shot run, the child's calls and requests are events tagged with its id; its text is not.
        var jsonLines = JsonLines;
        if (jsonLines != null)
        {
            invoker.CallStarted += call => jsonLines.ToolCallStarted(call, child.SessionId);
            invoker.CallCompleted += call => jsonLines.ToolCallCompleted(call, child.SessionId);
        }

        var tools = CreateChildTools(plan.Parent.Catalog, childScope);
        var client = CreateClient(
            profile,
            SeedCallIds(child.ExchangeUnits),
            invoker,
            diagnostics,
            jsonLines == null ? null : record => jsonLines.Usage(record, child.SessionId));

        return new ChildRun(plan, childScope, invoker, tools, client);
    }

    /// <summary>
    ///     The child's tools: the same schemas and shared MCP handles are retained; only the stateful Skill delegate (over
    ///     <paramref name="catalog" />) and the Search tool (whose ranker logs to the child) are replaced.
    /// </summary>
    private IReadOnlyList<AITool> CreateChildTools(SkillCatalog catalog, ChildScope childScope)
    {
        var child = childScope.Child;
        var diagnostics = childScope.Diagnostics;
        var skillTool = SkillToolFactory.Create(
            () => catalog,
            () => _toolSettings.EffectiveMaxResultChars,
            message => diagnostics.Write("skill-warning", new JsonObject { ["message"] = message }),
            () => child.Transcript,
            Tools.FirstOrDefault(t => t.Name == SkillActivation.Name)?.Description);

        var searchTool = BuiltInTools.CreateSearch(_projectRoot, _settings, new JevSearchRanker(childScope.Jev, _projectRoot), _symbolIndex);

        return PromptAssembler.BuildToolsParameter(Tools.Select(t => t.Name switch
        {
            SkillActivation.Name => skillTool,
            SearchTool.Name => searchTool,
            _ => t
        }));
    }

    /// <summary>
    ///     The child's turn and its <c>SubagentStop</c> continuations: its answer, or an <c>error:</c> result when it failed,
    ///     was canceled or reached the tool-iteration limit.
    /// </summary>
    private async Task<string> RunChildTurnsAsync(ChildRun run, CancellationToken cancellationToken)
    {
        var plan = run.Plan;
        var ficc = (FunctionInvokingChatClient)run.Client.Pipeline;
        ficc.FunctionInvoker = async (call, ct) =>
        {
            CountChildCall(run.Scope);

            return await run.Invoker.InvokeAsync(call, ct);
        };

        var blocks = await ChildContextBlocksAsync(plan, cancellationToken);
        var loop = new TurnLoop(run.Scope.Child, run.Client.Pipeline, ChildTerminal(run.Scope.Child.SessionId), run.Tools, run.Invoker);
        var prefix = plan.Call.Fork ? plan.Parent.Prefix : PromptAssembler.BuildStablePrefix(plan.Parts);

        // Escape only the model-facing prompt; routing above keeps the original text.
        var result = await loop.RunTurnAsync(HookModels.EscapeContextTags(plan.Call.Prompt), prefix, cancellationToken, blocks);
        var stopHooks = new StopHookLoop<TurnResult>
        {
            Hooks = run.Scope.Hooks,
            Diagnostics = run.Scope.Diagnostics,
            HookEvent = "SubagentStop",
            Context = stopHookActive => SubagentStopContext(run.Scope, stopHookActive),
            Settled = current => current.IsCanceled || !current.IsSuccess || cancellationToken.IsCancellationRequested ||
                                 ReachedIterationLimit(current),
            ContinueAsync = async (_, stopResult) =>
            {
                // Rebuild effective mode and intersected scopes on every continuation; the prefix stays frozen.
                var continuationBlocks = new List<string> { ForkModeContext(plan.Gate) };
                if (!string.IsNullOrWhiteSpace(stopResult.AdditionalContext))
                {
                    continuationBlocks.Add(HookModels.FormatHookContextBlock(stopResult.AdditionalContext));
                }

                var continuationPrompt = StopContinuationPrompt(stopResult, "SubagentStop hook continuation");

                return await loop.RunTurnAsync(continuationPrompt, prefix, cancellationToken, continuationBlocks);
            }
        };

        result = await RunStopHookLoopAsync(result, stopHooks, cancellationToken);

        return ChildAnswer(run.Scope, result, cancellationToken);
    }

    /// <summary>
    ///     The child's first context blocks: a fork's mode block with its effective scopes; a fresh child's mode block, the
    ///     git status and its own write scope.
    /// </summary>
    private async Task<List<string>> ChildContextBlocksAsync(ChildPlan plan, CancellationToken cancellationToken)
    {
        var blocks = new List<string> { plan.Call.Fork ? ForkModeContext(plan.Gate) : plan.Gate.Mode.ContextBlock(_shellTool) };
        if (plan.Call.Fork)
        {
            return blocks;
        }

        blocks.Add(await GitContextAsync(cancellationToken));
        if (plan.WriteScope is not null)
        {
            blocks.Add("<cn-context kind=\"writeScope\">" + JsonSerializer.Serialize(plan.WriteScope, CommonJsonContext.Default.StringArray) + "</cn-context>");
        }

        return blocks;
    }

    /// <summary>A child's silent terminal; in a jsonl run the child's calls that never ran are events too, tagged like its other calls.</summary>
    private SilentChildTerminal ChildTerminal(string childId)
    {
        var jsonLines = JsonLines;

        return jsonLines == null
            ? SilentChildTerminal.Instance
            : new SilentChildTerminal(call => jsonLines.CallNotExecuted(call, childId));
    }

    /// <summary>
    ///     The parent's tool result for the child's last turn, recording how the child ended in
    ///     <see cref="ChildScope.Outcome" />: its answer, or an <c>error:</c> line when it was canceled, failed or reached
    ///     the tool-iteration limit.
    /// </summary>
    private static string ChildAnswer(ChildScope scope, TurnResult result, CancellationToken cancellationToken)
    {
        if (result.IsCanceled)
        {
            scope.Outcome = "canceled";

            return "error: canceled";
        }

        if (!result.IsSuccess)
        {
            return "error: child failed: " + DisplayText.OneLine(result.Error?.Message ?? "unknown failure");
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (ReachedIterationLimit(result))
        {
            return "error: child reached the tool iteration limit without a final answer";
        }

        cancellationToken.ThrowIfCancellationRequested();
        scope.Outcome = "completed";

        return result.AssistantMessage?.Text ?? string.Empty;
    }

    /// <summary>Whether a child's last answer still calls tools: the tool-iteration limit cut it off.</summary>
    private static bool ReachedIterationLimit(TurnResult result)
    {
        return result.AssistantMessage?.Contents.OfType<FunctionCallContent>().Any() == true;
    }

    private static IEnumerable<ExchangeUnit> ForkExchangeUnits(IReadOnlyList<ChatMessage> snapshot)
    {
        for (var i = 0; i < snapshot.Count; i++)
        {
            var message = snapshot[i];
            if (message.Role == ChatRole.User)
            {
                yield return new UserExchangeUnit(message);
            }
            else if (message.Role == ChatRole.Assistant)
            {
                var results = new List<ChatMessage>();
                while (i + 1 < snapshot.Count && snapshot[i + 1].Role == ChatRole.Tool)
                {
                    results.Add(snapshot[++i]);
                }

                yield return new AssistantExchangeUnit(message, results);
            }
            else
            {
                throw new InvalidOperationException($"Unexpected committed fork message role '{message.Role}'.");
            }
        }
    }

    private string ForkModeContext(ModeGate gate)
    {
        var scopes = gate.WriteScopes.ToList();
        if (gate.Mode == AgentMode.Ask)
        {
            scopes.Add(Array.Empty<string>());
        }
        else if (gate.Mode == AgentMode.Plan)
        {
            scopes.Add(ModeGate.PlanScope);
        }

        const string closingTag = "</cn-context>";

        return gate.Mode.ContextBlock(_shellTool)[..^closingTag.Length] +
               " Effective writeScope: writes must satisfy every scope array (intersection): " +
               JsonSerializer.Serialize(scopes, CommonJsonContext.Default.ListIReadOnlyListString) + ". The mode gate remains authoritative." + closingTag;
    }

    private SessionStore AllocateChild(string parentId, string profileName, PrefixParts parts, string spawnCallId)
    {
        lock (_childAllocationLock)
        {
            Directory.CreateDirectory(_sessionFolder);
            if (!_childNumbers.TryGetValue(parentId, out var highest) || _childNumbersToRefresh.Contains(parentId))
            {
                var diskHighest = Directory.EnumerateFiles(_sessionFolder, parentId + ".*.jsonl")
                    .Select(Path.GetFileNameWithoutExtension)
                    .Select(name => long.TryParse(name![(parentId.Length + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                        ? number
                        : 0).DefaultIfEmpty().Max();

                _childNumbers[parentId] = highest = Math.Max(highest, diskHighest);
                _childNumbersToRefresh.Remove(parentId);
            }

            var hashes = PrefixHashes.Compute(Tools, parts);
            while (true)
            {
                // Advance under the reservation lock, even if another process owns the candidate.
                _childNumbers[parentId] = highest = checked(highest + 1);
                var id = parentId + "." + highest.ToString(CultureInfo.InvariantCulture);
                var store = SessionStore.Create(_sessionFolder, id, () => new SessionHeader(id, _projectRoot, profileName, hashes, parentId, spawnCallId));

                try
                {
                    store.Initialize();

                    return store;
                }
                catch (SessionInUseException)
                {
                    store.Dispose();

                    // Another process reserved this suffix; CreateNew keeps its bytes intact.
                }
                catch
                {
                    store.Dispose();

                    throw;
                }
            }
        }
    }

    /// <summary>
    ///     Writes one whole <c>Agent &lt;id&gt;:</c> status line to stderr under the tool activity lock, so it never mixes
    ///     with a tool line; a write exception propagates. With <paramref name="countLine" /> (a finish line), the line
    ///     replaces that child's count line when it is still the last line on a terminal that can rewrite it.
    /// </summary>
    private void ChildStatus(string id, string message, object? countLine = null)
    {
        _toolActivity.WriteStatus($"Agent {DisplayText.Safe(id)}: {message}", countLine);
    }

    /// <summary>
    ///     Writes a child's running tool-call count as one <c>Agent &lt;id&gt;:</c> line that the next count rewrites in
    ///     place while it is the last line; nothing where stderr cannot be rewritten. A write exception propagates.
    /// </summary>
    private void ChildProgress(string id, object countLine, string message)
    {
        _toolActivity.WriteProgress(countLine, $"Agent {DisplayText.Safe(id)}: {message}");
    }

    /// <summary><c>1 tool call</c>, otherwise <c>N tool calls</c>.</summary>
    private static string ToolCalls(int count)
    {
        return count.ToString(CultureInfo.InvariantCulture) + (count == 1 ? " tool call" : " tool calls");
    }

    private async Task<string> GitContextAsync(CancellationToken cancellationToken)
    {
        const int limit = 16_384;
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = _projectRoot,
            ArgumentList = { "--no-optional-locks", "status", "--short", "--branch" }
        };

        string snapshot;
        try
        {
            var run = await ProcessRunner.RunAsync(start, new ProcessRunOptions(TimeSpan.FromSeconds(5), limit), cancellationToken);
            snapshot = GitStatusText(run);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            snapshot = "Git status unavailable: " + DisplayText.OneLine(ex.Message);
        }

        return "<cn-context kind=\"git\">\n" + HookModels.EscapeContextTags(snapshot.TrimEnd()) + "\n</cn-context>";
    }

    /// <summary>The git status a finished <paramref name="run" /> printed, marked when cut at the cap, or why there is none.</summary>
    private static string GitStatusText(ProcessRunResult run)
    {
        const string truncated = "\n[git status truncated]";

        return run switch
        {
            { TimedOut: true } => "Git status unavailable: timed out",
            { ExitCode: 0 } => run.StandardOutput + (run.StdoutCapped ? truncated : string.Empty),
            _ => "Git status unavailable: " + DisplayText.OneLine(run.StandardError + (run.StderrCapped ? truncated : string.Empty))
        };
    }

    /// <summary>
    ///     An <c>Agent</c> call's arguments once read and checked: the named type, the context (<c>fresh</c>, <c>fork</c> or
    ///     the default), the description and prompt, and the model and effort the call fixes.
    /// </summary>
    private sealed record ChildCall(
        AgentTypeDefinition? Type,
        string? Context,
        string Description,
        string Prompt,
        string? Model,
        string? Effort)
    {
        /// <summary>Whether the child inherits the parent's committed history.</summary>
        public bool Fork => Context == "fork";
    }

    /// <summary>
    ///     The parent's state a CodeNinja child starts from: its session and store, the skill catalog the child sees, the
    ///     committed history a fork inherits, its prefix parts and prefix, its profile with its settings key, and its log.
    /// </summary>
    private sealed record ChildParent(
        Session.Session Session,
        SessionStore Store,
        SkillCatalog Catalog,
        IReadOnlyList<ChatMessage> Snapshot,
        PrefixParts Parts,
        ChatMessage Prefix,
        string ProfileName,
        Profile Profile,
        DiagnosticsLog Diagnostics);

    /// <summary>A CodeNinja child about to start: its call and parent, its resolved profile, write scope and gate, and its prefix parts.</summary>
    private sealed record ChildPlan(
        ChildCall Call,
        ChildParent Parent,
        ChildProfileResolution Resolution,
        string[]? WriteScope,
        ModeGate Gate,
        PrefixParts Parts);

    /// <summary>A started CodeNinja child: its plan and scope, its invoker and tools, and its client pipeline.</summary>
    private sealed record ChildRun(
        ChildPlan Plan,
        ChildScope Scope,
        ToolInvoker Invoker,
        IReadOnlyList<AITool> Tools,
        ClientPipeline Client);

    /// <param name="callNotExecuted">Receives each call the child's loop commits as not executed; null drops it.</param>
    private sealed class SilentChildTerminal(Action<FunctionCallContent>? callNotExecuted = null) : ITurnTerminal, IDisposable
    {
        internal static readonly SilentChildTerminal Instance = new();

        public void Dispose()
        {
        }

        public void CallNotExecuted(FunctionCallContent call)
        {
            callNotExecuted?.Invoke(call);
        }

        public void Write(string text)
        {
        }

        public void WriteLine(string? line = null)
        {
        }

        public void WriteReasoningDelta(string delta)
        {
        }

        public void CollapseReasoning(TimeSpan duration)
        {
        }

        public void WriteRetry(string reason)
        {
        }

        public void WriteError(string error)
        {
        }

        public IDisposable RegisterTurnCancellation(CancellationTokenSource cts)
        {
            return this;
        }
    }
}
