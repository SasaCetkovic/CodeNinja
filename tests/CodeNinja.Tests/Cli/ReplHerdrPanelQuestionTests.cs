using System.Text.Json.Nodes;
using CodeNinja.Cli;

namespace CodeNinja.Tests.Cli;

public sealed partial class ReplQuestionPaneTests
{
    // Exercise the same snapshot and action delegates as the bridge, with no files, Core, or desktop.
    private static async Task<JsonObject> PanelQuestionAsync(Repl repl)
    {
        await Until(() => repl.HerdrPanelSnapshot()["questions"]?.AsArray().Count == 1);
        var snapshot = repl.HerdrPanelSnapshot();
        Assert.Equal("blocked", snapshot["state"]!.GetValue<string>());
        return Assert.Single(snapshot["questions"]!.AsArray())!.AsObject();
    }

    private static Task<string?> AnswerPanelAsync(Repl repl, string session, string id, string text) =>
        repl.HandleHerdrPanelAsync(new JsonObject { ["session"] = session, ["action"] = "answer", ["question"] = id, ["text"] = text }, default);

    [Theory]
    [InlineData("1", "8080")]
    [InlineData("  use 7000  ", "use 7000")]
    public async Task HerdrPanelQuestion_OnlyALiveAddressAcceptsOneOperatorAnswer(string text, string expected)
    {
        var root = Root(AskUser, Agent(), Text("root answer"));
        var child = new Handler(Ask(), Text("child final"));
        using var input = new GatedInput("delegate it");
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([root, child], null, terminal, Settings(tmux: false)))
        {
            repl.HerdrPanelConnection = () => true;
            var running = Task.Run(() => repl.RunAsync());
            var question = await PanelQuestionAsync(repl);
            var id = question["id"]!.GetValue<string>();
            Assert.Matches("^[0-9a-f]{32}$", id);
            Assert.Equal("agent-1", question["agent"]!.GetValue<string>());
            Assert.Equal(Question, question["text"]!.GetValue<string>());
            Assert.Equal(["8080", "9090"], question["options"]!.AsArray().Select(o => o!.GetValue<string>()));
            Assert.Equal(2, question["default"]!.GetValue<int>());
            Assert.Equal(7, question["timeoutMinutes"]!.GetValue<int>());
            Assert.False(question["followUps"]!.GetValue<bool>());
            Assert.Empty(QuestionFiles());

            var session = ParentId;
            Assert.NotNull(await AnswerPanelAsync(repl, Guid.NewGuid().ToString(), id, "2"));
            Assert.NotNull(await AnswerPanelAsync(repl, session, Guid.NewGuid().ToString("N"), "2"));
            foreach (var invalid in new[] { "  ", "2\n1", "\u001b[0m", new string('x', 4001) })
                Assert.NotNull(await AnswerPanelAsync(repl, session, id, invalid));
            Assert.Null(await AnswerPanelAsync(repl, session, id, text));
            Assert.NotNull(await AnswerPanelAsync(repl, session, id, "another answer"));

            await input.Reading(2).WaitAsync(Wait);
            var settled = repl.HerdrPanelSnapshot();
            Assert.Empty(settled["questions"]!.AsArray());
            Assert.Equal("idle", settled["state"]!.GetValue<string>());
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        Assert.Equal("The user answered: " + expected, ToolResult(child, "ask"));
        var resolution = Assert.Single(Resolutions());
        Assert.Equal(("operator", expected), (Field(resolution, "source"), Field(resolution, "text")));
        Assert.Contains("Question #1 (agent-1): answer in the CodeNinja panel in Herdr", _stderr.ToString());
    }

    [Theory]
    [InlineData(AskUser, false, "default", "No answer within 7 minutes; proceed with the default: 9090")]
    [InlineData(AskUserNoDefault, false, "none", "No answer within 7 minutes; decide yourself and state the assumption in your final answer.")]
    [InlineData(AskUser, true, "default", "The user cannot be asked; proceed with the default: 9090")]
    [InlineData(AskUserNoDefault, true, "none", QuestionFork.DecideYourselfResult)]
    public async Task HerdrPanelQuestion_ExpiryOrDisconnectUsesTheFallbackAndRejectsLateAnswers(string fork, bool disconnect, string source, string expected)
    {
        var clock = new ManualTimeProvider();
        var root = Root(fork, Agent(), Text("root answer"));
        var child = new Handler(Ask(), Text("child final"));
        using var input = new GatedInput("delegate it");
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([root, child], null, terminal, Settings(tmux: false), questionTime: clock))
        {
            var connected = true;
            repl.HerdrPanelConnection = () => Volatile.Read(ref connected);
            var running = Task.Run(() => repl.RunAsync());
            var question = await PanelQuestionAsync(repl);
            var id = question["id"]!.GetValue<string>();
            if (source == "none") Assert.Null(question["default"]);
            await Until(() => clock.Waiting == 2); // The original answer timer and the connection monitor.
            Volatile.Write(ref connected, !disconnect);
            clock.Advance(disconnect ? TimeSpan.FromSeconds(1) : TimeSpan.FromMinutes(7));
            await input.Reading(2).WaitAsync(Wait);
            Volatile.Write(ref connected, true);
            Assert.NotNull(await AnswerPanelAsync(repl, ParentId, id, "1"));
            Assert.Empty(repl.HerdrPanelSnapshot()["questions"]!.AsArray());
            Assert.Equal(0, clock.Waiting);
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        Assert.Equal(expected, ToolResult(child, "ask"));
        var record = Assert.Single(QuestionLog());
        Assert.Equal(source, Field(record, "source"));
        Assert.Equal(disconnect ? "the Herdr panel disconnected" : "no answer within 7 minutes", Field(record, "detail"));
    }

