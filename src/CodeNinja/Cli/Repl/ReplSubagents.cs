using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using CodeNinja.Agents;
using CodeNinja.Hooks;
using CodeNinja.Providers;
using CodeNinja.Search;
using CodeNinja.Session;
using CodeNinja.Skills;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Cli;

public partial class Repl
{
    /// <summary>The most UTF-8 bytes a profile's description takes in the <c>Agent</c> tool's description.</summary>
    private const int _ProfileDescriptionBytes = 200;

    private const string _DefaultSubagentPrompt = "You are a fresh sub-agent working on an independent delegated task. " +
                                                  "You have no parent conversation history. Complete the task using the available tools and return a final answer " +
                                                  "for the parent agent. Respect the supplied mode and write scope. You cannot spawn further sub-agents. " +
                                                  "When a decision blocks the task and neither the task, the code nor your instructions settle it, call " +
                                                  "RequestInput with a self-contained question and continue with its answer instead of guessing. State in your " +
                                                  "final answer the defaults and assumptions you proceeded on.";

    private readonly Lock _childAllocationLock = new();
    private readonly Dictionary<string, long> _childNumbers = new(StringComparer.Ordinal);
    private readonly HashSet<string> _childNumbersToRefresh = new(StringComparer.Ordinal);

    /// <summary>
    ///     The <c>Agent</c> tool, its description ending with the agent types of <paramref name="catalog" /> and the profiles
    ///     a call may name with <c>model</c> (<see cref="ProfileCatalogText" />).
    /// </summary>
    private ToolFunction CreateAgentTool(AgentTypeCatalog catalog)
    {
        return new ToolFunction(
            "Agent",
            "Delegate a task to a sub-agent and return its final answer. Context defaults to fresh (no parent history); fork inherits committed parent history. Delegation depth is one. Optional model is a configured profile name; effort is a nonempty provider-specific reasoning effort; writeScope is an array of project-relative globs. Named types supply defaults and restrictions.\n" + catalog.Text +
            ProfileCatalogText(),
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
    ///     The profiles a sub-agent may name with <c>model</c>, as the route would offer them to a plain fresh call: in
    ///     settings order, of either type, without a denied or unresolvable one, or a harness whose CLI is not on PATH. The
    ///     ChatGPT sign-in is not checked here: the tool is built at every start and resume, and a session that never uses a
    ///     <c>chatgpt</c> profile reads no credential files; a call naming one without a sign-in gets its <c>error:</c>
    ///     result. Each line is the quoted name and the route's option text (<see cref="ProfileOptionText" />), its
    ///     description cut to <see cref="_ProfileDescriptionBytes" /> bytes, then one sentence on what a harness profile
    ///     cannot serve. Empty, so the section is left out, when no profile qualifies.
    /// </summary>
    private string ProfileCatalogText()
    {
        var candidates = SubagentRoutePoint.Candidates(
            _settings,
            new ChildRouteRequest("", null, ""),
            p => !p.IsHarness || _resolveExecutable(p.Provider!) is not null);
        if (candidates.Count == 0)
        {
            return string.Empty;
        }

        return "\nAvailable profiles for model\n" +
               string.Join("\n", candidates.Select(c => $"- {JsonText.Quote(c.Name)}: {ProfileOptionText.Format(c, _ProfileDescriptionBytes)}")) +
               "\nA harness profile (provider claude, agy, codex or opencode) runs in its own CLI, so it cannot serve a fork or a " +
               "writeScope in edit mode, and only a claude one serves a type that sets tools.";
    }

    /// <summary>
    ///     Consults the router as advisory input only: a router fault other than cancellation of this call, a routed model
    ///     naming no configured profile, or one the call may not run on (<see cref="IsEligibleRoutePick" />), is logged to the
    ///     parent diagnostics and treated as no opinion, so the parent fallback applies.
    /// </summary>
    private async Task<ChildRouteOpinion> RouteChildAsync(ChildRouteRequest request, CancellationToken cancellationToken)
    {
        ChildRouteOpinion route;
        try
        {
            route = await _childRouter.RouteAsync(request, cancellationToken);
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            _logger.AgentRouterFault("router-fault", $"{ex.GetType().Name}: {ex.Message}");

            return new ChildRouteOpinion();
        }

        if (route.Model is null)
        {
            return route;
        }

        if (ProfileResolver.Find(_settings, route.Model) is not { } picked)
        {
            _logger.AgentRouteUnknownModel("unknown-model", route.Model);

            return new ChildRouteOpinion();
        }

        if (!IsEligibleRoutePick(picked, request))
        {
            _logger.AgentRouteUnknownModel("ineligible-model", picked.Name);

            return new ChildRouteOpinion();
        }

        return route;
    }

    /// <summary>
    ///     Whether a routed <paramref name="profile" /> is one the call may run on, as <c>subagent.route</c>'s candidates
    ///     are: its provider is not denied, it suits the call (a harness neither forks nor enforces a write scope in edit
    ///     mode, and only a <c>claude</c> one serves a type that sets <c>tools</c>), it resolves and it is usable
    ///     (<see cref="IsUsableChildProfile" />).
    /// </summary>
    private bool IsEligibleRoutePick(Profile profile, ChildRouteRequest request)
    {
        if (RoutingSettings.IsDenied(_settings, profile.Provider) || (profile.IsHarness && request.RulesOutHarness(profile.Provider)))
        {
            return false;
        }

        try
        {
            return IsUsableChildProfile(ProfileResolver.ResolveProfile(_settings, profile));
        }
        catch (UnsetEnvironmentVariableException)
        {
            return false;
        }
    }

    /// <summary>
    ///     Whether a resolved profile can run a child right now: its ChatGPT sign-in, if it needs one, can be tried, and a
    ///     harness profile's CLI is on PATH. It reads credential files and PATH only.
    /// </summary>
    private bool IsUsableChildProfile(Profile profile)
    {
        return profile.IsHarness ? _resolveExecutable(profile.Provider!) is not null : SignInProblem(profile) is null;
    }

    /// <summary>
    ///     The <c>Agent</c> tool: checks the call, hands a type with a <c>runner</c> to its external CLI, and otherwise
    ///     resolves the child's profile: a harness profile runs in its CLI, any other with its write scope as a CodeNinja
    ///     child. A rejected call's result is an <c>error:</c> line, and so is a profile the routing restrictions forbid.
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
        var scopedEdit = ChildMode(call.Type) == AgentMode.Edit && (call.Type?.WriteScope is not null || arguments.ContainsKey("writeScope"));
        ChildProfileResolution resolution;
        try
        {
            resolution = await ResolveChildProfileAsync(call, parent, scopedEdit, cancellationToken);
        }
        catch (Exception ex) when (ex is KeyNotFoundException or UnsetEnvironmentVariableException or ProfileNotPermittedException)
        {
            return "error: " + ex.Message;
        }

        // A harness profile's child runs in its CLI, with the runner checks of an agent type's runner.
        if (resolution.Profile.IsHarness)
        {
            return await RunHarnessChildAsync(resolution, arguments, call, cancellationToken);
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
            CurrentProfile);
    }

    /// <summary>
    ///     The child's profile and effort from the call, its type, the router and the parent. A call- or type-fixed model
    ///     makes the resolver ignore the route, so the router is not asked then. <paramref name="scopedEdit" /> (a write
    ///     scope in edit mode) and a fork keep harness profiles out of the route's candidates, and a type's <c>tools</c> list
    ///     keeps out every one but <c>claude</c> ones.
    /// </summary>
    private async Task<ChildProfileResolution> ResolveChildProfileAsync(ChildCall call, ChildParent parent, bool scopedEdit, CancellationToken cancellationToken)
    {
        var route = (call.Model ?? call.Type?.Model) is null
            ? await RouteChildAsync(
                new ChildRouteRequest(call.Prompt, call.Type?.Name, parent.ProfileName, call.Fork, scopedEdit, call.Type?.Tools is not null),
                cancellationToken)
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
            Gate.PowerShellReadOnlyPrefixes,
            Gate.AdditionalDirectories) { Mode = mode };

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
    ///     makes it a member of the session chat (<c>agent-&lt;n&gt;</c>), and runs its turns between its status lines. The
    ///     child then stays alive, idle, until its session ends, so a mention can wake it; one that could not join is
    ///     released at once.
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
            AgentType: plan.Call.Type?.Name ?? "");

