using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Session;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

public sealed partial class ReplSteeringTests
{
    [Fact]
    public async Task ParallelAgents_CancelBetweenReservationAndAttachmentRestoresTheSteer()
    {
        const string steer = "cancel after reserving but before attaching";
        var a = new ParallelChild("a", "not delivered");
        var b = new ParallelChild("b", "not delivered");
        var drafts = new List<string>();
        var terminal = new SteeringTestTerminal(["work"])
        {
            Recover = inbox =>
            {
                while (inbox.TakeDraft() is { } draft) drafts.Add(draft.Text);
                return null;
            }
        };
        var main = Provider((_, _, _) => StreamOf(Calls(Delegation("a"), Delegation("b"))));
        using var lifetime = new CancellationTokenSource();
        await using var repl = await CreateParallelReplAsync(terminal, main, [a, b]);
        var original = repl.ToolInvoker.ResultSuffixWithSteers!;
        var sawReservation = NewBarrier<bool>();
        repl.ToolInvoker.ResultSuffixWithSteers = token =>
        {
            var call = FunctionInvokingChatClient.CurrentContext?.CallContent;
            if (call?.CallId != "a" || call.AdditionalProperties?.ContainsKey(PromptProvenance.DeferredAgent) != true) return original(token);
            terminal.CancelTurn();
            var suffix = original(token);
            sawReservation.TrySetResult(suffix.Batch == null && suffix.Text?.Contains(steer, StringComparison.Ordinal) != true);
            return suffix;
        };
        var run = repl.RunAsync(lifetime.Token);
        try
        {
            await Task.WhenAll(a.Started.Task, b.Started.Task).WaitAsync(BarrierWait);
            terminal.EmitMidTurn(MidTurnInputKind.Steer, steer);
            Assert.True(await sawReservation.Task.WaitAsync(BarrierWait));
            await run.WaitAsync(BarrierWait);
            Assert.Single(main.RequestsReceived);
            Assert.Empty(terminal.Delivered);
            Assert.Empty(terminal.DeliveryNotices);
            Assert.Equal([steer], drafts);
        }
        finally
        {
            await FinishRun(run, lifetime, a, b);
        }
    }

    [Fact]
    public async Task ParallelAgents_FastLaterCallCannotInvertTwoSteersInMainRequests()
    {
        const string first = "first instruction";
        const string second = "superseding instruction";
        var a = new ParallelChild("a", "slow answer");
        var b = new ParallelChild("b", "early answer");
        var waiting = NewBarrier();
        var startA = NewBarrier();
        var earlyResult = NewBarrier<string>();
        var next = NewBarrier<ChatMessage[]>();
        var settings = CreateSettings() with { Hooks = new HookSettings(PreToolUse: [new("Agent", [new(Command: "agent-pre")])]) };
        var hooks = new ParallelHooks(async (_, payload, token) =>
        {
            if (payload.GetProperty("tool_input").GetProperty("prompt").GetString() == "child task a")
            {
                waiting.TrySetResult();
                await startA.Task.WaitAsync(BarrierWait, token);
            }
            return ParallelHooks.Allow();
        });
        var terminal = new SteeringTestTerminal(["work"]);
        var main = Provider((round, request, _) =>
        {
            if (round == 1) return StreamOf(Calls(Delegation("a"), Delegation("b")));
            if (round == 3) next.TrySetResult(request);
            return StreamOf(Say(round < 4 ? "interim" : "final"));
        });
        using var lifetime = new CancellationTokenSource();
        await using var repl = await CreateParallelReplAsync(terminal, main, [a, b], settings, hooks);
        repl.ToolInvoker.CallCompleted += call =>
        {
            if (call.Context.CallContent.CallId == "b") earlyResult.TrySetResult(call.Result);
        };
        var run = repl.RunAsync(lifetime.Token);
        try
        {
            await Task.WhenAll(waiting.Task, b.Started.Task).WaitAsync(BarrierWait);
            terminal.EmitMidTurn(MidTurnInputKind.Steer, first);
            b.Proceed.SetResult();
            Assert.Contains(first, await earlyResult.Task.WaitAsync(BarrierWait));
            terminal.EmitMidTurn(MidTurnInputKind.Steer, second);
            startA.SetResult();
            var request = await next.Task.WaitAsync(BarrierWait);
            Assert.DoesNotContain(second, ToolResult(request, "a"));
            Assert.Contains(first, ToolResult(request, "b"));
            Assert.EndsWith(second, request.Last(m => m.Role == ChatRole.User).Text);
            Assert.False(a.LeftInitialInference.Task.IsCompleted);
            a.Proceed.SetResult();
            await run.WaitAsync(BarrierWait);
            Assert.Equal([first, second], terminal.Delivered);
        }
        finally
        {
            startA.TrySetResult();
            await FinishRun(run, lifetime, a, b);
        }
    }

