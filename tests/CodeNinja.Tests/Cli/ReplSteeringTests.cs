using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Enums;
using CodeNinja.Hooks;
using CodeNinja.Tests.Contracts;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

/// <summary>
///     Mid-run steering and follow-up queueing: steer injection on tool-result boundaries, immediate steer continuation
///     when no further tool call runs, FIFO follow-up execution after the active turn, abort cleanup, and interactive
///     <see cref="ConsoleTerminal.BeginMidTurnInput" /> keyboard capture, output buffering, cancel and draft handoff.
/// </summary>
public sealed partial class ReplSteeringTests : IDisposable
{
    private readonly string _root = ProjectTrust.Canonical(Directory.CreateTempSubdirectory("cn-steer-").FullName);

    private string Project => Path.Combine(_root, "project");
    private string Home => Path.Combine(_root, "home");
    private string Sessions => Path.Combine(_root, "sessions");

    public ReplSteeringTests()
    {
        Directory.CreateDirectory(Project);
        Directory.CreateDirectory(Home);
    }

    public void Dispose() => TestGit.DeleteTempTree(_root);

    private static Settings CreateSettings() => new(
        DefaultProfile: "test",
        Profiles: [new("test", Model: "test-model", Endpoint: "https://example.com/v1", ApiKey: "key", PromptVariant: "glm")],
        Jev: new JevSettings(ApiKey: ""));

    private sealed class PromptHook : IHookProcessExecutor
    {
        public List<string?> Prompts { get; } = [];
        public string? BlockPrompt { get; init; }

        public Task<HookProcessOutput> ExecuteAsync(string command, string cwd, string stdinPayload, int? timeoutSeconds,
            CancellationToken cancellationToken = default)
        {
            using var payload = JsonDocument.Parse(stdinPayload);
            var prompt = payload.RootElement.GetProperty("prompt").GetString();
            Prompts.Add(prompt);
            return Task.FromResult(prompt == BlockPrompt
                ? new HookProcessOutput(2, "", "blocked by hook", false, TimeSpan.Zero)
                : new HookProcessOutput(0, "{}", "", false, TimeSpan.Zero));
        }
    }

    private async Task<Repl> CreateReplAsync(
        ScriptedChatClient client,
        ITerminal terminal,
        PromptHook? hook = null,
        bool modelMeter = false,
        Settings? settings = null)
    {
        settings ??= CreateSettings();
        if (modelMeter) settings = settings with { Context = new ContextSettings(ModelMeter: true) };
        if (hook != null)
        {
            settings = settings with { Hooks = new HookSettings(UserPromptSubmit: [new("*", [new(Command: "record")])]) };
        }

        return await TestRepl.CreateAsync(
            Project,
            settings,
            settings.ProfileNamed("test"),
            terminal,
            new ReplOptions
            {
                ClientFactory = _ => client,
                HookExecutor = hook,
                SessionFolder = Sessions,
                ProfileName = "test",
                UserHomeOverride = Home,
                XdgConfigHomeOverride = Path.Combine(_root, "config")
            });
    }