        var childScope = BeginChild(start, cancellationToken);
        var chat = _chat;
        ChildRun? run = null;
        LiveChild? live = null;
        try
        {
            _logger.AgentResolved(profileName, profile.Effort, plan.Resolution.ProfileSource, plan.Resolution.EffortSource);
            run = BuildChildRun(plan, childScope, ChatAgentId(childScope.Child.SessionId), chat.Room);
            var joined = run;
            live = JoinChat(
                chat,
                run.AgentId,
                plan.Call.Description,
                profileName,
                (member, messageId, operatorMentionId, token) => RunChildWakeAsync(joined, member, messageId, operatorMentionId, token),
                () => DisposeChildRun(joined));
            var label = new ChildRunLabel(
                plan.Call.Description,
                plan.Call.Prompt,
                $"started: {DisplayText.Safe(plan.Call.Description)} (profile '{DisplayText.Safe(profileName)}')",
                profileName,
                childScope.SpawnCallId);

            return await RunChildScopeAsync(childScope, label, () => RunChildTurnsAsync(joined, live, cancellationToken), null, cancellationToken);
        }
        finally
        {
            // The first run's log closes in the flow that began it; the child itself lives on as a chat member.
            childScope.CloseLog();
            if (live is null)
            {
                DisposeIfNotCurrent(run?.Client.Provider);
                childScope.Dispose();
            }
            else
            {
                EndAgentRun(chat, live);
            }
        }
    }

    /// <summary>
    ///     The started child's invoker (behind its own gate, counting repeats against its own profile's limit, which it logs
    ///     in the child's scope, reporting its calls to the child's tmux pane, and ending each result with the chat messages
    ///     <paramref name="agent" /> has not read), its tools and its client pipeline, whose calls are counted on its status
    ///     line.
    /// </summary>
    private ChildRun BuildChildRun(ChildPlan plan, ChildScope childScope, string agent, ChatRoom room)
    {
        var child = childScope.Child;
        var profile = plan.Resolution.Profile;
        var invoker = _toolInvokers.Create(_sessionFolder, child.SessionId, _toolSettings, plan.Gate, childScope.Hooks, childScope.Identity);

        invoker.SetLoopLimit(profile.LoopLimit, plan.Resolution.ProfileName);
        invoker.ResultSuffix = () => room.TakeDeliveryBlock(agent);

        // In a jsonl one-shot run, the child's calls and requests are events tagged with its id; its text is not.
        var jsonLines = JsonLines;
        if (jsonLines != null)
        {
            invoker.CallStarted += call => jsonLines.ToolCallStarted(call, child.SessionId);
            invoker.CallCompleted += call => jsonLines.ToolCallCompleted(call, child.SessionId);
        }

        ShowCallsInPane(invoker, childScope);
        var tools = CreateChildTools(plan, childScope, agent, room);
        var client = CreateClient(
            profile,
            SeedCallIds(child.ExchangeUnits),
            invoker,
            jsonLines == null ? null : record => jsonLines.Usage(record, child.SessionId));

        var ficc = (FunctionInvokingChatClient)client.Pipeline;
        ficc.FunctionInvoker = async (call, ct) =>
        {
            CountChildCall(childScope);

            return await invoker.InvokeAsync(call, ct);
        };

        return new ChildRun(plan, childScope, invoker, tools, client, agent, room);
    }

    /// <summary>
    ///     The child's tools: the same schemas and shared MCP handles are retained; only the stateful Skill delegate (over
    ///     the <paramref name="plan" />'s catalog) and the chat tools and <c>RequestInput</c>, bound to <paramref name="agent" />
    ///     (<c>RequestInput</c> also to the child's session and its <c>Agent</c> call), are replaced. The Search tool's ranker
    ///     logs in the scope it runs in, the child's.
    /// </summary>
    private IReadOnlyList<AITool> CreateChildTools(ChildPlan plan, ChildScope childScope, string agent, ChatRoom room)
    {
        var catalog = plan.Parent.Catalog;
        var child = childScope.Child;
        // A child's body-size warning is logged (in its scope), never printed.
        var skillTool = SkillToolFactory.Create(
            _skillActivations.Create(() => catalog, () => _toolSettings.EffectiveMaxResultChars),
            () => child.Transcript,
            Tools.FirstOrDefault(t => t.Name == SkillActivation.Name)?.Description);
        var post = ChatTools.Post(agent, () => room);
        var read = ChatTools.Read(agent, () => room);
        var requestInput = ChildRequestInputTool(agent, child.SessionId, plan.Call.Description, plan.Call.Prompt, plan.Gate, room);

        return PromptAssembler.BuildToolsParameter(Tools.Select(t => t.Name switch
        {
            SkillActivation.Name => skillTool,
            ChatTools.PostName => post,
            ChatTools.ReadName => read,
            RequestInputTool.Name => requestInput,
            _ => t
        }));
    }

    /// <summary>
    ///     The child's first run, its <c>Agent</c> run: its task and its <c>SubagentStop</c> continuations: its answer, or an
    ///     <c>error:</c> result when it failed, was canceled or reached the tool-iteration limit. The task message carries a
    ///     chat block when the chat already held messages as it joined.
    /// </summary>
    private async Task<string> RunChildTurnsAsync(ChildRun run, LiveChild live, CancellationToken cancellationToken)
    {
        var blocks = await ChildContextBlocksAsync(run.Plan, cancellationToken);
        if (live.EarlierMessages > 0)
        {
            blocks.Add(SessionChat.JoinBlock(run.AgentId, run.Room.RosterLine(run.AgentId), live.EarlierMessages));
        }

        // Escape only the model-facing prompt; routing above keeps the original text.
        var result = await RunChildLoopAsync(run, HookModels.EscapeContextTags(run.Plan.Call.Prompt), blocks, cancellationToken);

        return ChildAnswer(run.Scope, result, cancellationToken);
    }

    /// <summary>
    ///     One turn of a CodeNinja child, its first or a wake turn, on the child's own session, client, tools, gate and
    ///     prefix, then its <c>SubagentStop</c> continuations. Each user message ends with the chat messages the child has
    ///     not read.
    /// </summary>
    private async Task<TurnResult> RunChildLoopAsync(ChildRun run, string prompt, List<string> blocks, CancellationToken cancellationToken)
    {
        var plan = run.Plan;
        var loop = new TurnLoop(run.Scope.Child, run.Client.Pipeline, ChildTerminal(run.Scope), run.Tools, run.Invoker, chatBlock: () => run.Room.TakeDeliveryBlock(run.AgentId));
        var prefix = plan.Call.Fork ? plan.Parent.Prefix : PromptAssembler.BuildStablePrefix(plan.Parts);

        var result = await loop.RunTurnAsync(prompt, prefix, cancellationToken, blocks);
        var stopHooks = new StopHookLoop<TurnResult>
        {
            Hooks = run.Scope.Hooks,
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

        return await RunStopHookLoopAsync(result, stopHooks, cancellationToken);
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
        if (plan.Gate.AdditionalDirectories.Count > 0)
        {
            blocks.Add(AdditionalDirectoryContext.BuildBlock(plan.Gate.AdditionalDirectories, plan.Gate.AdditionalDirectories));
        }

        if (plan.WriteScope is not null)
        {
            blocks.Add("<cn-context kind=\"writeScope\">" + JsonSerializer.Serialize(plan.WriteScope, CommonJsonContext.Default.StringArray) + "</cn-context>");
        }

        return blocks;
    }

    /// <summary>
    ///     A child's terminal: silent on the main terminal, and the child's tmux pane, when it has one, shows what it writes;
    ///     in a jsonl run the child's calls that never ran are events too, tagged like its other calls.
    /// </summary>
    private SilentChildTerminal ChildTerminal(ChildScope scope)
    {
        var jsonLines = JsonLines;
        var childId = scope.Child.SessionId;
        var view = scope.Pane?.View;

        return jsonLines == null && view == null
            ? SilentChildTerminal.Instance
            : new SilentChildTerminal(jsonLines == null ? null : call => jsonLines.CallNotExecuted(call, childId), view);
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

    private SessionStore AllocateChild(string parentId, string profileName, PrefixParts parts, string spawnCallId, string? claudeSessionId)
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

                // A chat a handoff carried names earlier agents whose files belong to the old session: never reuse them.
                var chatHighest = _chat?.Room.Chat is { } chat && chat.SessionId == parentId ? chat.HighestAgentNumber : 0;
                _childNumbers[parentId] = highest = Math.Max(highest, Math.Max(diskHighest, chatHighest));
                _childNumbersToRefresh.Remove(parentId);
            }

            var hashes = PrefixHashes.Compute(Tools, parts);
            while (true)
            {
                // Advance under the reservation lock, even if another process owns the candidate.
                _childNumbers[parentId] = highest = checked(highest + 1);
                var id = parentId + "." + highest.ToString(CultureInfo.InvariantCulture);
                var store = SessionStore.Create(_sessionFolder, id, () => new SessionHeader(id, _projectRoot, profileName, hashes, parentId, spawnCallId, claudeSessionId));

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
    ///     Writes one whole <c>Agent &lt;n&gt;:</c> status line (<see cref="ChildLabel" />) to stderr under the tool activity
    ///     lock, so it never mixes with a tool line; a write exception propagates.
    /// </summary>
    private void ChildStatus(string id, string message)
    {
        _toolActivity.WriteStatus($"Agent {ChildLabel(id)}: {message}");
    }

    /// <summary>
    ///     How the terminal and the panes name the child <paramref name="childId" />, <c>&lt;parentId&gt;.&lt;n&gt;</c>: its
    ///     <c>&lt;n&gt;</c>, the text after the first <c>.</c> (a root id, a UUID, has none), made safe to show. The ids of
    ///     one session's children differ only there, and it matches the chat's <c>agent-&lt;n&gt;</c>; the jsonl
    ///     <c>agentId</c>, the file names, the hooks' <c>agent_id</c> and the logs keep the full id.
    /// </summary>
    internal static string ChildLabel(string childId)
    {
        return DisplayText.Safe(childId[(childId.IndexOf('.') + 1)..]);
    }

    /// <summary><c>1 tool call</c>, otherwise <c>N tool calls</c>.</summary>
    private static string ToolCalls(int count)
    {
        return count.ToString(CultureInfo.InvariantCulture) + (count == 1 ? " tool call" : " tool calls");
    }

    private async Task<string> GitContextAsync(CancellationToken cancellationToken)
    {
        const int limit = 16_384;
        string snapshot;
        try
        {
            // Inside the try: a git that is not on PATH leaves the status unavailable, like one that cannot start.
            var start = new ProcessStartInfo(ExecutablePaths.Require(ExecutablePaths.Git))
            {
                WorkingDirectory = _projectRoot,
                ArgumentList = { "--no-optional-locks", "status", "--short", "--branch" }
            };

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
    ///     committed history a fork inherits, its prefix parts and prefix, and its profile with its settings key.
    /// </summary>
    private sealed record ChildParent(
        Session.Session Session,
        SessionStore Store,
        SkillCatalog Catalog,
        IReadOnlyList<ChatMessage> Snapshot,
        PrefixParts Parts,
        ChatMessage Prefix,
        string ProfileName,
        Profile Profile);

    /// <summary>A CodeNinja child about to start: its call and parent, its resolved profile, write scope and gate, and its prefix parts.</summary>
    private sealed record ChildPlan(
        ChildCall Call,
        ChildParent Parent,
        ChildProfileResolution Resolution,
        string[]? WriteScope,
        ModeGate Gate,
        PrefixParts Parts);

    /// <summary>
    ///     A started CodeNinja child: its plan and scope, its invoker and tools, its client pipeline, and its roster id in the
    ///     session chat <see cref="Room" />.
    /// </summary>
    private sealed record ChildRun(
        ChildPlan Plan,
        ChildScope Scope,
        ToolInvoker Invoker,
        IReadOnlyList<AITool> Tools,
        ClientPipeline Client,
        string AgentId,
        ChatRoom Room);

    /// <summary>
    ///     A child's terminal, which writes nothing to the main terminal: the child's text, reasoning, retries and errors go
    ///     to <paramref name="view" /> (its tmux pane) when there is one. It never registers the turn's cancellation, which
    ///     reaches the child through the parent's token.
    /// </summary>
    /// <param name="callNotExecuted">Receives each call the child's loop commits as not executed; null drops it.</param>
    /// <param name="view">The child's tmux pane view; null shows nothing.</param>
    private sealed class SilentChildTerminal(Action<FunctionCallContent>? callNotExecuted = null, ITurnTerminal? view = null) : ITurnTerminal, IDisposable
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
            view?.Write(text);
        }

        public void WriteLine(string? line = null)
        {
            view?.WriteLine(line);
        }

        public void WriteReasoningDelta(string delta)
        {
            view?.WriteReasoningDelta(delta);
        }

        public void CollapseReasoning(TimeSpan duration)
        {
            view?.CollapseReasoning(duration);
        }

        public void WriteRetry(string reason)
        {
            view?.WriteRetry(reason);
        }

        public void WriteError(string error)
        {
            view?.WriteError(error);
        }

        public IDisposable RegisterTurnCancellation(CancellationTokenSource cts)
        {
            return this;
        }
    }
}
