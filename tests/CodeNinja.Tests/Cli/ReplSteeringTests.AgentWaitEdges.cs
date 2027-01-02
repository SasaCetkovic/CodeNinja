using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Enums;
using CodeNinja.Hooks;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

public sealed partial class ReplSteeringTests
{
    [Theory]
    [InlineData("ordinary")]
    [InlineData("queue")]
    [InlineData("recalled before launch")]
    [InlineData("one-shot")]
    public async Task ParallelAgents_WithoutAnEligibleSteerKeepSynchronousResultsAndRequestCount(string input)
    {
        var a = new ParallelChild("a", "normal child A");
        var b = new ParallelChild("b", "normal child B");
        var terminal = new SteeringTestTerminal(["one task"]);
        var main = Provider((round, messages, _) =>
        {
            if (round == 1)
            {
                if (input is "recalled before launch")
                {
                    terminal.EmitMidTurn(MidTurnInputKind.Steer, "withdraw this steer before any child can start");
                    Assert.NotNull(terminal.Withdraw());
                }
                return StreamOf(Calls(Delegation("a"), Delegation("b")));
            }
            if (round == 2)
            {
                Assert.True(a.LeftInitialInference.Task.IsCompleted);
                Assert.True(b.LeftInitialInference.Task.IsCompleted);
                Assert.Equal("normal child A", ToolResult(messages, "a"));
                Assert.Equal("normal child B", ToolResult(messages, "b"));
            }
            return StreamOf(Say("fully answered"));
        });
        using var lifetime = new CancellationTokenSource();
        await using var repl = await CreateParallelReplAsync(terminal, main, [a, b]);
        var run = input == "one-shot" ? repl.RunOneShotAsync("one task", lifetime.Token) : repl.RunAsync(lifetime.Token);
        try
        {
            await Task.WhenAll(a.Started.Task, b.Started.Task).WaitAsync(BarrierWait);
            if (input == "queue") terminal.EmitMidTurn(MidTurnInputKind.FollowUp, "next task after collection");
            Assert.Single(main.RequestsReceived);
            b.Proceed.SetResult();
            a.Proceed.SetResult();
            Assert.Equal(0, await run.WaitAsync(BarrierWait));
        }
        finally
        {
            await FinishRun(run, lifetime, a, b);
        }
        Assert.Equal(input == "queue" ? 3 : 2, main.RequestsReceived.Count);
        Assert.Equal(input == "queue" ? ["next task after collection"] : Array.Empty<string>(), terminal.Delivered);
        Assert.DoesNotContain(main.RequestsReceived.SelectMany(r => r), message => message.Text.Contains("kind=\"agent-results\"", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("single")]
    [InlineData("mixed")]
    [InlineData("post hook")]
    public async Task SteeringFallback_UsesOrdinaryResultWhenBatchCannotRelease(string fallback)
    {
        var a = new ParallelChild("a", "final A for fallback");
        var b = new ParallelChild("b", "final B for fallback");
        var terminal = new SteeringTestTerminal(["fallback task"]);
        var target = Path.Combine(Project, "notes.txt");
        File.WriteAllText(target, "normal Read result");
        const string steer = "submit while the child is in inference";
        var executor = new ParallelHooks();
        var settings = CreateSettings() with
        {
            Hooks = fallback == "post hook" ? new(PostToolUse: [new("Agent", [new(Command: "agent-post")])]) : null
        };
        var main = Provider((round, request, _) =>
        {
            if (round != 1)
            {
                Assert.Contains("final A for fallback", ToolResult(request, "a"));
                if (fallback == "post hook") Assert.Contains("final B for fallback", ToolResult(request, "b"));
                return StreamOf(Say("ordinary reply"));
            }
            return StreamOf(fallback switch
            {
                "single" => Calls(Delegation("a")),
                "mixed" => Calls(Delegation("a"), new("read", "Read", new Dictionary<string, object?> { ["file_path"] = target })),
                _ => Calls(Delegation("a"), Delegation("b"))
            });
        });
        using var lifetime = new CancellationTokenSource();
        await using var repl = await CreateParallelReplAsync(terminal, main, [a, b], settings, executor);
        var readFinished = NewBarrier();
        if (fallback == "mixed") repl.ToolInvoker.CallCompleted += call => { if (call.Context.CallContent?.CallId == "read") readFinished.TrySetResult(); };
        var run = repl.RunAsync(lifetime.Token);
        try
        {
            await a.Started.Task.WaitAsync(BarrierWait);
            if (fallback == "mixed") await readFinished.Task.WaitAsync(BarrierWait);
            if (fallback == "post hook") await b.Started.Task.WaitAsync(BarrierWait);
            terminal.EmitMidTurn(MidTurnInputKind.Steer, steer);
            Assert.Single(main.RequestsReceived);
            a.Proceed.SetResult();
            b.Proceed.SetResult();
            Assert.Equal(0, await run.WaitAsync(BarrierWait));
        }
        finally
        {
            await FinishRun(run, lifetime, a, b);
        }
        Assert.Equal(2, main.RequestsReceived.Count);
        Assert.All(ToolResults(main.RequestsReceived[1]), r => Assert.DoesNotContain("is still running", r.Result!.ToString()));
        Assert.Single(ToolResults(main.RequestsReceived[1]), r => r.Result!.ToString()!.Contains(steer, StringComparison.Ordinal));
        Assert.Equal([steer], terminal.Delivered);
        if (fallback == "post hook")
        {
            var postBodies = executor.Calls.Select(call => call.Payload.GetProperty("tool_response").ToString()).Order().ToArray();
            Assert.Equal(["final A for fallback", "final B for fallback"], postBodies);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ParallelAgents_CtrlCJoinsChildrenAndRecoversOnlyUncommittedInput(bool afterCommit)
    {
        const string steer = "recover this steer only if not committed";
        const string queued = "leave this follow-up unsent";
        var a = new ParallelChild("a", "must not finish A");
        var b = new ParallelChild("b", "must not finish B");
        var launchWaiting = NewBarrier();
        var launchUnwound = NewBarrier();
        var interim = NewBarrier();
        var draftsTaken = new List<string>();
        var terminal = new SteeringTestTerminal(["cancel task"])
        {
            Recover = drafts =>
            {
                while (drafts.TakeDraft() is { } draft) draftsTaken.Add(draft.Text);
                return null;
            }
        };
        terminal.OnResponse = text => { if (text == "interim before cancel") interim.TrySetResult(); };
        var settings = CreateSettings() with
        {
            Hooks = new(PreToolUse: afterCommit ? null : [new("Agent", [new(Command: "hold-launch")])])
        };
        var hooks = new ParallelHooks(async (_, payload, token) =>
        {
            if (payload.GetProperty("tool_input").GetProperty("prompt").GetString() != "child task b") return ParallelHooks.Allow();
            // Until B passes its pre-hook the batch is not eligible. Cancellation must join this call as well as A.
            launchWaiting.SetResult();
            try
            {
                await launchUnwound.Task.WaitAsync(BarrierWait, token);
                return ParallelHooks.Allow();
            }
            finally
            {
                launchUnwound.TrySetResult();
            }
        });
        var main = Provider((round, _, _) => StreamOf(round == 1 ? Calls(Delegation("a"), Delegation("b")) : Say("interim before cancel")));
        using var lifetime = new CancellationTokenSource();
        await using (var repl = await CreateParallelReplAsync(terminal, main, [a, b], settings, hooks))
        {
            var run = repl.RunAsync(lifetime.Token);
            try
            {
                await Task.WhenAll(a.Started.Task, afterCommit ? b.Started.Task : launchWaiting.Task).WaitAsync(BarrierWait);
                terminal.EmitMidTurn(MidTurnInputKind.Steer, steer);
                terminal.EmitMidTurn(MidTurnInputKind.FollowUp, queued);
                if (afterCommit) await interim.Task.WaitAsync(BarrierWait);
                terminal.CancelTurn();
                Assert.Equal(0, await run.WaitAsync(BarrierWait));
                Assert.True(a.LeftInitialInference.Task.IsCompleted);
                Assert.True(afterCommit ? b.LeftInitialInference.Task.IsCompleted : launchUnwound.Task.IsCompleted);
                Assert.False(repl.ReadTurns().Turns.Single().Complete);
            }
            finally
            {
                await FinishRun(run, lifetime, a, b);
            }
        }
        Assert.Equal(afterCommit ? 2 : 1, main.RequestsReceived.Count);
        Assert.Equal(afterCommit ? [queued] : [steer, queued], draftsTaken);
        Assert.Equal(afterCommit ? [steer] : Array.Empty<string>(), terminal.Delivered);
        Assert.Contains("Turn canceled.", terminal.Errors);
        var lifecycle = AgentLifecycle();
        var completed = lifecycle.Where(l => l.GetProperty("event").GetString() == "completed").ToArray();
        Assert.Equal(afterCommit ? 2 : 1, completed.Length);
        Assert.All(completed, end => Assert.Equal("canceled", end.GetProperty("outcome").GetString()));
    }

    [Fact]
    public async Task ParallelAgents_AreSteerableAgainDuringJoin_WithoutGrantingChatTools()
    {
        var a = new ParallelChild("a", "deferred result A");
        var b = new ParallelChild("b", "deferred result B");
        const string first = "first steering instruction";
        const string second = "second steer while waiting";
        const string third = "third steer, still both waiting";
        var interim = new[] { NewBarrier(), NewBarrier(), NewBarrier() };
        var answered = 0;
        var terminal = new SteeringTestTerminal(["repeat steering"]);
        terminal.OnResponse = text =>
        {
            if (!text.StartsWith("interim response", StringComparison.Ordinal)) return;
            var index = Interlocked.Increment(ref answered) - 1;
            if (index < interim.Length) interim[index].TrySetResult();
        };
        var main = Provider((round, request, options) =>
        {
            Assert.DoesNotContain(options!.Tools!, t => t.Name is "ChatRead" or "ChatPost");
            switch (round)
            {
                case 1: return StreamOf(Calls(Delegation("a"), Delegation("b")));
                case 2:
                    Assert.All(ToolResults(request), r => Assert.DoesNotContain("ChatPost", r.Result!.ToString()));
                    Assert.Single(ToolResults(request), r => r.Result!.ToString()!.Contains(first, StringComparison.Ordinal));
                    break;
                case 3: Assert.EndsWith(second, request.Last(m => m.Role == ChatRole.User).Text); break;
                case 4: Assert.EndsWith(third, request.Last(m => m.Role == ChatRole.User).Text); break;
                case 5: return StreamOf(Say("settled final response"));
                default: throw new InvalidOperationException($"Unexpected request {round}");
            }
            Assert.False(a.LeftInitialInference.Task.IsCompleted);
            Assert.False(b.LeftInitialInference.Task.IsCompleted);
            return StreamOf(Say($"interim response {round}"));
        });
        var settings = CreateSettings() with { Harness = new("custom", Tools: ["Agent", "Read"]) };
        using var lifetime = new CancellationTokenSource();
        await using var repl = await CreateParallelReplAsync(terminal, main, [a, b], settings);
        var run = repl.RunAsync(lifetime.Token);
        try
        {
            await Task.WhenAll(a.Started.Task, b.Started.Task).WaitAsync(BarrierWait);
            for (var i = 0; i < interim.Length; i++)
            {
                terminal.EmitMidTurn(MidTurnInputKind.Steer, new[] { first, second, third }[i]);
                await interim[i].Task.WaitAsync(BarrierWait);
            }
            a.Proceed.SetResult();
            b.Proceed.SetResult();
            Assert.Equal(0, await run.WaitAsync(BarrierWait));
            Assert.True(repl.ReadTurns().Turns.Single().Complete);
        }
        finally
        {
            await FinishRun(run, lifetime, a, b);
        }
        Assert.Equal(5, main.RequestsReceived.Count);
        Assert.Equal([first, second, third], terminal.Delivered);
        Assert.Equal(1, terminal.Listeners);
        var collection = main.RequestsReceived[4].Last(m => m.Role == ChatRole.User).Text;
        Assert.Contains("deferred result A", collection);
        Assert.Contains("deferred result B", collection);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ParallelAgents_SteerReservedByFastSiblingReleasesOnceRemainingLaunchIsReady(bool denyThird)
    {
        const string steer = "submitted while agent B's launch is unresolved";
        var a = new ParallelChild("a", "fast sibling answer");
        var b = new ParallelChild("b", "last sibling answer");
        var preHookWaiting = NewBarrier();
        var allowB = NewBarrier();
        var aResult = NewBarrier<string>();
        var mainReleased = NewBarrier<ChatMessage[]>();
        var settings = CreateSettings() with { Hooks = new(PreToolUse: [new("Agent", [new(Command: "agent-pre")])]) };
        var hooks = new ParallelHooks(async (_, payload, token) =>
        {
            var prompt = payload.GetProperty("tool_input").GetProperty("prompt").GetString();
            if (prompt == "child task c") return new HookProcessOutput(2, "", "third call denied on purpose", false, TimeSpan.Zero);
            if (prompt == "child task b")
            {
                preHookWaiting.SetResult();
                await allowB.Task.WaitAsync(BarrierWait, token);
            }
            return ParallelHooks.Allow();
        });
        var terminal = new SteeringTestTerminal(["work with retry-safe launch"]);
        var main = Provider((round, request, _) =>
        {
            if (round == 1) return StreamOf(denyThird ? Calls(Delegation("a"), Delegation("b"), Delegation("c")) : Calls(Delegation("a"), Delegation("b")));
            if (round == 2)
            {
                mainReleased.TrySetResult(request);
                return StreamOf(Say("waiting for B"));
            }
            return StreamOf(Say("B collected"));
        });
        using var lifetime = new CancellationTokenSource();
        await using var repl = await CreateParallelReplAsync(terminal, main, [a, b], settings, hooks);
        repl.ToolInvoker.CallCompleted += call => { if (call.Context.CallContent?.CallId == "a") aResult.TrySetResult(call.Result); };
        var run = repl.RunAsync(lifetime.Token);
        try
        {
            await Task.WhenAll(a.Started.Task, preHookWaiting.Task).WaitAsync(BarrierWait);
            terminal.EmitMidTurn(MidTurnInputKind.Steer, steer);
            a.Proceed.SetResult();
            Assert.Contains(steer, await aResult.Task.WaitAsync(BarrierWait));
            Assert.Empty(terminal.DeliveryNotices); // Complete A is still only part of an uncommitted tool exchange.
            Assert.Single(main.RequestsReceived);
            allowB.SetResult();
            await b.Started.Task.WaitAsync(BarrierWait);
            var request = await mainReleased.Task.WaitAsync(BarrierWait);
            Assert.Contains("fast sibling answer", ToolResult(request, "a"));
            Assert.Contains(steer, ToolResult(request, "a"));
            Assert.Contains($"{b.Agent} is still running", ToolResult(request, "b"));
            Assert.DoesNotContain(steer, ToolResult(request, "b"));
            if (denyThird) Assert.Contains("third call denied on purpose", ToolResult(request, "c"));
            b.Proceed.SetResult();
            Assert.Equal(0, await run.WaitAsync(BarrierWait));
        }
        finally
        {
            await FinishRun(run, lifetime, a, b);
        }
        Assert.Equal(3, main.RequestsReceived.Count);
        Assert.Contains("last sibling answer", main.RequestsReceived[2].Last(m => m.Role == ChatRole.User).Text);
        Assert.Equal([steer], terminal.Delivered);
    }

    [Fact]
    public async Task ParallelAgents_EditInterlockRefusesMainButLetsScopedChildWriteAndCompletesCheckpointAtSettlement()
    {
        TestGit.Run(Project, "init", "-q");
        File.WriteAllText(Path.Combine(Project, "initial.txt"), "committed baseline\n");
        TestGit.Commit(Project);
        var childPath = Path.Combine(Project, "child.txt");
        var blockedPath = Path.Combine(Project, "blocked.txt");
        var afterPath = Path.Combine(Project, "after.txt");
        const string childText = "the child's verified write\n";
        const string afterText = "main's verified write after settlement\n";
        static FunctionCallContent Write(string id, string path, string value) =>
            new(id, "Write", new Dictionary<string, object?> { ["file_path"] = path, ["content"] = value });

        var a = new ParallelChild("a", "wrote child.txt")
        {
            Reply = (round, messages) => round == 1
                ? Calls(Write("write-child", childPath, childText))
                : Say(File.ReadAllText(childPath) == childText ? "wrote child.txt" : "wrong child file")
        };
        var b = new ParallelChild("b", "no change B");
        var mainInterim = NewBarrier();
        var checkpointAfter = NewBarrier();
        var terminal = new SteeringTestTerminal(["delegate edits"]);
        terminal.OnResponse = text => { if (text == "interim reply") mainInterim.TrySetResult(); };
        var root = Provider((round, request, _) => round switch
        {
            1 => StreamOf(Calls(Delegation("a", "child.txt"), Delegation("b", "other.txt"))),
            2 => StreamOf(Calls(Write("block-main", blockedPath, "interim write must not run"))),
            3 => WaitForChildResultRefusal(request),
            4 => StreamOf(Calls(Write("write-main", afterPath, afterText))),
            5 => StreamOf(Say("real final after child and main edits")),
            _ => throw new InvalidOperationException($"Unexpected request {round}")
        });
        static IAsyncEnumerable<ChatResponseUpdate> WaitForChildResultRefusal(ChatMessage[] request)
        {
            Assert.Contains("wait for delegated results", ToolResult(request, "block-main"));
            return StreamOf(Say("interim reply"));
        }
        using var lifetime = new CancellationTokenSource();
        await using var repl = await CreateParallelReplAsync(terminal, root, [a, b], mode: AgentMode.Edit);
        repl.CheckpointFault = (stage, _) =>
        {
            if (stage == "after") checkpointAfter.TrySetResult();
        };
        var run = repl.RunAsync(lifetime.Token);
        try
        {
            await Task.WhenAll(a.Started.Task, b.Started.Task).WaitAsync(BarrierWait);
            terminal.EmitMidTurn(MidTurnInputKind.Steer, "coordinate before continuing");
            await mainInterim.Task.WaitAsync(BarrierWait);
            Assert.True(File.Exists(Path.Combine(Sessions, "undo.lock")), string.Join('\n', terminal.Errors));
            Assert.False(checkpointAfter.Task.IsCompleted);
            Assert.False(File.Exists(blockedPath));
            Assert.False(File.Exists(childPath));
            a.Proceed.SetResult();
            b.Proceed.SetResult();
            Assert.Equal(0, await run.WaitAsync(BarrierWait));
        }
        finally
        {
            await FinishRun(run, lifetime, a, b);
        }
        Assert.Equal(5, root.RequestsReceived.Count);
        Assert.Contains("wrote child.txt", root.RequestsReceived[3].Last(m => m.Role == ChatRole.User).Text);
        var history = repl.ReadTurns();
        var turn = Assert.Single(history.Turns);
        Assert.True(turn.Complete, $"{turn}\n{string.Join('\n', terminal.Errors)}\n{LockedFile.Read(SessionFiles.Single(Sessions), repl)}");
        Assert.True(checkpointAfter.Task.IsCompleted, string.Join('\n', terminal.Errors));
        var folder = Assert.Single(Directory.GetDirectories(Sessions, "*.undo"));
        var path = Assert.Single(Directory.GetFiles(folder, "turn-1-*.json"));
        var manifest = Assert.IsType<TurnManifest>(JsonSerializer.Deserialize(File.ReadAllText(path), CliJsonContext.Default.TurnManifest));
        Assert.Equal(["after.txt", "child.txt"], manifest.Verified.Order(StringComparer.Ordinal));
        Assert.Equal(childText, File.ReadAllText(childPath));
        Assert.Equal(afterText, File.ReadAllText(afterPath));
        Assert.False(File.Exists(blockedPath));
        using var exclusive = File.Open(Path.Combine(Sessions, "undo.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }
}
