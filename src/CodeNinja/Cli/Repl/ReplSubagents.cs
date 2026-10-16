using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using CodeNinja.Agents;
using CodeNinja.Config;
using CodeNinja.Hooks;
using CodeNinja.Providers;
using CodeNinja.Search;
using CodeNinja.Session;
using CodeNinja.Skills;
using CodeNinja.Tools;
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
        return new ToolFunction("Agent",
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
            """, ToolAccess.Read, RunChildAsync, managesOwnTimeout: true);
    }

    /// <summary>
    ///     Consults the router as advisory input only: a router fault other than cancellation of this call, or a routed
    ///     model naming no configured profile, is logged to the parent diagnostics and treated as no opinion.
    /// </summary>
    private async Task<ChildRouteOpinion> RouteChildAsync(ChildRouteRequest request, DiagnosticsLog? diagnostics,
        CancellationToken cancellationToken)
    {
        ChildRouteOpinion route;
        try
        {
            route = await _childRouter.RouteAsync(request, cancellationToken);
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            diagnostics?.Write("agent-route", new { outcome = "router-fault", error = $"{ex.GetType().Name}: {ex.Message}" });

            return new ChildRouteOpinion();
        }

        if (route.Model is not null && _settings.Profiles?.Keys.Any(k =>
                string.Equals(k, route.Model, StringComparison.OrdinalIgnoreCase)) != true)
        {
            diagnostics?.Write("agent-route", new { outcome = "unknown-model", model = route.Model });

            return new ChildRouteOpinion();
        }

        return route;
    }

    private async Task<string> RunChildAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        var typeName = ToolArgs.GetString(arguments, "subagent_type");
        var type = string.IsNullOrEmpty(typeName) ? null : _agentCatalog.Find(typeName);

        if (!string.IsNullOrEmpty(typeName) && type is null)
        {
            return $"error: unknown Agent subagent_type '{typeName}'; available types: {string.Join(", ", _agentCatalog.Entries.Select(e => e.Name))}";
        }

        var context = ToolArgs.GetString(arguments, "context") ?? type?.Context;

        if (context is not null && context is not ("fresh" or "fork"))
        {
            return $"error: Agent context '{context}' is unsupported; supported contexts are fresh and fork";
        }

        var fork = context == "fork";
        var description = ToolArgs.GetString(arguments, "description")!;
        var prompt = ToolArgs.GetString(arguments, "prompt")!;

        if (string.IsNullOrWhiteSpace(description) || string.IsNullOrWhiteSpace(prompt))
        {
            return "error: Agent description and prompt must be nonempty";
        }

        string? callEffort = null;
        if (arguments.TryGetValue("effort", out var effortValue))
        {
            var effortElement = JsonSerializer.SerializeToElement(effortValue);

            if (effortElement.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(effortElement.GetString()))
            {
                return "error: Agent effort must be a nonempty string";
            }

            callEffort = effortElement.GetString();
        }

        // agents.runners "*" also sends a call without a type to a CLI, as an unnamed type with no defaults.
        var runnerType = type ?? (_agentCatalog.DefaultRunner is { } defaultRunner
            ? new AgentTypeDefinition("", "", "", Runner: defaultRunner)
            : null);

        if (runnerType?.Runner is not null)
        {
            return await RunExternalChildAsync(runnerType, arguments, description, prompt, context, callEffort, cancellationToken)
                ;
        }

        var parent = Session;
        var parentStore = _store;
        var catalog = fork ? _skillCatalog : _skillCatalog.Filter(type?.Skills);

        // Capture only committed history, before yielding. The entire active spawn unit is absent,
        // so sibling forks receive the same history even while their calls run concurrently.
        var snapshot = fork ? parent.ForkSnapshot() : [];
        var parentParts = _prefixParts;
        var parentPrefix = _currentPrefix;
        var parentProfileName = CurrentProfileName;
        var parentProfile = CurrentProfile;
        var parentDiagnostics = _diagnostics;
        var callModel = ToolArgs.GetString(arguments, "model");
        ChildProfileResolution resolution;
        try
        {
            // A call- or type-fixed model makes the resolver ignore both route fields, so routing would be wasted.
            var route = (callModel ?? type?.Model) is null
                ? await RouteChildAsync(new ChildRouteRequest(prompt, type?.Name, parentProfileName), parentDiagnostics, cancellationToken)

                : new ChildRouteOpinion();

            resolution = ChildProfileResolver.Resolve(_settings, parentProfileName, parentProfile,
                callModel, callEffort, type, route);
        }
        catch (Exception ex) when (ex is KeyNotFoundException or UnsetEnvironmentVariableException)
        {
            return "error: " + ex.Message;
        }

        var profileName = resolution.ProfileName;
        var profile = resolution.Profile;

        // A profile without its ChatGPT sign-in is refused like one whose ${VAR} is unset: no child starts.
        if (SignInProblem(profile) is { } signInProblem)
        {
            return "error: " + signInProblem.Message;
        }

        var scope = type?.WriteScope?.ToArray();
        if (arguments.TryGetValue("writeScope", out var value))
        {
            scope = JsonSerializer.SerializeToElement(value).EnumerateArray().Select(v => v.GetString()!).ToArray();

            if (scope.Any(string.IsNullOrWhiteSpace))
            {
                return "error: Agent writeScope globs must be nonempty";
            }
        }

        cancellationToken.ThrowIfCancellationRequested();

        // The default child's mode is edit; taking the minimum preserves every parent restriction.
        var typeMode = AgentModes.TryParse(type?.Mode, out var parsedMode) ? parsedMode : AgentMode.Edit;
        var mode = (AgentMode)Math.Min((int)Gate.Mode, (int)typeMode);
        var childGate = new ModeGate(_projectRoot, Gate.ReadOnlyPrefixes, scope,
            1, Gate.WriteScopes, type?.Tools,
            Gate.PowerShellReadOnlyPrefixes) { Mode = mode };

        var parts = fork
            ? parentParts
            : parentParts with
            {
                // Read fresh, like every prefix build; an unknown or unreadable prompt becomes this call's error: result.
                Variant = PromptAssembler.ResolveVariant(profile, _prompts, _shellTool),
                TypePrompt = type?.Body ?? _DefaultSubagentPrompt,
                Catalog = catalog.Text
            };

        using var childScope = BeginChild(parent, parentStore, profileName, profile, parts, parent.RepoMap,
            ForkExchangeUnits(ReasoningStripper.Strip(snapshot, ProtocolClientSupport.OriginFor(profile))), mode,
            "agent-resolution", new
            {
                profile = profileName, effort = profile.ReasoningEffort,
                profileSource = resolution.ProfileSource, effortSource = resolution.EffortSource
            }, cancellationToken);

        var child = childScope.Child;
        var diagnostics = childScope.Diagnostics;
        var hooks = childScope.Hooks;
        var hookIdentity = new HookAgentIdentity(
            parent.SessionId, parentStore.FilePath,
            child.SessionId, childScope.Store.FilePath, type?.Name ?? "");

        var invoker = new ToolInvoker(_sessionFolder, child.SessionId, _toolSettings, _displayReads, childGate, hooks,
            agentIdentity: hookIdentity, diagnostics: diagnostics);

        // The child counts repeats against its own profile's limit and logs them to its own log (FR29).
        invoker.SetLoopLimit(profile.LoopLimit, profileName);

        // In a jsonl one-shot run, the child's calls and requests are events tagged with its id; its text is not.
        var jsonLines = JsonLines;
        if (jsonLines != null)
        {
            invoker.CallStarted += call => jsonLines.ToolCallStarted(call, child.SessionId);
            invoker.CallCompleted += call => jsonLines.ToolCallCompleted(call, child.SessionId);
        }

        var skillTool = SkillToolFactory.Create(
            () => catalog,
            () => _toolSettings.EffectiveMaxResultChars,
            message => diagnostics.Write("skill-warning", new { message }),
            () => child.Transcript,
            Tools.FirstOrDefault(t => t.Name == SkillActivation.Name)?.Description);

        var searchTool = BuiltInTools.CreateSearch(_projectRoot, _settings, new JevSearchRanker(childScope.Jev, _projectRoot), _symbolIndex);

        // The same schemas and shared MCP handles are retained; only the stateful Skill delegate and the Search tool
        // (whose ranker logs to the child) are replaced.
        var tools = PromptAssembler.BuildToolsParameter(Tools.Select(t => t.Name switch
        {
            SkillActivation.Name => skillTool,
            SearchTool.Name => searchTool,
            _ => t
        }));

        var bound = CreateClient(profile, SeedCallIds(child.ExchangeUnits), invoker, diagnostics,
            jsonLines == null ? null : record => jsonLines.Usage(record, child.SessionId));

        return await RunChildScopeAsync(childScope, description, $"profile '{DisplayText.Safe(profileName)}'", profileName, async () =>
        {
            var ficc = (FunctionInvokingChatClient)bound.Pipeline;
            ficc.FunctionInvoker = async (call, ct) =>
            {
                CountChildCall(childScope);

                return await invoker.InvokeAsync(call, ct);
            };

            var blocks = new List<string> { fork ? ForkModeContext(childGate) : mode.ContextBlock(_shellTool) };
            if (!fork)
            {
                blocks.Add(await GitContextAsync(cancellationToken));
                if (scope is not null)
                {
                    blocks.Add("<cn-context kind=\"writeScope\">" + JsonSerializer.Serialize(scope) + "</cn-context>");
                }
            }

            // In a jsonl run the child's calls that never ran are events too, tagged like its other calls.
            var childTerminal = jsonLines == null
                ? SilentChildTerminal.Instance
                : new SilentChildTerminal(call => jsonLines.CallNotExecuted(call, child.SessionId));

            var loop = new TurnLoop(child, bound.Pipeline, childTerminal, tools, invoker);
            var prefix = fork ? parentPrefix : PromptAssembler.BuildStablePrefix(parts);

            // DW-97: escape only the model-facing prompt; routing above keeps the original text.
            var result = await loop.RunTurnAsync(HookModels.EscapeContextTags(prompt), prefix, cancellationToken, blocks)
                ;

            result = await RunStopHookLoopAsync(result, hooks, diagnostics, "SubagentStop",
                stopHookActive => new HookContext(
                    hookIdentity.SessionId, hookIdentity.TranscriptPath, _projectRoot,
                    mode.ToPermissionMode(), StopHookActive: stopHookActive,
                    AgentId: hookIdentity.AgentId, AgentTranscriptPath: hookIdentity.AgentTranscriptPath,
                    AgentType: hookIdentity.AgentType),
                current => current.IsCanceled || !current.IsSuccess || cancellationToken.IsCancellationRequested ||
                           ReachedIterationLimit(current),
                null,
                async (_, stopResult) =>
                {
                    // Rebuild effective mode and intersected scopes on every continuation; the prefix stays frozen.
                    var continuationBlocks = new List<string> { ForkModeContext(childGate) };
                    if (!string.IsNullOrWhiteSpace(stopResult.AdditionalContext))
                    {
                        continuationBlocks.Add(HookModels.FormatHookContextBlock(stopResult.AdditionalContext));
                    }

                    // DW-97: the reason becomes the user prompt after the real context blocks, so it cannot forge one.
                    var continuationPrompt = !string.IsNullOrWhiteSpace(stopResult.Reason)
                        ? HookModels.EscapeContextTags(stopResult.Reason)
                        : "SubagentStop hook continuation";

                    return await loop.RunTurnAsync(continuationPrompt, prefix, cancellationToken, continuationBlocks);
                },
                cancellationToken);

            if (result.IsCanceled)
            {
                childScope.Outcome = "canceled";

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
            childScope.Outcome = "completed";

            return result.AssistantMessage?.Text ?? string.Empty;
        }, () => DisposeIfNotCurrent(bound.Provider), cancellationToken);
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
                    results.Add(snapshot[++i]);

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
               JsonSerializer.Serialize(scopes) + ". The mode gate remains authoritative." + closingTag;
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
                    .Select(name => long.TryParse(name![(parentId.Length + 1)..], NumberStyles.None,
                        CultureInfo.InvariantCulture, out var number)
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
                var store = SessionStore.Create(_sessionFolder, id,
                    () => new SessionHeader(id, _projectRoot, profileName, hashes, parentId, spawnCallId));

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
        const string truncated = "\n[git status truncated]";
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = _projectRoot,
            ArgumentList = { "--no-optional-locks", "status", "--short", "--branch" }
        };

        string snapshot;
        try
        {
            var run = await ProcessRunner.RunAsync(start, new ProcessRunOptions(TimeSpan.FromSeconds(5), limit), cancellationToken)
                ;

            snapshot = run.TimedOut
                ? "Git status unavailable: timed out"
                : run.ExitCode == 0
                    ? run.StandardOutput + (run.StdoutCapped ? truncated : string.Empty)
                    : "Git status unavailable: " + DisplayText.OneLine(run.StandardError + (run.StderrCapped ? truncated : string.Empty));
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            snapshot = "Git status unavailable: " + DisplayText.OneLine(ex.Message);
        }

        return "<cn-context kind=\"git\">\n" + HookModels.EscapeContextTags(snapshot.TrimEnd()) + "\n</cn-context>";
    }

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