    [Fact]
    public async Task ParallelAgents_DisposalWaitsForCanceledWorkerBeforeClosingRoom()
    {
        var cleaning = NewBarrier();
        var finishCleanup = NewBarrier();
        var interim = NewBarrier();
        var a = new ParallelChild("a", "not delivered")
        {
            BeforeLeaving = async () =>
            {
                cleaning.TrySetResult();
                await finishCleanup.Task.WaitAsync(BarrierWait);
            }
        };
        var b = new ParallelChild("b", "not delivered");
        var terminal = new SteeringTestTerminal(["work"]);
        terminal.OnResponse = text => { if (text == "interim") interim.TrySetResult(); };
        var main = Provider((round, _, _) => StreamOf(round == 1 ? Calls(Delegation("a"), Delegation("b")) : Say("interim")));
        using var lifetime = new CancellationTokenSource();
        var repl = await CreateParallelReplAsync(terminal, main, [a, b]);
        var run = repl.RunAsync(lifetime.Token);
        Task? disposal = null;
        try
        {
            await Task.WhenAll(a.Started.Task, b.Started.Task).WaitAsync(BarrierWait);
            terminal.EmitMidTurn(MidTurnInputKind.Steer, "coordinate before close");
            await interim.Task.WaitAsync(BarrierWait);
            disposal = repl.DisposeAsync().AsTask();
            await cleaning.Task.WaitAsync(BarrierWait);
            Assert.False(disposal.IsCompleted);
            Assert.False(a.LeftInitialInference.Task.IsCompleted);
            finishCleanup.SetResult();
            await Task.WhenAll(run, disposal).WaitAsync(BarrierWait);
            var completed = AgentLifecycle().Where(entry => entry.GetProperty("event").GetString() == "completed").ToArray();
            Assert.Equal(2, completed.Length);
            Assert.All(completed, entry => Assert.Equal("canceled", entry.GetProperty("outcome").GetString()));
            Assert.Equal(2, main.RequestsReceived.Count);
        }
        finally
        {
            finishCleanup.TrySetResult();
            await FinishRun(run, lifetime, a, b);
            await (disposal ?? repl.DisposeAsync().AsTask()).WaitAsync(BarrierWait);
        }
    }

    [Fact]
    public async Task CancellationAcceptedDuringUnregistrationStillInterruptsTheCommittedTurn()
    {
        var terminal = new SteeringTestTerminal(["work"]);
        var main = Provider((_, _, _) =>
        {
            terminal.OnUnregister = terminal.CancelTurn;
            return StreamOf(Say("saved just before Ctrl+C"));
        });
        await using var repl = await CreateReplAsync(main, terminal);
        await repl.RunAsync().WaitAsync(BarrierWait);
        Assert.Contains("Turn canceled.", terminal.Errors);
        Assert.False(Assert.Single(repl.ReadTurns().Turns).Complete);
    }
}
