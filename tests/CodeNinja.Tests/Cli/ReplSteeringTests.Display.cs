using System.Collections.Concurrent;
using CodeNinja.Cli;
using CodeNinja.Enums;
using CodeNinja.Tests.Contracts;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

public sealed partial class ReplSteeringTests
{
    [Theory]
    [InlineData(79)]
    [InlineData(80)]
    [InlineData(81)]
    public void SteerNoticesKeepFullTextAndFollowUpPreviewStaysBounded(int chars)
    {
        var text = new string('s', chars - 1) + "!";
        Assert.Equal(text, MidTurnInbox.DisplayNotice(new(MidTurnInputKind.Steer, text)));
        Assert.Equal(chars <= 80 ? text : text[..79] + "…", MidTurnInbox.DisplayNotice(new(MidTurnInputKind.FollowUp, text)));
    }

    [Theory]
    [InlineData(77, true)]
    [InlineData(78, false)]
    public void FollowUpPreviewNeverSplitsSurrogatePair(int prefix, bool keepPair)
    {
        var head = new string('a', prefix);
        var text = head + "🚀another line";
        Assert.Equal(head + (keepPair ? "🚀…" : "…"), MidTurnInbox.DisplayNotice(new(MidTurnInputKind.FollowUp, text)));
        Assert.Equal(text, MidTurnInbox.DisplayNotice(new(MidTurnInputKind.Steer, text)));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task FullSteerNoticesAndHistorySurviveNarrowTerminalToolTruncationOrBrokenSink(bool atTool, bool brokenSink)
    {
        var file = Path.Combine(Project, "large.txt");
        File.WriteAllText(file, new string('f', 512));
        var head = new string('s', 240);
        var steer = $"  {head}\r\n 🚀\u001b[0m\u202e unique-steer-tail  ";
        var local = head + " 🚀_[0m_ unique-steer-tail";
        var attempts = new ConcurrentQueue<string>();
        var terminal = new SteeringTestTerminal(["work"])
        {
            Width = 17,
            OnError = line =>
            {
                if (!line.StartsWith("[#1] steer", StringComparison.Ordinal)) return;
                attempts.Enqueue(line);
                if (brokenSink) throw new IOException("broken status sink");
            }
        };
        var client = new ScriptedChatClient();
        client.OnGetStreamingResponse = (_, _) =>
        {
            if (client.RequestsReceived.Count != 1) return StreamOf(new ChatResponseUpdate(ChatRole.Assistant, "final"));
            terminal.EmitMidTurn(MidTurnInputKind.Steer, steer);
            return atTool
                ? StreamOf(new ChatResponseUpdate(ChatRole.Assistant,
                    [new FunctionCallContent("read", "Read", new Dictionary<string, object?> { ["file_path"] = file })]))
                : StreamOf(new ChatResponseUpdate(ChatRole.Assistant, "initial"));
        };
        var settings = CreateSettings() with { Tools = new(MaxResultChars: 80) };
        await using (var repl = await CreateReplAsync(client, terminal, settings: settings))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.Equal(2, client.RequestsReceived.Count);
        Assert.Equal([$"[#1] steer queued (Ctrl+R to recall): {local}", $"[#1] steer delivered: {local}"], attempts);
        var next = client.RequestsReceived[1];
        var text = atTool ? Assert.Single(ToolResults(next)).Result?.ToString() : next.Last(m => m.Role == ChatRole.User).Text;
        Assert.Contains(steer.Trim().ReplaceLineEndings("\n"), text?.ReplaceLineEndings("\n"));
        if (atTool) Assert.Contains("output truncated", text);
        Assert.DoesNotContain(local, text);
        var recalled = steer.ReplaceLineEndings("\n");
        Assert.Equal([recalled], terminal.Delivered);
        Assert.Equal(["work", recalled], Repl.ExtractPromptHistory(SessionFiles.Transcript(SessionFiles.Single(Sessions))));
    }

    [Fact]
    public void RepeatedDraftHintsContainOnlyCountKindAndOldestId_RecallKeepsOriginal()
    {
        var text = "  " + new string('x', 8192) + "\nunique private tail  ";
        var inbox = new MidTurnInbox();
        inbox.Enqueue(new(MidTurnInputKind.Steer, text));
        Assert.Equal(text, inbox.WithdrawNewest()?.Text);
        inbox.Enqueue(new(MidTurnInputKind.Steer, text));
        inbox.Enqueue(new(MidTurnInputKind.FollowUp, "/edit"));
        inbox.SaveDrafts();
        const string hint = "2 unsent drafts. Ctrl+R edit, Ctrl+X discard next [steer] [#2]";
        Assert.Equal(hint, inbox.Hint);
        Assert.Equal(hint, inbox.Hint);
        Assert.Equal(text, inbox.TakeDraft()?.Text);
        Assert.Equal("1 unsent draft. Ctrl+R edit, Ctrl+X discard next [follow-up] [#3]", inbox.Hint);
        Assert.Equal("/edit", inbox.TakeDraft()?.Text);
        Assert.Null(inbox.Hint);
    }

    [Fact]
    public async Task SlowQueueNoticeCannotBeOvertakenBySteerDelivery()
    {
        var writingQueue = NewBarrier();
        using var releaseWriter = new ManualResetEventSlim();
        var taking = NewBarrier();
        var output = new ConcurrentQueue<string>();
        var inbox = new MidTurnInbox(
            input =>
            {
                writingQueue.SetResult();
                Assert.True(releaseWriter.Wait(BarrierWait), "The test did not release its slow status sink.");
                output.Enqueue($"queued #{input.Id}");
            },
            input => output.Enqueue($"delivered #{input.Id}"));
        var enqueue = Task.Run(() => inbox.Enqueue(new(MidTurnInputKind.Steer, "operator steer")));
        await writingQueue.Task.WaitAsync(BarrierWait);
        var take = Task.Run(() =>
        {
            taking.SetResult();
            Assert.IsType<CodeNinja.Tools.SteerBatch>(inbox.TakeSteers(default)).Delivered();
        });
        try
        {
            await taking.Task.WaitAsync(BarrierWait);
        }
        finally
        {
            releaseWriter.Set();
            await Task.WhenAll(enqueue, take).WaitAsync(BarrierWait);
        }
        Assert.Equal(["queued #1", "delivered #1"], output);
    }
}