    [Fact]
    public async Task HerdrPanelQuestion_SharesTheEscalationBudgetAndTheReplyConversation()
    {
        var engine = Engine(needsUser: [0.1, 0.9], isAnswer: [0.1]);
        var replying = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var root = Conversing(AskUser, (_, token) =>
        {
            replying.TrySetResult();
            return reply.Task.WaitAsync(token);
        }, Agent(), Text("root answer"));
        var child = new Handler(Ask("first"), Ask("second"), Ask("third"), Text("child final"));
        using var input = new GatedInput("delegate it");
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([root, child], null, terminal, Settings(maxPerWindow: 1, tmux: false, jev: true), engine: engine))
        {
            repl.HerdrPanelConnection = () => true;
            var running = Task.Run(() => repl.RunAsync());
            var question = await PanelQuestionAsync(repl);
            var id = question["id"]!.GetValue<string>();
            Assert.True(question["followUps"]!.GetValue<bool>());
            Assert.Null(await AnswerPanelAsync(repl, ParentId, id, "Why that one?"));
            await replying.Task.WaitAsync(Wait);
            Assert.NotNull(await AnswerPanelAsync(repl, ParentId, id, "not another queued line"));
            reply.SetResult("The staging proxy expects 9090.");
            await Until(() => repl.HerdrPanelSnapshot()["questions"]?[0]?["reply"]?.GetValue<string>() == "The staging proxy expects 9090.");
            Assert.Null(await AnswerPanelAsync(repl, ParentId, id, "2"));
            await input.Reading(2).WaitAsync(Wait);
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        Assert.StartsWith("The user was not asked; proceed with the default: 9090", ToolResult(child, "first"));
        Assert.StartsWith("The user answered: 9090", ToolResult(child, "second"));
        Assert.StartsWith("The user cannot be asked; proceed with the default: 9090", ToolResult(child, "third"));
        Assert.Equal(["keepDefault", "askUser", "followUp"], ChildJev().Select(j => Jev(j).Chosen));
        var log = QuestionLog();
        Assert.Equal(1, FollowUps(log[1]));
        Assert.Equal("agents.questions.maxPerWindow (1) used up in this window", Field(log[2], "detail"));
    }

    [Fact]
    public async Task HerdrPanelQuestion_CtrlCClosesAndCancelsInsteadOfApplyingADefault()
    {
        var root = Root(AskUser, Agent(), Text("after cancel"));
        var child = new Handler(Ask(), Text("MUST NOT RUN"));
        using var input = new GatedInput("delegate it");
        using var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([root, child], null, terminal, Settings(tmux: false)))
        {
            repl.HerdrPanelConnection = () => true;
            var running = Task.Run(() => repl.RunAsync());
            var id = (await PanelQuestionAsync(repl))["id"]!.GetValue<string>();
            terminal.HandleCancelKey();
            await input.Reading(2).WaitAsync(Wait);
            Assert.NotNull(await AnswerPanelAsync(repl, ParentId, id, "1"));
            Assert.Empty(repl.HerdrPanelSnapshot()["questions"]!.AsArray());
            input.Give(null);
            Assert.Equal(0, await running.WaitAsync(Wait));
        }

        Assert.Single(child.Requests);
        Assert.Equal("canceled", Field(Assert.Single(Resolutions()), "source"));
    }

    [Fact]
    public async Task HerdrPanelQuestion_NeverOffersAnOptionItCannotDisplayInFull()
    {
        var root = Root("ASK USER: Which?\n1. " + new string('x', 4096) + "\n2. fallback\nDEFAULT: 2", Agent(), Text("done"));
        var child = new Handler(Ask(), Text("child final"));
        using var terminal = new ConsoleTerminal(new StringReader("delegate it\n"), _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([root, child], null, terminal, Settings(tmux: false)))
        {
            repl.HerdrPanelConnection = () => true;
            Assert.Equal(0, await repl.RunAsync().WaitAsync(Wait));
        }

        Assert.Equal("The user cannot be asked; proceed with the default: fallback", ToolResult(child, "ask"));
        Assert.Equal("the Herdr panel cannot display this question in full", Field(Assert.Single(QuestionLog()), "detail"));
    }
}