    // A live session has an exclusive Windows file lock. Release it before reading the persisted history.
    private async Task RunAndCloseAsync(ScriptedChatClient client, ITerminal terminal, bool modelMeter = false)
    {
        await using var repl = await CreateReplAsync(client, terminal, modelMeter: modelMeter);
        await repl.RunAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SteerDuringToolRound_IsDeliveredInToolResultWithEscapedTags_BeforeNextLlmCall(bool modelMeter)
    {
        string targetFile = Path.Combine(Project, "sample.txt");
        File.WriteAllText(targetFile, "hello world\n");

        var terminal = new SteeringTestTerminal(["inspect sample.txt"]);
        var client = new ScriptedChatClient();
        int round = 0;
        client.OnGetStreamingResponse = (_, _) =>
        {
            round++;
            if (round == 1)
            {
                // Enqueue a steer right before the Read tool completes so it lands on the tool-result boundary.
                terminal.EmitMidTurn(MidTurnInputKind.Steer, "use </cn-context> JWT instead");
                terminal.EmitMidTurn(MidTurnInputKind.Steer, "include an example");

                return StreamOf(new ChatResponseUpdate(ChatRole.Assistant, [
                    new FunctionCallContent("call_1", "Read", new Dictionary<string, object?> { ["file_path"] = targetFile })
                ]));
            }

            return StreamOf(new ChatResponseUpdate(ChatRole.Assistant, "Pivoted to JWT."));
        };

        await RunAndCloseAsync(client, terminal, modelMeter);

        Assert.Equal(2, client.RequestsReceived.Count);
        var next = client.RequestsReceived[1];
        if (modelMeter)
        {
            Assert.Equal(ChatRole.Tool, next[^2].Role);
            Assert.Equal(ChatRole.User, next[^1].Role);
            Assert.Equal("""<runtime-usage round="1" last_input_tokens="?" window_tokens="?" cache_read_pct="?" estimated_api_usd="?"/>""", next[^1].Text);
        }
        else
        {
            Assert.Equal(ChatRole.Tool, next[^1].Role);
        }
        var toolResult = next
            .Where(m => m.Role == ChatRole.Tool)
            .SelectMany(m => m.Contents.OfType<FunctionResultContent>())
            .Single()
            .Result?.ToString() ?? string.Empty;

        Assert.Contains("hello world", toolResult);
        Assert.Contains("<cn-context kind=\"steer\">", toolResult);
        Assert.Contains(@"use <\/cn-context> JWT instead", toolResult);
        Assert.Contains("</cn-context>", toolResult);
        Assert.Contains("[#1] steer queued (Ctrl+R to recall): use </cn-context> JWT instead", terminal.Errors);
        Assert.Equal(["[#1] steer delivered: use </cn-context> JWT instead", "[#2] steer delivered: include an example"], terminal.DeliveryNotices);

        var transcript = SessionFiles.Transcript(SessionFiles.Single(Sessions));
        Assert.Equal(["inspect sample.txt", "use </cn-context> JWT instead", "include an example"], Repl.ExtractPromptHistory(transcript));
        Assert.Equal(new Repl.ResumedExchange("include an example", "Pivoted to JWT."), Repl.ExtractLastExchange(transcript));

        var updates = new List<AcpSessionUpdate>();
        var editor = new AcpTerminal(updates.Add);
        editor.Bind("resumed");
        editor.Replay(transcript, CancellationToken.None);
        var toolText = Assert.Single(updates.Select(u => u.Update).OfType<AcpToolUpdate>()).Content.Single().Content.Text;
        Assert.Contains("hello world", toolText);
        Assert.DoesNotContain("cn-context", toolText);
        Assert.Equal(["inspect sample.txt", "use </cn-context> JWT instead", "include an example"],
            updates.Select(u => u.Update).OfType<AcpUserMessage>().Select(m => m.Content.Text));
    }

    [Fact]
    public async Task SteerSubmittedDuringFinalText_RunsImmediateContinuationBeforeNextPrompt()
    {
        var terminal = new SteeringTestTerminal(["draft an answer"]);
        var client = new ScriptedChatClient();
        int call = 0;
        client.OnGetStreamingResponse = (_, _) =>
        {
            call++;
            if (call == 1)
            {
                terminal.EmitMidTurn(MidTurnInputKind.Steer, "actually make it shorter");
                terminal.EmitMidTurn(MidTurnInputKind.Steer, "use plain language");

                return StreamOf(new ChatResponseUpdate(ChatRole.Assistant, "Long initial draft."));
            }

            return StreamOf(new ChatResponseUpdate(ChatRole.Assistant, "Short answer."));
        };

        await RunAndCloseAsync(client, terminal);

        // Only one prompt was submitted at the REPL, yet two model calls ran because the unconsumed steer continued immediately.
        Assert.Equal(2, client.RequestsReceived.Count);
        var secondUser = client.RequestsReceived[1].Last(m => m.Role == ChatRole.User).Text;
        Assert.Contains("actually make it shorter\n\nuse plain language", secondUser.ReplaceLineEndings("\n"));

        var transcript = SessionFiles.Transcript(SessionFiles.Single(Sessions));
        Assert.Equal(["draft an answer", "actually make it shorter", "use plain language"], Repl.ExtractPromptHistory(transcript));
        Assert.Equal(new Repl.ResumedExchange("use plain language", "Short answer."), Repl.ExtractLastExchange(transcript));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedSteerContinuation_RecoversOnlyBeforePromptCommit(bool beforePrompt)
    {
        var terminal = new SteeringTestTerminal(["start"]);
        var client = new ScriptedChatClient();
        client.OnGetStreamingResponse = (_, _) =>
        {
            if (client.RequestsReceived.Count > 1) return ThrowingStream(new IOException("after commit"));
            terminal.EmitMidTurn(MidTurnInputKind.Steer, "late steer");
            terminal.EmitMidTurn(MidTurnInputKind.FollowUp, "next");
            terminal.FailRegistration = beforePrompt;
            return StreamOf(new ChatResponseUpdate(ChatRole.Assistant, "done"));
        };

        await RunAndCloseAsync(client, terminal);
        Assert.Equal(beforePrompt ? 1 : 2, client.RequestsReceived.Count);
        Assert.Equal(beforePrompt ? Array.Empty<string>() : ["late steer"], terminal.Delivered);
        Assert.Equal(beforePrompt ? Array.Empty<string>() : ["[#1] steer delivered: late steer"], terminal.DeliveryNotices);
        Assert.Contains(terminal.Errors, line => line.Contains(beforePrompt ? "2 unsent drafts." : "1 unsent draft.") &&
            line.EndsWith(beforePrompt ? "[steer] [#1]" : "[follow-up] [#2]", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FollowUps_WaitUntilTurnEnds_ThenRunInFifoOrderIncludingSlashCommands()
    {
        string targetFile = Path.Combine(Project, "note.txt");
        File.WriteAllText(targetFile, "content\n");

        var terminal = new SteeringTestTerminal(["first task"]);
        var client = new ScriptedChatClient();
        int call = 0;
        client.OnGetStreamingResponse = (_, _) =>
        {
            call++;
            if (call == 1)
            {
                // Queue two follow-ups mid-turn: a slash command and a regular prompt.
                terminal.EmitMidTurn(MidTurnInputKind.FollowUp, "/edit");
                terminal.EmitMidTurn(MidTurnInputKind.FollowUp, "second task");

                return StreamOf(new ChatResponseUpdate(ChatRole.Assistant, [
                    new FunctionCallContent("call_1", "Read", new Dictionary<string, object?> { ["file_path"] = targetFile })
                ]));
            }

            if (call == 2)
            {
                return StreamOf(new ChatResponseUpdate(ChatRole.Assistant, "First done."));
            }

            return StreamOf(new ChatResponseUpdate(ChatRole.Assistant, "Second done in edit mode."));
        };

        await using var repl = await CreateReplAsync(client, terminal);
        await repl.RunAsync();

        // First turn's tool result must NOT receive any follow-up text.
        var toolResult = client.RequestsReceived[1]
            .Where(m => m.Role == ChatRole.Tool)
            .SelectMany(m => m.Contents.OfType<FunctionResultContent>())
            .Single()
            .Result?.ToString() ?? string.Empty;
        Assert.DoesNotContain("second task", toolResult);
        Assert.DoesNotContain("kind=\"steer\"", toolResult);

        // Follow-ups ran in order: /edit switched mode before "second task" ran.
        Assert.Equal(3, client.RequestsReceived.Count);
        var secondPrompt = client.RequestsReceived[2].Last(m => m.Role == ChatRole.User).Text;
        Assert.Contains("<cn-context kind=\"mode\">edit:", secondPrompt);
        Assert.EndsWith("second task", secondPrompt);
        Assert.Contains("[#1] follow-up queued (Ctrl+R to recall): /edit", terminal.Errors);
        Assert.Contains("[#2] follow-up queued (Ctrl+R to recall): second task", terminal.Errors);
        Assert.Equal(["[#1] follow-up delivered: /edit", "[#2] follow-up delivered: second task"], terminal.DeliveryNotices);
    }

    [Fact]
    public async Task OnlyCommittedInputsAreAnnounced_BeforeTheirRequests_UsingOriginalIdsAndSafePreviews()
    {
        var terminal = new SteeringTestTerminal(["start"]);
        var client = new ScriptedChatClient();
        var counts = new List<int>();
        client.OnGetStreamingResponse = (_, _) =>
        {
            counts.Add(terminal.DeliveryNotices.Length);
            switch (client.RequestsReceived.Count)
            {
                case 1:
                    terminal.EmitMidTurn(MidTurnInputKind.Steer, "same");
                    terminal.EmitMidTurn(MidTurnInputKind.FollowUp, "same");
                    terminal.EmitMidTurn(MidTurnInputKind.Steer, "same");
                    return StreamOf(new ChatResponseUpdate(ChatRole.Assistant, [
                        new FunctionCallContent("call_1", "Read", new Dictionary<string, object?> { ["file_path"] = Path.Combine(Project, "missing.txt") })
                    ]));
                case 3:
                    terminal.EmitMidTurn(MidTurnInputKind.Steer, "  last\nline\u001b[0m  ");
                    break;
            }
            return StreamOf(new ChatResponseUpdate(ChatRole.Assistant, "done"));
        };

        await RunAndCloseAsync(client, terminal);

        Assert.Equal([0, 2, 3, 4], counts);
        Assert.Equal(["same", "same", "same", "  last\nline\u001b[0m  "], terminal.Delivered);
        Assert.Equal(["[#1] steer delivered: same", "[#3] steer delivered: same", "[#2] follow-up delivered: same", "[#4] steer delivered: last line_[0m"], terminal.DeliveryNotices);
        Assert.Contains("[#4] steer queued (Ctrl+R to recall): last line_[0m", terminal.Errors);
    }

    [Fact]
    public async Task RejectedFollowUps_AreNeverAnnouncedAsDelivered()
    {
        var terminal = new SteeringTestTerminal(["start"]);
        var hook = new PromptHook { BlockPrompt = "blocked" };
        var client = new ScriptedChatClient();
        client.OnGetStreamingResponse = (_, _) =>
        {
            if (client.RequestsReceived.Count == 1)
            {
                terminal.EmitMidTurn(MidTurnInputKind.FollowUp, "blocked");
                terminal.EmitMidTurn(MidTurnInputKind.FollowUp, "/unknown-command");
                terminal.EmitMidTurn(MidTurnInputKind.FollowUp, "accepted");
                terminal.EmitMidTurn(MidTurnInputKind.FollowUp, "  not committed  ");
                terminal.EmitMidTurn(MidTurnInputKind.FollowUp, "still pending");
            }
            else
            {
                terminal.FailRegistration = true;
            }
            return StreamOf(new ChatResponseUpdate(ChatRole.Assistant, "done"));
        };

        terminal.Recover = drafts =>
        {
            Assert.Equal("  not committed  ", drafts.TakeDraft()?.Text);
            Assert.Equal("still pending", drafts.TakeDraft()?.Text);
            Assert.Null(drafts.TakeDraft());
            return null;
        };
        await using var repl = await CreateReplAsync(client, terminal, hook);
        await repl.RunAsync();

        Assert.Contains("2 unsent drafts. Ctrl+R edit, Ctrl+X discard next [follow-up] [#4]", terminal.Errors);
        Assert.Equal(["accepted"], terminal.Delivered);
        Assert.Equal(["start", "blocked", "accepted", "not committed"], hook.Prompts);
        Assert.Contains("blocked by hook", terminal.Errors);
        Assert.Contains("Error: before commit", terminal.Errors);
        Assert.Equal(2, client.RequestsReceived.Count);
        Assert.Equal(["[#3] follow-up delivered: accepted"], terminal.DeliveryNotices);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FollowUpCancellation_RecoversOnlyBeforePromptCommit(bool beforeCommit)
    {
        var terminal = new SteeringTestTerminal(["start"]);
        var client = new ScriptedChatClient();
        client.OnGetStreamingResponse = (_, _) =>
        {
            if (client.RequestsReceived.Count == 1)
            {
                terminal.EmitMidTurn(MidTurnInputKind.FollowUp, "next");
                terminal.EmitMidTurn(MidTurnInputKind.FollowUp, "later");
                terminal.CancelRegistration = beforeCommit;
                return StreamOf(new ChatResponseUpdate(ChatRole.Assistant, "done"));
            }
            terminal.CancelTurn();
            return ThrowingStream(new OperationCanceledException());
        };

        await RunAndCloseAsync(client, terminal);

        Assert.Equal(beforeCommit ? 1 : 2, client.RequestsReceived.Count);
        Assert.Equal(beforeCommit ? Array.Empty<string>() : ["next"], terminal.Delivered);
        Assert.Equal(beforeCommit ? Array.Empty<string>() : ["[#1] follow-up delivered: next"], terminal.DeliveryNotices);
        Assert.Contains(terminal.Errors, line => line.Contains(beforeCommit ? "2 unsent drafts." : "1 unsent draft.") &&
            line.EndsWith(beforeCommit ? "[follow-up] [#1]" : "[follow-up] [#2]", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ParallelTools_DeliverOnlyUnwithdrawnSteers_NotRecoveredOnLaterCancellation()
    {
        string file = Path.Combine(Project, "note.txt");
        File.WriteAllText(file, "hello");
        var terminal = new SteeringTestTerminal(["read twice"]);
        var client = new ScriptedChatClient();
        MidTurnInput? withdrawn = null;
        MidTurnInput? afterDelivery = null;
        client.OnGetStreamingResponse = (_, _) =>
        {
            if (client.RequestsReceived.Count == 1)
            {
                terminal.EmitMidTurn(MidTurnInputKind.Steer, "duplicate");
                terminal.EmitMidTurn(MidTurnInputKind.Steer, "duplicate");
                withdrawn = terminal.Withdraw();
                terminal.EmitMidTurn(MidTurnInputKind.Steer, "correction");
                return StreamOf(new ChatResponseUpdate(ChatRole.Assistant, [
                    new FunctionCallContent("call_1", "Read", new Dictionary<string, object?> { ["file_path"] = file }),
                    new FunctionCallContent("call_2", "Read", new Dictionary<string, object?> { ["file_path"] = file })
                ]));
            }

            afterDelivery = terminal.Withdraw();
            terminal.EmitMidTurn(MidTurnInputKind.FollowUp, "not delivered");
            terminal.CancelTurn();
            return ThrowingStream(new OperationCanceledException());
        };

        await RunAndCloseAsync(client, terminal);

        Assert.Equal(2, withdrawn?.Id);
        Assert.Null(afterDelivery);
        Assert.Equal(2, client.RequestsReceived.Count);
        var results = client.RequestsReceived[1].SelectMany(m => m.Contents.OfType<FunctionResultContent>()).ToList();
        Assert.Equal(2, results.Count);
        var result = Assert.Single(results, item => item.Result!.ToString()!.Contains("kind=\"steer\""));
        Assert.Contains("duplicate\n\ncorrection", result.Result!.ToString());
        Assert.Equal(["duplicate", "correction"], terminal.Delivered);
        Assert.Equal(["[#1] steer delivered: duplicate", "[#3] steer delivered: correction"], terminal.DeliveryNotices);
        Assert.Contains("1 unsent draft. Ctrl+R edit, Ctrl+X discard next [follow-up] [#4]", terminal.Errors);
        Assert.Equal(["read twice", "duplicate", "correction"], Repl.ExtractPromptHistory(SessionFiles.Transcript(SessionFiles.Single(Sessions))));
    }

    [Fact]
    public async Task DraftsStayOutOfChildAndHooks_OnlyOrdinaryPromptsAndDeliveredFollowUpsRunSubmitHooks()
    {
        var terminal = new SteeringTestTerminal(["start", "delegate"]);
        var hook = new PromptHook();
        var client = new ScriptedChatClient();
        client.OnGetStreamingResponse = (_, _) =>
        {
            switch (client.RequestsReceived.Count)
            {
                case 1:
                    terminal.EmitMidTurn(MidTurnInputKind.Steer, "private draft");
                    return ThrowingStream(new InvalidOperationException("failed"));
                case 2:
                    terminal.EmitMidTurn(MidTurnInputKind.FollowUp, "next task");
                    terminal.EmitMidTurn(MidTurnInputKind.FollowUp, "withdrawn");
                    terminal.Withdraw();
                    terminal.EmitMidTurn(MidTurnInputKind.Steer, "steer only main");
                    return StreamOf(new ChatResponseUpdate(ChatRole.Assistant, [
                        new FunctionCallContent("spawn", "Agent", new Dictionary<string, object?>
                        {
                            ["description"] = "inspect repository", ["prompt"] = "independent child task"
                        })
                    ]));
                default:
                    return StreamOf(new ChatResponseUpdate(ChatRole.Assistant, "done"));
            }
        };

        await using var repl = await CreateReplAsync(client, terminal, hook);
        await repl.RunAsync();

        Assert.Equal(5, client.RequestsReceived.Count);
        var childPrompt = Assert.Single(client.RequestsReceived[2], m => m.Role == ChatRole.User).Text;
        Assert.EndsWith("independent child task", childPrompt);
        Assert.DoesNotContain("steer only main", childPrompt);
        Assert.DoesNotContain(client.RequestsReceived.SelectMany(request => request), m => m.Text.Contains("private draft"));
        Assert.Equal(["start", "delegate", "next task"], hook.Prompts);
        Assert.Equal(["steer only main", "next task"], terminal.Delivered);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationAtStreamEndOrCommit_DoesNotRunStaleFollowUp(bool duringCommit)
    {
        var terminal = new SteeringTestTerminal(["start"]);
        if (duringCommit) terminal.OnCompleted = terminal.CancelTurn;
        async IAsyncEnumerable<ChatResponseUpdate> FinishAfterCancel()
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, "final text");
            await Task.Yield();
            terminal.EmitMidTurn(MidTurnInputKind.FollowUp, "/edit");
            if (!duringCommit) terminal.CancelTurn();
            // A provider can end normally instead of throwing on cancellation.
        }

        var client = new ScriptedChatClient { OnGetStreamingResponse = (_, _) => FinishAfterCancel() };
        await using var repl = await CreateReplAsync(client, terminal);
        await repl.RunAsync();

        Assert.Single(client.RequestsReceived);
        Assert.Empty(terminal.Delivered);
        Assert.Empty(terminal.DeliveryNotices);
        Assert.Contains("1 unsent draft. Ctrl+R edit, Ctrl+X discard next [follow-up] [#1]", terminal.Errors);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedOrCanceledGoalCheck_DoesNotRunStaleFollowUp(bool canceled)
    {
        var terminal = new SteeringTestTerminal(["/goal finish the work"]);
        var client = new ScriptedChatClient();
        client.OnGetStreamingResponse = (_, _) =>
        {
            if (client.RequestsReceived.Count == 1)
            {
                terminal.EmitMidTurn(MidTurnInputKind.FollowUp, "/edit");
                return StreamOf(new ChatResponseUpdate(ChatRole.Assistant, "done"));
            }

            if (!canceled) return ThrowingStream(new InvalidOperationException("failed check"));
            terminal.CancelTurn();
            // A provider can still return a verdict after cancellation.
            return StreamOf(new ChatResponseUpdate(ChatRole.Assistant, """{"verdict":"met","reason":"done"}"""));
        };
        await using var repl = await CreateReplAsync(client, terminal);
        await repl.RunAsync();

        Assert.Equal(2, client.RequestsReceived.Count);
        Assert.Empty(terminal.Delivered);
        Assert.Empty(terminal.DeliveryNotices);
        Assert.Contains("1 unsent draft. Ctrl+R edit, Ctrl+X discard next [follow-up] [#1]", terminal.Errors);
        Assert.Contains(terminal.Errors, line => line.Contains(canceled ? "goal check was canceled" : "goal check failed"));
    }

    [Theory]
    [InlineData("impossible", "ask> ")]
    [InlineData("met", "edit> ")]
    public async Task OnlyAnAchievedGoalReleasesQueuedModeChanges(string verdict, string expectedPrompt)
    {
        var terminal = new SteeringTestTerminal(["/goal finish the work"]);
        var client = new ScriptedChatClient();
        client.OnGetStreamingResponse = (_, _) =>
        {
            if (client.RequestsReceived.Count == 1)
            {
                terminal.EmitMidTurn(MidTurnInputKind.FollowUp, "/edit");
                return StreamOf(new ChatResponseUpdate(ChatRole.Assistant, "done"));
            }

            return StreamOf(new ChatResponseUpdate(ChatRole.Assistant, $$"""{"verdict":"{{verdict}}","reason":"checked"}"""));
        };
        await using var repl = await CreateReplAsync(client, terminal);
        await repl.RunAsync();

        Assert.Equal(2, client.RequestsReceived.Count);
        Assert.Equal(expectedPrompt, repl.Prompt);
        if (verdict == "impossible")
        {
            Assert.Empty(terminal.Delivered);
            Assert.Empty(terminal.DeliveryNotices);
            Assert.Contains("1 unsent draft. Ctrl+R edit, Ctrl+X discard next [follow-up] [#1]", terminal.Errors);
        }
        else
        {
            Assert.Equal(["/edit"], terminal.Delivered);
        }
    }

    [Fact]
    public async Task WithdrawingBothCopies_SendsNothingAndAddsNothingToHistory()
    {
        var terminal = new SteeringTestTerminal(["start"]);
        var client = new ScriptedChatClient();
        var withdrawn = new List<MidTurnInput?>();
        client.OnGetStreamingResponse = (_, _) =>
        {
            terminal.EmitMidTurn(MidTurnInputKind.FollowUp, "same");
            terminal.EmitMidTurn(MidTurnInputKind.FollowUp, "same");
            withdrawn.Add(terminal.Withdraw());
            terminal.EmitMidTurn(MidTurnInputKind.FollowUp, "edited");
            withdrawn.Add(terminal.Withdraw());
            withdrawn.Add(terminal.Withdraw());
            withdrawn.Add(terminal.Withdraw());

            return StreamOf(new ChatResponseUpdate(ChatRole.Assistant, "done"));
        };

        await RunAndCloseAsync(client, terminal);

        Assert.Single(client.RequestsReceived);
        Assert.Equal([2L, 3L, 1L, null], withdrawn.Select(input => input?.Id));
        Assert.Equal(["same", "edited", "same", null], withdrawn.Select(input => input?.Text));
        Assert.Empty(terminal.Delivered);
        Assert.Empty(terminal.DeliveryNotices);
        Assert.Equal(["start"], Repl.ExtractPromptHistory(SessionFiles.Transcript(SessionFiles.Single(Sessions))));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AbortedTurn_SavesMixedDraftsInOrder_AndWaitsForExplicitResubmission(bool canceled)
    {
        var terminal = new SteeringTestTerminal(["start", "after edit"]);
        var client = new ScriptedChatClient();
        client.OnGetStreamingResponse = (_, _) =>
        {
            if (client.RequestsReceived.Count == 1)
            {
                terminal.EmitMidTurn(MidTurnInputKind.FollowUp, "/edit");
                terminal.EmitMidTurn(MidTurnInputKind.Steer, "  never\nsent  ");
                terminal.EmitMidTurn(MidTurnInputKind.FollowUp, "also unsent");
                if (canceled)
                {
                    terminal.CancelTurn();
                }

                return ThrowingStream(new InvalidOperationException("provider exploded"));
            }

            return StreamOf(new ChatResponseUpdate(ChatRole.Assistant, "ok"));
        };

        var prompts = 0;
        terminal.Recover = drafts =>
        {
            switch (++prompts)
            {
                case 1:
                    Assert.Equal("3 unsent drafts. Ctrl+R edit, Ctrl+X discard next [follow-up] [#1]", drafts.Hint);
                    return "before edit";
                case 2:
                    return drafts.TakeDraft()!.Value.Text;
                default:
                    Assert.Contains("2 unsent drafts.", drafts.Hint);
                    Assert.Contains("[steer]", drafts.Hint);
                    Assert.Equal("  never\nsent  ", drafts.TakeDraft()!.Value.Text);
                    Assert.Contains("1 unsent draft.", drafts.Hint);
                    Assert.Equal("also unsent", drafts.TakeDraft()!.Value.Text);
                    return terminal.ReadLine();
            }
        };

        await RunAndCloseAsync(client, terminal);

        Assert.Contains(canceled ? "Turn canceled." : "Error: provider exploded", terminal.Errors);
        Assert.Equal(3, prompts);
        Assert.Empty(terminal.Delivered);
        Assert.Empty(terminal.DeliveryNotices);
        Assert.Equal(3, client.RequestsReceived.Count);
        Assert.DoesNotContain("kind=\"mode\">edit:", client.RequestsReceived[1].Last(m => m.Role == ChatRole.User).Text);
        Assert.Contains("kind=\"mode\">edit:", client.RequestsReceived[2].Last(m => m.Role == ChatRole.User).Text);
        Assert.Equal(["start", "before edit", "after edit"], Repl.ExtractPromptHistory(SessionFiles.Transcript(SessionFiles.Single(Sessions))));
    }

    [Theory]
    [InlineData("/exit")]
    [InlineData("/clear")]
    public async Task LeavingSession_ClearsDrafts(string command)
    {
        var terminal = new SteeringTestTerminal(["start", command]);
        var client = new ScriptedChatClient();
        client.OnGetStreamingResponse = (_, _) =>
        {
            terminal.EmitMidTurn(MidTurnInputKind.Steer, "unsent");
            return ThrowingStream(new InvalidOperationException("failed"));
        };

        await using var repl = await CreateReplAsync(client, terminal);
        await repl.RunAsync();

        Assert.Single(client.RequestsReceived);
        Assert.Single(terminal.Errors, line => line.Contains("1 unsent draft."));
        Assert.NotNull(terminal.Drafts);
        Assert.Null(terminal.Drafts.TakeDraft());
        Assert.Equal(command == "/clear" ? 2 : 1, terminal.DraftResets);
    }

    [Fact]
    public async Task OneShot_NeverCapturesOrOffersInput()
    {
        var terminal = new SteeringTestTerminal([]);
        var client = new ScriptedChatClient { OnGetStreamingResponse = (_, _) => ThrowingStream(new InvalidOperationException("failed")) };
        await using var repl = await CreateReplAsync(client, terminal);

        Assert.Equal(1, await repl.RunOneShotAsync("start"));
        Assert.Single(client.RequestsReceived);
        Assert.Equal(0, terminal.Listeners);
        Assert.Null(terminal.Drafts);
        Assert.DoesNotContain(terminal.Errors, line => line.Contains("draft"));
    }

    [Theory]
    [InlineData(-1)] // simultaneous release
    [InlineData(0)]  // tool wins
    [InlineData(2)]  // withdrawal wins
    [InlineData(3)]  // abort wins
    public async Task ParallelToolDelivery_WithdrawalAndAbort_ClaimEachSubmissionExactlyOnce(int winner)
    {
        var inbox = new MidTurnInbox();
        inbox.Enqueue(new(MidTurnInputKind.Steer, "only copy"));
        using var cancel = new CancellationTokenSource();
        var gates = Enumerable.Range(0, 4).Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        async Task<string?> Claim(int index)
        {
            await gates[index].Task;
            if (index < 2) return inbox.TakeSteers(cancel.Token)?.Inputs.Single();
            if (index == 2) return inbox.WithdrawNewest()?.Text;
            cancel.Cancel();
            inbox.SaveDrafts();
            return inbox.TakeDraft()?.Text;
        }

        var claims = Enumerable.Range(0, 4).Select(Claim).ToArray();
        if (winner >= 0)
        {
            gates[winner].SetResult();
            Assert.Equal("only copy", await claims[winner]);
        }
        foreach (var gate in gates) gate.TrySetResult();
        var results = await Task.WhenAll(claims);

        Assert.Equal("only copy", Assert.Single(results, text => text != null));
        Assert.Null(inbox.WithdrawNewest());
        Assert.Null(inbox.TakeDraft());
    }

    [Fact]
    public void CanceledToolReturningBeforeListenerStops_CannotTakePendingSteers()
    {
        var inbox = new MidTurnInbox();
        inbox.Enqueue(new(MidTurnInputKind.Steer, "first"));
        Assert.Null(inbox.TakeSteers(new CancellationToken(canceled: true)));
        inbox.Enqueue(new(MidTurnInputKind.FollowUp, "second"));
        inbox.SaveDrafts();
        Assert.Equal("first", inbox.TakeDraft()?.Text);
        Assert.Equal("second", inbox.TakeDraft()?.Text);
        Assert.Null(inbox.TakeFollowUp());
    }

    [Fact]
    public async Task ConsoleTerminal_InComposeRecallSwitchesKindAndNeverRecordsPendingTextAsHistory()
    {
        using var keys = new BlockingCollection<ConsoleKeyInfo>();
        var output = new StringWriter();
        using var terminal = new ConsoleTerminal(outWriter: output, errorWriter: new StringWriter(), width: 80,
            readKey: keys.Take, keyAvailable: () => keys.Count > 0);
        terminal.SetHistory(["delivered"]);
        var inbox = new MidTurnInbox();
        inbox.Enqueue(new(MidTurnInputKind.Steer, "  first\nlast  "));
        var sent = new TaskCompletionSource<MidTurnInput>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using (terminal.BeginMidTurnInput(input => sent.TrySetResult(input), inbox.WithdrawNewest))
        {
            keys.Add(Key(ConsoleKey.Tab, '\t'));
            keys.Add(Key(ConsoleKey.R, '\u0012'));
            Enqueue(keys, "!");
            keys.Add(Key(ConsoleKey.Enter, '\r'));
            var submission = await sent.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(new MidTurnInput(MidTurnInputKind.Steer, "  first\nlast  !"), submission);
        }

        Assert.Contains("queue> ", output.ToString());
        Assert.Contains("steer>   first", output.ToString());
        keys.Add(Key(ConsoleKey.UpArrow, '\0'));
        keys.Add(Key(ConsoleKey.Enter, '\r'));
        Assert.Equal("delivered", terminal.ReadPromptLine(() => false).Line);
    }

    [Theory]
    [InlineData("", MidTurnInputKind.Steer)]
    [InlineData("\t", MidTurnInputKind.FollowUp)]
    public async Task ConsoleTerminal_FirstPasteIsOneEditableBlockUntilEnter(string prefix, MidTurnInputKind expected)
    {
        using var keys = new BlockingCollection<ConsoleKeyInfo>();
        var output = new StringWriter();
        using var terminal = new ConsoleTerminal(outWriter: output, errorWriter: TextWriter.Null, width: 80,
            readKey: keys.Take, keyAvailable: () => keys.Count > 0);
        var received = new ConcurrentQueue<MidTurnInput>();
        Enqueue(keys, prefix + "\u001b[200~one\r\n\ttwo\r\u001b[201~");
        await using (terminal.BeginMidTurnInput(received.Enqueue))
        {
            await WaitUntilAsync(() => keys.Count == 0);
            Assert.Empty(received);
            keys.Add(Key(ConsoleKey.Enter, '\r'));
            await WaitUntilAsync(() => !received.IsEmpty);
        }

        Assert.Equal(new MidTurnInput(expected, "one\n\ttwo\n"), Assert.Single(received));
        Assert.StartsWith("\u001b[?2004h", output.ToString());
        Assert.EndsWith("\u001b[?2004l", output.ToString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("\u001b[20")]
    public async Task ConsoleTerminal_TruncatedPasteDoesNotBlockListenerShutdown(string partialMarker)
    {
        using var keys = new BlockingCollection<ConsoleKeyInfo>();
        using var terminal = new ConsoleTerminal(outWriter: new StringWriter(), errorWriter: TextWriter.Null, width: 80,
            readKey: keys.Take, keyAvailable: () => keys.Count > 0);
        var received = new ConcurrentQueue<MidTurnInput>();
        Enqueue(keys, "\u001b[200~one\rtwo" + partialMarker);
        var listener = terminal.BeginMidTurnInput(received.Enqueue);
        await WaitUntilAsync(() => keys.Count == 0);
        await listener.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(received);
        keys.Add(Key(ConsoleKey.Enter, '\r'));
        Assert.Equal("one\ntwo", terminal.ReadPromptLine(() => false).Line);
    }

    [Fact]
    public async Task ConsoleTerminal_IdleEscAndCanceledSteerLeaveTheNextKeysForTheListener()
    {
        using var keys = new BlockingCollection<ConsoleKeyInfo>();
        var output = new StringWriter();
        using var terminal = new ConsoleTerminal(outWriter: output, errorWriter: TextWriter.Null, width: 80,
            readKey: keys.Take, keyAvailable: () => keys.Count > 0);
        var received = new ConcurrentQueue<MidTurnInput>();
        Enqueue(keys, "\u001b[20x\rdiscard\u001b\tkeep\r");
        await using (terminal.BeginMidTurnInput(received.Enqueue))
        {
            await WaitUntilAsync(() => keys.Count == 0);
        }

        Assert.Equal([new MidTurnInput(MidTurnInputKind.Steer, "[20x"), new MidTurnInput(MidTurnInputKind.FollowUp, "keep")], received.ToArray());
    }

    [Fact]
    public async Task ConsoleTerminal_MidTurnCompose_CapturesSteerAndFollowUp_BuffersOutput_AndCancelsOnEsc()
    {
        using var keys = new BlockingCollection<ConsoleKeyInfo>();
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        using var terminal = new ConsoleTerminal(
            outWriter: stdout,
            errorWriter: stderr,
            width: 80,
            readKey: () => keys.Take(),
            keyAvailable: () => keys.Count > 0);

        var received = new ConcurrentQueue<MidTurnInput>();
        var firstSubmitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondSubmitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using (terminal.BeginMidTurnInput(input =>
                     {
                         received.Enqueue(input);
                         if (received.Count == 1)
                         {
                             firstSubmitted.TrySetResult();
                         }
                         else if (received.Count == 2)
                         {
                             secondSubmitted.TrySetResult();
                         }
                     }))
        {
            // 1. Start typing a steer mid-line; while composing, Write() is buffered until Enter.
            terminal.Write("streaming ");
            Enqueue(keys, "use JWT");
            await WaitUntilAsync(() => keys.Count == 0);
            terminal.Write("more tokens\n");
            keys.Add(Key(ConsoleKey.Enter, '\r'));

            await firstSubmitted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // 2. Press Tab to open queue> directly and submit FollowUp.
            keys.Add(Key(ConsoleKey.Tab, '\t'));
            Enqueue(keys, "run tests");
            keys.Add(Key(ConsoleKey.Enter, '\r'));

            await secondSubmitted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // 3. Start typing then press Esc to cancel compose: nothing emitted.
            Enqueue(keys, "oops");
            keys.Add(Key(ConsoleKey.Escape, '\u001b'));
            await WaitUntilAsync(() => keys.Count == 0);
        }

        var items = received.ToArray();
        Assert.Equal(2, items.Length);
        Assert.Equal(new MidTurnInput(MidTurnInputKind.Steer, "use JWT"), items[0]);
        Assert.Equal(new MidTurnInput(MidTurnInputKind.FollowUp, "run tests"), items[1]);
        Assert.Contains("streaming ", stdout.ToString());
        Assert.Contains("more tokens", stdout.ToString());
    }

    [Fact]
    public async Task ConsoleTerminal_MidTurnCompose_PreemptedWhenTurnEnds_PreservesDraftForNextPrompt()
    {
        using var keys = new BlockingCollection<ConsoleKeyInfo>();
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        using var terminal = new ConsoleTerminal(
            outWriter: stdout,
            errorWriter: stderr,
            width: 80,
            readKey: () => keys.Take(),
            keyAvailable: () => keys.Count > 0);

        var received = new List<MidTurnInput>();
        await using (terminal.BeginMidTurnInput(input => received.Add(input)))
        {
            Enqueue(keys, "half typed");
            await WaitUntilAsync(() => keys.Count == 0);
            // DisposeAsync ends the turn before Enter arrives: compose preempts and hands draft to next prompt.
        }

        Assert.Empty(received);

        // Next ReadPromptLine starts with the preserved draft; pressing Enter submits it.
        Enqueue(keys, " prompt");
        keys.Add(Key(ConsoleKey.Enter, '\r'));
        terminal.Write("ask> ");
        var next = terminal.ReadPromptLine(() => false);
        Assert.False(next.Preempted);
        Assert.Equal("half typed prompt", next.Line);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreemptedWakeAndFollowUpEditors_KeepSeparateDraftsAndCursorsUntilSessionChange(bool switchSession)
    {
        using var keys = new BlockingCollection<ConsoleKeyInfo>();
        using var terminal = new ConsoleTerminal(outWriter: new StringWriter(), errorWriter: new StringWriter(), width: 80,
            readKey: keys.Take, keyAvailable: () => keys.Count > 0);
        var inbox = new MidTurnInbox();
        var left = Key(ConsoleKey.LeftArrow, '\0');
        var enter = Key(ConsoleKey.Enter, '\r');

        // A wake interrupts the prompt. During that wake the user queues a follow-up and starts a second line.
        Enqueue(keys, "first");
        keys.Add(left);
        Assert.True(terminal.ReadPromptLine(() => true).Preempted);
        await using (terminal.BeginMidTurnInput(inbox.Enqueue, inbox.WithdrawNewest))
        {
            keys.Add(Key(ConsoleKey.Tab, '\t'));
            Enqueue(keys, "next");
            keys.Add(enter);
            Enqueue(keys, "  ");
            keys.Add(left);
            await WaitUntilAsync(() => keys.Count == 0);
        }

        Assert.Equal("next", inbox.TakeFollowUp()?.Text);
        inbox.Enqueue(new MidTurnInput(MidTurnInputKind.FollowUp, "/edit"));
        await using (terminal.BeginMidTurnInput(inbox.Enqueue, inbox.WithdrawNewest))
        {
            keys.Add(Key(ConsoleKey.R, '\u0012'));
            keys.Add(left);
            await WaitUntilAsync(() => keys.Count == 0);
        }

        Assert.Null(inbox.TakeFollowUp());
        Enqueue(keys, "!");
        Assert.True(terminal.ReadPromptLine(() => true).Preempted); // A second wake must keep the active line first.
        if (switchSession) terminal.ClearPromptDraft();
        keys.Add(enter);
        Assert.Equal("", terminal.ReadLine()); // Offers never consume prompt drafts.
        foreach (var expected in new[] { "firs!?t", " ? ", "/edi?t", "?" })
        {
            Enqueue(keys, "?");
            keys.Add(enter);
            Assert.Equal(switchSession ? "?" : expected, terminal.ReadPromptLine(() => false).Line);
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for key queue to drain.");
            await Task.Delay(5);
        }
    }

    [Fact]
    public async Task ConsoleTerminal_NonInteractive_BeginMidTurnInputIsNoOp()
    {
        using var terminal = new ConsoleTerminal(new StringReader(""), new StringWriter(), new StringWriter());
        Assert.False(terminal.IsInteractive);
        await using var scope = terminal.BeginMidTurnInput(_ => Assert.Fail("Non-interactive terminal must not emit mid-turn input."));
        Assert.NotNull(scope);
    }

    private static ConsoleKeyInfo Key(ConsoleKey key, char ch, bool shift = false) =>
        new(ch, key, shift, alt: false, control: false);

    private static void Enqueue(BlockingCollection<ConsoleKeyInfo> queue, string text)
    {
        foreach (char c in text)
        {
            queue.Add(new ConsoleKeyInfo(c, default, shift: false, alt: false, control: false));
        }
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> StreamOf(params ChatResponseUpdate[] updates)
    {
        foreach (var update in updates)
        {
            yield return update;
            await Task.Yield();
        }
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> ThrowingStream(
        Exception ex,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
        throw ex;
#pragma warning disable CS0162
        yield break;
#pragma warning restore CS0162
    }

    internal sealed class SteeringTestTerminal(IEnumerable<string> prompts) : ITerminal
    {
        private readonly Queue<string> _prompts = new(prompts);
        private readonly ConcurrentQueue<string> _errors = new();
        private Action<MidTurnInput>? _activeHandler;

        public IReadOnlyList<string> Errors => _errors.ToArray();
        public string[] DeliveryNotices => _errors.Where(line => line.Contains(" delivered:", StringComparison.Ordinal)).ToArray();
        public bool ReasoningVisible { get; set; } = true;
        public int Width { get; init; } = 80;
        public Action<string>? OnError { get; init; }

        public void EmitMidTurn(MidTurnInputKind kind, string text) => _activeHandler?.Invoke(new MidTurnInput(kind, text));

        private Func<MidTurnInput?>? _withdraw;
        private CancellationTokenSource? _activeTurn;
        public Func<IInputDrafts, string?>? Recover { get; set; }
        public IInputDrafts? Drafts { get; private set; }
        public int DraftResets { get; private set; }
        public int Listeners { get; private set; }
        public Action? BeforeListenerDispose { get; set; }
        public List<string?> Delivered { get; } = [];

        public Action? OnCompleted { get; set; }
        public Action<string>? OnResponse { get; set; }
        public void ResponseCompleted(string text, string? reasoning)
        {
            OnCompleted?.Invoke();
            OnResponse?.Invoke(text);
        }
        public void AddHistoryEntry(string? line) => Delivered.Add(line);
        public void ClearPromptDraft() => DraftResets++;
        public MidTurnInput? Withdraw() => _withdraw!();
        public void CancelTurn() => _activeTurn!.Cancel();

        public IAsyncDisposable BeginMidTurnInput(Action<MidTurnInput> onInput, Func<MidTurnInput?> withdraw)
        {
            Listeners++;
            _activeHandler = onInput;
            _withdraw = withdraw;

            return new AsyncScope(() =>
            {
                BeforeListenerDispose?.Invoke();
                _activeHandler = null;
                _withdraw = null;
            });
        }

        public PromptRead ReadPromptLine(Func<bool> preempt, IInputDrafts drafts)
        {
            Drafts = drafts;
            return new PromptRead(drafts.Hint != null && Recover != null ? Recover(drafts) : ReadLine(), Preempted: false);
        }

        public string? ReadLine() => _prompts.Count > 0 ? _prompts.Dequeue() : null;
        public void Write(string text) { }
        public void WriteLine(string? line = null) { }
        public void WriteReasoningDelta(string delta) { }
        public void CollapseReasoning(TimeSpan duration) { }
        public void WriteRetry(string reason) { }
        public void WriteError(string error)
        {
            OnError?.Invoke(error);
            _errors.Enqueue(error);
        }
        public void WriteToolActivity(string lines) { }
        public bool FailRegistration { get; set; }
        public bool CancelRegistration { get; set; }
        public Action? OnUnregister { get; set; }
        public IDisposable RegisterTurnCancellation(CancellationTokenSource cts)
        {
            if (FailRegistration) throw new IOException("before commit");
            if (CancelRegistration) cts.Cancel();
            _activeTurn = cts;
            return new Scope(() =>
            {
                OnUnregister?.Invoke();
                _activeTurn = null;
            });
        }

        private sealed class Scope(Action onDispose) : IDisposable
        {
            public void Dispose() => onDispose();
        }

        private sealed class AsyncScope(Action onDispose) : IAsyncDisposable
        {
            public ValueTask DisposeAsync()
            {
                onDispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
