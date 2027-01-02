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

    private ToolFunction CreateAgentTool(AgentTypeCatalog catalog)
    {
        return new ToolFunction(
            "Agent",
            "Delegate a task to a sub-agent and return its final answer. Context defaults to fresh (no parent history); fork inherits committed parent history. Delegation depth is one. Optional model is a configured profile name; effort is one level from that profile's | separated options; writeScope is an array of project-relative globs. Named types supply defaults and restrictions.\n" +
            (_terminal is OneShotTerminal or AcpTerminal ? "" : "When the user steers during parallel Agent calls, still-running agents may return receipts. Their final results follow automatically; do not relaunch or poll. End the interim response to wait.\n") +
            (_harness.ToolNames is null ? catalog.Text : catalog.Describe(allowExternal: false)) +
            ProfileCatalogText(),
            """
            {"type":"object","properties":{
              "description":{"type":"string","minLength":1},
              "prompt":{"type":"string","minLength":1},
              "subagent_type":{"type":"string"},
              "context":{"type":"string","enum":["fresh","fork"],"description":"Omit or use fresh for independent history (a named type may set another default); fork inherits committed parent history."},
              "model":{"type":"string"},
              "effort":{"type":"string","minLength":1},
              "review_of":{"type":"string","description":"Existing agent ID (e.g. agent-1 or @agent-1) whose work this new agent reviews. Records the relationship only."},
              "replaces":{"type":"string","description":"Existing agent ID (e.g. agent-1 or @agent-1) whose task this new agent takes over. Does not stop or resume that agent."},
              "writeScope":{"type":"array","items":{"type":"string","minLength":1}}
            },"required":["description","prompt"],"additionalProperties":false}
            """,
            ToolAccess.Read,
            RunChildAsync,
            managesOwnTimeout: true);
    }

    // The catalog is built on every start and resume. Defer sign-in checks so sessions that never
    // use a ChatGPT profile don't read credential files.
    private string ProfileCatalogText()
    {
        var candidates = SubagentRoutePoint.Candidates(
            _settings,
            new ChildRouteRequest("", null, ""),
            p => !p.IsHarness || _harness.ToolNames is null && _resolveExecutable(p.Provider!) is not null);
        if (candidates.Count == 0)
        {
            return string.Empty;
        }

        var profiles = "\nAvailable profiles for model\n" +
                       string.Join("\n", candidates.Select(c => $"- {JsonText.Quote(c.Name)}: {ProfileOptionText.Format(c, _ProfileDescriptionBytes)}"));
        return _harness.ToolNames is not null ? profiles : profiles +
               "\nA harness profile (provider claude, agy, codex or opencode) runs in its own CLI, so it cannot serve a fork or a " +
               "writeScope in edit mode, and only a claude one serves a type that sets tools.";
    }

    // Routing is advisory. A failed or unusable recommendation must still allow the parent fallback.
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

    // A harness runs in its own CLI, so it cannot inherit history or enforce an edit scope.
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

    private bool IsUsableChildProfile(Profile profile)
    {
        return profile.IsHarness ? _harness.ToolNames is null && _resolveExecutable(profile.Provider!) is not null : SignInProblem(profile) is null;
    }

    private async Task<string> RunChildAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        if (!TryReadChildCall(arguments, out var call, out var error))
        {
            return error;
        }

        // The agents.runners "*" rule also applies to calls without a named type.
        var runnerType = call.Type ?? (_agentCatalog.DefaultRunner is { } defaultRunner
            ? new AgentTypeDefinition("", "", "", Runner: defaultRunner)
            : null);

        if (runnerType?.Runner is not null)
        {
            return _harness.ToolNames is not null
                ? "error: external runners cannot enforce this harness tool list"
                : await RunExternalChildAsync(runnerType, arguments, call, cancellationToken);
        }

        if (_harness.ModeError(ChildMode(call.Type)) is { } problem)
        {
            return "error: " + problem;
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

        if (resolution.Profile.IsHarness)
        {
            return _harness.ToolNames is not null
                ? "error: external profiles cannot enforce this harness tool list"
                : await RunHarnessChildAsync(resolution, arguments, call, cancellationToken);
        }

        if (call.Fork && parent.Parts.SystemPromptOverride is not null && ProtocolClientSupport.SystemPromptConflict(resolution.Profile) is { } conflict)
        {
            return "error: " + conflict;
        }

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

    private bool TryReadChildCall(AIFunctionArguments arguments, [NotNullWhen(true)] out ChildCall? call, [NotNullWhen(false)] out string? error)
    {
        call = null;
        var typeName = ToolArgs.GetString(arguments, "subagent_type");
        var type = string.IsNullOrEmpty(typeName) ? null : _agentCatalog.Find(typeName);

        if (!string.IsNullOrEmpty(typeName) && type is null)
        {
            var available = _agentCatalog.Available(allowExternal: _harness.ToolNames is null);
            error = $"error: unknown Agent subagent_type '{typeName}'; available types: {string.Join(", ", available.Select(e => e.Name))}";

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

        if (!TryReadOptionalChildString(arguments, "effort", out var effort))
        {
            error = "error: Agent effort must be a nonempty string";

            return false;
        }

        if (!TryReadChildReference(arguments, "review_of", out var reviewOf))
        {
            error = "error: Agent review_of must name an existing sub-agent (agent-<n>)";

            return false;
        }

        if (!TryReadChildReference(arguments, "replaces", out var replaces))
        {
            error = "error: Agent replaces must name an existing sub-agent (agent-<n>)";

            return false;
        }

        call = new ChildCall(type, context, description, prompt, ToolArgs.GetString(arguments, "model"), effort, reviewOf, replaces);
        error = null;

        return true;
    }

    private bool TryReadChildReference(AIFunctionArguments arguments, string name, out string? agent)
    {
        if (!TryReadOptionalChildString(arguments, name, out agent))
        {
            return false;
        }

        if (agent?.StartsWith('@') == true)
        {
            agent = agent[1..];
        }

        return agent is null || _chat.Room.Chat.HasLifecycleAgent(agent);
    }

    private static bool TryReadOptionalChildString(AIFunctionArguments arguments, string name, out string? value)
    {
        value = null;
        if (!arguments.TryGetValue(name, out var raw))
        {
            return true;
        }

        value = raw switch
        {
            string text => text,
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
            _ => null
        };

        return !string.IsNullOrWhiteSpace(value);
    }

    internal static string? ReadWriteScope(AIFunctionArguments arguments, AgentTypeDefinition? type, out string[]? scope)
    {
        scope = type?.WriteScope?.ToArray();
        if (!arguments.TryGetValue("writeScope", out var value))
        {
            return null;
        }

        if (!ToolArgs.TryGetStringArray(value, out scope))
        {
            return "error: Agent writeScope must be an array of strings";
        }

        return scope.Any(string.IsNullOrWhiteSpace) ? "error: Agent writeScope globs must be nonempty" : null;
    }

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

    // The resolver ignores routing when the call or agent type already specifies a model.
    private async Task<ChildProfileResolution> ResolveChildProfileAsync(ChildCall call, ChildParent parent, bool scopedEdit, CancellationToken cancellationToken)
    {
        var route = (call.Model ?? call.Type?.Model) is null
            ? await RouteChildAsync(
                new ChildRouteRequest(call.Prompt, call.Type?.Name, parent.ProfileName, call.Fork, scopedEdit, call.Type?.Tools is not null),
                cancellationToken)
            : new ChildRouteOpinion();

        return ChildProfileResolver.Resolve(_settings, parent.ProfileName, parent.Profile, call.Model, call.Effort, call.Type, route);
    }

    private ChildPlan PlanChild(ChildCall call, ChildParent parent, ChildProfileResolution resolution, string[]? scope)
    {
        var mode = NativeChildMode(call.Type);
        var gate = new ModeGate(
            _projectRoot,
            Gate.ReadOnlyPrefixes,
            scope,
            delegationDepth: 1,
            Gate.WriteScopes,
            call.Type?.Tools,
            Gate.PowerShellReadOnlyPrefixes,
            Gate.AdditionalDirectories,
            Gate.ZshReadOnlyPrefixes)
        {
            Mode = mode,
            Restricted = _settings.Restricted,
            HarnessTools = _harness.ToolNames,
            VerifyEnabled = _harness.VerifyEnabled,
            ShellTool = _shellTool
        };

        // Context closes over the root session, never a child's (even on a context fork).
        var tools = McpTools.ForChild(ArchiveEnabled ? Tools.Where(t => t.Name != ContextTool.Name).ToArray() : Tools, call.Type?.Tools);
        if (!gate.HasVerifyAccess)
        {
            tools = tools.Where(t => t.Name != VerifyToolSettings.ToolName).ToArray();
        }
        var verify = tools.Any(t => t.Name == VerifyToolSettings.ToolName);
        var discovery = tools.Any(t => t.Name == McpTools.DiscoverName);
        var parts = call.Fork
            ? verify ? parent.Parts : PromptAssembler.WithoutVerifyHint(parent.Parts, _shellTool)
            : parent.Parts with
            {
                SystemPromptOverride = null,
                Variant = PromptAssembler.ResolveVariant(resolution.Profile, _prompts, _shellTool, _harness.ToolNames, discovery, verify: verify),
                TypePrompt = call.Type?.Body ?? (_harness.Includes(RequestInputTool.Name) ? _DefaultSubagentPrompt :
                    "You are a fresh sub-agent. Complete the delegated task within the supplied mode and write scope. You cannot delegate further. Return your answer to the parent."),
                Catalog = parent.Catalog.Text
            };

        if (!discovery && _settings.Mcp?.Exposure == McpSettings.Discovery)
        {
            parts = PromptAssembler.WithoutMcpHint(parts);
        }

        return new ChildPlan(call, parent, resolution, scope, gate, parts, tools);
    }

    // Delegation must never grant a child more permissions than its parent.
    private AgentMode ChildMode(AgentTypeDefinition? type)
    {
        var typeMode = AgentModes.TryParse(type?.Mode, out var parsedMode) ? parsedMode : AgentMode.Edit;

        return (AgentMode)Math.Min((int)Gate.Mode, (int)typeMode);
    }

    // A named type may further narrow the harness. A wake cannot grant plan's Edit permissions
    // when Write is missing, even if the parent has moved from ask to edit since delegation.
    private AgentMode NativeChildMode(AgentTypeDefinition? type)
    {
        var mode = ChildMode(type);
        if (mode == AgentMode.Plan && (!_harness.Includes(WriteTool.Name) || type?.Tools?.Contains(WriteTool.Name, StringComparer.Ordinal) == false))
        {
            return AgentMode.Ask;
        }

        return mode;
    }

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
            Call: plan.Call,
            Tools: plan.Tools);

        var childScope = BeginChild(start, cancellationToken);
        var chat = _chat;
        ChildRun? run = null;
        LiveChild? live = null;
        try
        {
            _logger.AgentResolved(profileName, profile.EffectiveEffort, plan.Resolution.ProfileSource, plan.Resolution.EffortSource);
            run = BuildChildRun(plan, childScope, childScope.Spawn.Agent, chat.Room);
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
            // Close the log in the flow that opened it, but keep chat members alive for later mentions.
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

    private ChildRun BuildChildRun(ChildPlan plan, ChildScope childScope, string agent, ChatRoom room)
    {
        var child = childScope.Child;
        var profile = plan.Resolution.Profile;
        var invoker = _toolInvokers.Create(_sessionFolder, child.SessionId, _toolSettings, plan.Gate, childScope.Hooks, childScope.Identity);

        // Native types keep the standard schemas for prefix stability, but the gate can deny those tools.
        var chatTools = ReviewChatCapabilities(plan.Tools, plan.Gate);

        invoker.SetLoopLimit(profile.LoopLimit, plan.Resolution.ProfileName);
        invoker.ResultSuffix = () => room.TakeDeliveryBlock(agent, tools: chatTools);
        invoker.ObserveWrite = ObserveTurnWrite;
        BindChildMutations(invoker, room, agent);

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
            record => RecordUsage(child.Usage, profile, record, "turn", child.SessionId, jsonLines));

        var ficc = (FunctionInvokingChatClient)client.Pipeline;
        ficc.FunctionInvoker = async (call, ct) =>
        {
            CountChildCall(childScope);

            return await invoker.InvokeAsync(call, ct);
        };

        return new ChildRun(plan, childScope, invoker, tools, client, agent, room, chatTools);
    }

    private static void BindChildMutations(ToolInvoker invoker, ChatRoom room, string agent)
    {
        // Each run has fresh observations. A late write still finishes in the binding that started it.
        var mutations = room.CoordinatedFiles?.Bind(agent);
        room.Verification?.RegisterNative(agent);
        invoker.Mutations = () => mutations;
    }

    // Rebind session-owned delegates without replacing shared MCP handles.
    private IReadOnlyList<AITool> CreateChildTools(ChildPlan plan, ChildScope childScope, string agent, ChatRoom room)
    {
        var catalog = plan.Parent.Catalog;
        var child = childScope.Child;
        var skillTool = SkillToolFactory.Create(
            _skillActivations.Create(() => catalog, () => _toolSettings.EffectiveMaxResultChars),
            () => child.Transcript,
            Tools.FirstOrDefault(t => t.Name == SkillActivation.Name)?.Description);
        var post = ChatTools.Post(agent, () => room, ChatToolHints && _harness.Includes(RequestInputTool.Name));
        var read = ChatTools.Read(agent, () => room, ChatToolHints);
        var requestInput = ChildRequestInputTool(agent, child.SessionId, plan.Call.Description, plan.Call.Prompt, plan.Gate, room);

        return PromptAssembler.BuildToolsParameter(plan.Tools.Select(t => t.Name switch
        {
            SkillActivation.Name => skillTool,
            ChatTools.PostName => post,
            ChatTools.ReadName => read,
            RequestInputTool.Name => requestInput,
            VerifyToolSettings.ToolName when plan.Gate.HasVerifyAccess => VerifyTools.Create(agent, () => room, _toolSettings.Verify),
            _ => t
        }));
    }

    private async Task<string> RunChildTurnsAsync(ChildRun run, LiveChild live, CancellationToken cancellationToken)
    {
        (ToolInvoker.AgentWait as AgentWait)?.Started(run.AgentId, joined: true);
        var blocks = await ChildContextBlocksAsync(run.Plan, cancellationToken);
        var roster = run.Room.RosterLine(run.AgentId, bounded: true, tools: run.ChatTools);
        blocks.Add(SessionChat.JoinBlock(run.AgentId, roster, live.EarlierMessages, run.ChatTools));
        if (run.Plan.Parts.SystemPromptOverride == null && ReviewWorkflowBlock(run.ChatTools, main: false) is { } workflow)
        {
            blocks.Add(workflow);
        }

        // Routing needs the original text, but the model must not mistake prompt text for context tags.
        var result = await RunChildLoopAsync(run, HookModels.EscapeContextTags(run.Plan.Call.Prompt), blocks, cancellationToken);

        return ChildAnswer(run.Scope, result, cancellationToken);
    }

    private async Task<TurnResult> RunChildLoopAsync(ChildRun run, string prompt, List<string> blocks, CancellationToken cancellationToken)
    {
        var plan = run.Plan;
        var terminal = new ChildTerminal(this, run.Scope.Child.SessionId, run.Scope.Pane?.View);
        var loop = new TurnLoop(run.Scope.Child, run.Client.Pipeline, terminal, run.Tools, run.Invoker,
            chatBlock: () => run.Room.TakeDeliveryBlock(run.AgentId, tools: run.ChatTools));
        var prefix = plan.Parts == plan.Parent.Parts ? plan.Parent.Prefix : PromptAssembler.BuildStablePrefix(plan.Parts);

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
                // The frozen prefix cannot reflect changes to the gate's mode or scopes.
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

    private async Task<List<string>> ChildContextBlocksAsync(ChildPlan plan, CancellationToken cancellationToken)
    {
        var blocks = new List<string> { plan.Call.Fork ? ForkModeContext(plan.Gate) : ModeBlock(plan.Gate.Mode) };
        if (plan.Call.Fork)
        {
            return blocks;
        }

        blocks.Add(await GitContextAsync(cancellationToken));
        if (plan.Gate.AdditionalDirectories.Count > 0)
        {
            blocks.Add(AdditionalDirectoryContext.BuildBlock(plan.Gate.AdditionalDirectories, plan.Gate.AdditionalDirectories, toolHints: _harness.ToolNames is null));
        }

        if (plan.WriteScope is not null)
        {
            blocks.Add("<cn-context kind=\"writeScope\">" + JsonSerializer.Serialize(plan.WriteScope, CommonJsonContext.Default.StringArray) + "</cn-context>");
        }

        return blocks;
    }

    private static string ChildAnswer(ChildScope scope, TurnResult result, CancellationToken cancellationToken)
    {
        if (result.IsCanceled)
        {
            scope.Outcome = "canceled";

            return "error: canceled";
        }

        if (!result.IsSuccess)
        {
            return "error: child failed: " + DisplayText.OneLine(ContextOverflow.FailureMessage(result.Error) ?? "unknown failure");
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

    // Tool calls in the last message mean the loop stopped before the child could give a final answer.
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

        return ModeBlock(gate.Mode)[..^closingTag.Length] +
               " Effective writeScope: writes must satisfy every scope array (intersection): " +
               JsonSerializer.Serialize(scopes, CommonJsonContext.Default.ListIReadOnlyListString) + ". The mode gate remains authoritative." + closingTag;
    }

    private SessionStore AllocateChild(string parentId, string profileName, PrefixParts parts, string spawnCallId, string? claudeSessionId, IReadOnlyList<AITool> tools)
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

                // Chat can retain agent numbers from a handoff even though the files belong to the old session.
                var chatHighest = _chat?.Room.Chat is { } chat && chat.SessionId == parentId ? chat.HighestAgentNumber : 0;
                _childNumbers[parentId] = highest = Math.Max(highest, Math.Max(diskHighest, chatHighest));
                _childNumbersToRefresh.Remove(parentId);
            }

            var hashes = PrefixHashes.Compute(tools, parts);
            while (true)
            {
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

    // Use the tool activity lock so status lines can't interleave with tool output.
    private void ChildStatus(string id, string message)
    {
        _toolActivity.WriteStatus($"Agent {ChildLabel(id)}: {message}");
    }

    // Only the suffix varies among siblings, and it matches the chat's agent number.
    internal static string ChildLabel(string childId)
    {
        return DisplayText.Safe(childId[(childId.IndexOf('.') + 1)..]);
    }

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
            var run = await WorkingTreeSnapshots.StatusAsync(_projectRoot, porcelain: false,
                new ProcessRunOptions(TimeSpan.FromSeconds(5), limit), cancellationToken);
            snapshot = GitStatusText(run);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            snapshot = "Git status unavailable: " + DisplayText.OneLine(ex.Message);
        }

        return "<cn-context kind=\"git\">\n" + HookModels.EscapeContextTags(snapshot.TrimEnd()) + "\n</cn-context>";
    }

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

    private sealed record ChildCall(
        AgentTypeDefinition? Type,
        string? Context,
        string Description,
        string Prompt,
        string? Model,
        string? Effort,
        string? ReviewOf,
        string? Replaces)
    {
        public bool Fork => Context == "fork";
    }

    private sealed record ChildParent(
        Session.Session Session,
        SessionStore Store,
        SkillCatalog Catalog,
        IReadOnlyList<ChatMessage> Snapshot,
        PrefixParts Parts,
        ChatMessage Prefix,
        string ProfileName,
        Profile Profile);

    private sealed record ChildPlan(
        ChildCall Call,
        ChildParent Parent,
        ChildProfileResolution Resolution,
        string[]? WriteScope,
        ModeGate Gate,
        PrefixParts Parts,
        IReadOnlyList<AITool> Tools);

    private sealed record ChildRun(
        ChildPlan Plan,
        ChildScope Scope,
        ToolInvoker Invoker,
        IReadOnlyList<AITool> Tools,
        ClientPipeline Client,
        string AgentId,
        ChatRoom Room,
        ChatPromptTools ChatTools);

    private sealed class ChildTerminal(Repl repl, string childId, ITurnTerminal? view) : ITurnTerminal, IDisposable
    {
        public void Dispose()
        {
        }

        public void CallNotExecuted(FunctionCallContent call)
        {
            repl.JsonLines?.CallNotExecuted(call, childId);
        }

        public void ToolRoundLimitReached(int limit)
        {
            var warning = ITurnTerminal.ToolRoundLimitWarning(limit);
            repl.ChildStatus(childId, warning);
            view?.WriteError(warning);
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
            // The parent's token already carries cancellation to the child.
            return this;
        }
    }
}
