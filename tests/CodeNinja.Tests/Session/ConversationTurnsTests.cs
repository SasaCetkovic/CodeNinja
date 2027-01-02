using CodeNinja.Exceptions;
using CodeNinja.Session;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Session;

public sealed class ConversationTurnsTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("cn-turns-").FullName;
    private static SessionHeader Header() => new(Guid.CreateVersion7().ToString(), "/repo", "p",
        PrefixHashes.Compute([], new PrefixParts("variant", "instructions")));

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private SessionStore NewStore()
    {
        var header = Header();
        return SessionStore.Create(_folder, header.SessionId, () => header);
    }

    private static UserExchangeUnit Prompt(string text, PromptProvenance? source = null)
    {
        var message = new ChatMessage(ChatRole.User, text);
        PromptProvenance.RecordPrompt(message, 0, text, source);
        return new UserExchangeUnit(message);
    }

    private static AssistantExchangeUnit Reply(string text) => new(new ChatMessage(ChatRole.Assistant, text));
    private static AssistantExchangeUnit Calls(params string[] results) => new(
        new ChatMessage(ChatRole.Assistant, [new TextContent("working"), new FunctionCallContent("a", "Read"), new FunctionCallContent("b", "Read")]),
        results.Select(id => new ChatMessage(ChatRole.Tool, [new FunctionResultContent(id, "contents")])).ToList());

    [Fact]
    public void ToolBatchesLateSteersStopGoalAndPlanFormOneTurn_AuxiliaryRequestsAreNotTurns()
    {
        using var store = NewStore();
        store.AppendUnit(Prompt("expanded skill", PromptProvenance.FromEditor("/review")));
        var calls = Calls("b", "a");
        PromptProvenance.RecordSteers(calls.FunctionResults[1], ["inline steer"]);
        store.AppendUnit(calls);
        store.AppendUnit(Reply("first"));
        store.AppendUnit(Prompt("late steer", PromptProvenance.Steering(["late steer"])));
        store.AppendUnit(Reply("steered"));
        foreach (var source in new[] { "stop", "goal-continuation", "plan-approval", "chat-wake", "handoff-notes" })
        {
            store.AppendUnit(Prompt("synthetic", PromptProvenance.Synthetic(source)));
            store.AppendUnit(Reply(source));
        }
        store.AppendUnit(Prompt("second"));
        store.AppendUnit(Reply("next"));
        store.AppendUnit(Prompt("unfinished"));
        var history = store.ReadTurns();
        Assert.Equal([new ConversationTurn(1, "/review", 0, 11, true), new ConversationTurn(2, "second", 15, 17, true),
            new ConversationTurn(3, "unfinished", 17, 18, false)], history.Turns);
        Assert.Equal(15, history.Cut(2, before: true).Units.Count);
        Assert.Throws<InvalidOperationException>(() => history.Cut(3));
        Assert.Throws<InvalidOperationException>(() => history.Cut(0));
        Assert.Throws<InvalidOperationException>(() => history.Cut(4));

        var opened = store.PublishBranch(history.Cut(1), Header(), null, AgentMode.Ask, _ => false, default);
        using (opened.Store)
        {
            var units = opened.Session.Units;
            Assert.Equal(11, units.Count);
            Assert.Equal("plan-approval", units[^1].Messages.Single().Text);
            Assert.Equal(["inline steer"], PromptProvenance.GetSteers(units[1].Messages[^1]));
            Assert.Equal(["late steer"], PromptProvenance.GetSteers(units[3].Messages.Single()));
            Assert.Equal(history.Turns[0], Assert.Single(opened.Store.ReadTurns().Turns));
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void DeferredCallsRequireMatchingCommittedResultsAndAFinalAnswer(bool simultaneousSteer, bool corrupt)
    {
        string path;
        using (var store = NewStore())
        {
            path = store.FilePath;
            store.AppendUnit(Prompt("delegate"));
            var call = new FunctionCallContent("slow", "Agent")
            {
                AdditionalProperties = new AdditionalPropertiesDictionary { [PromptProvenance.DeferredAgent] = "agent-2" }
            };
            store.AppendUnit(new AssistantExchangeUnit(new ChatMessage(ChatRole.Assistant, [call]),
                [new ChatMessage(ChatRole.Tool, [new FunctionResultContent("slow", "receipt")])]));
            store.AppendUnit(Reply("coordinating"));
            store.AppendUnit(Prompt("change direction", PromptProvenance.Steering(["change direction"])));
            store.AppendUnit(Reply("waiting"));
        }

        // A crash leaves a well-paired tool exchange and real assistant text, but no final delegation result.
        var (resumed, loaded) = SessionStore.Open(path);
        using (resumed)
        {
            Assert.False(Assert.Single(resumed.ReadTurns().Turns).Complete);
            Assert.True(ConversationTurns.HasUncollectedAgents(loaded.Units.SelectMany(unit => unit.Messages).ToArray()));
            Assert.Throws<InvalidOperationException>(() => resumed.ReadTurns().Cut(1));
            var source = PromptProvenance.AgentResults(new() { ["slow"] = corrupt ? "agent-1" : "agent-2" }, simultaneousSteer ? ["another steer"] : null);
            resumed.AppendUnit(Prompt("NOT operator input", source));
            Assert.False(Assert.Single(resumed.ReadTurns().Turns).Complete);
            resumed.AppendUnit(Reply("final result"));
            var history = resumed.ReadTurns();
            Assert.Equal(new ConversationTurn(1, "delegate", 0, 7, !corrupt), Assert.Single(history.Turns));
            if (corrupt)
            {
                Assert.Throws<InvalidOperationException>(() => history.Cut(1));
                return;
            }
            var transcript = history.Cut(1).Units.SelectMany(unit => unit.Messages).ToList();
            Assert.Equal(new CodeNinja.Cli.Repl.ResumedExchange(simultaneousSteer ? "another steer" : "change direction", "final result"),
                CodeNinja.Cli.Repl.ExtractLastExchange(transcript));
            Assert.DoesNotContain("NOT operator input", CodeNinja.Cli.Repl.ExtractPromptHistory(transcript));
            var facts = Handoff.WithLatestInstructions(new HandoffFacts("delegate", [], null, null), transcript);
            Assert.DoesNotContain("NOT operator input", facts.OriginalTask);
            Assert.Contains("change direction", facts.OriginalTask);
            Assert.Equal(simultaneousSteer, facts.OriginalTask.Contains("another steer", StringComparison.Ordinal));
            Assert.Equal(5, loaded.Units.Count);
        }
    }

    [Fact]
    public void CutAndCopyRequireBothPinnedSpellingsAtTheirOriginalBoundaries()
    {
        // Deseret upper and lower case name separate NTFS directories, despite OrdinalIgnoreCase.
        var first = Path.Combine(_folder, "\U00010400");
        var second = Path.Combine(_folder, "\U00010428");
        using var store = NewStore();
        store.AppendDirsEvent([first]);
        store.AppendUnit(Prompt("first"));
        store.AppendUnit(Reply("ok"));
        store.AppendDirsEvent([first, second]);
        store.AppendUnit(Prompt("second"));
        store.AppendUnit(Reply("done"));

        var cut = store.ReadTurns().Cut(2);
        Assert.Throws<InvalidOperationException>(() => store.PublishBranch(cut, Header(), null, AgentMode.Ask, dir => dir == first, default));
        var copy = store.PublishBranch(cut, Header(), null, AgentMode.Ask, _ => true, default);
        using var branch = copy.Store;
        Assert.NotNull(copy.Session.DirectoryHistory);
        Assert.Equal(2, copy.Session.DirectoryHistory.Count);
        var dependencies = branch.ReadTurns().Cut(2).DirectoryDependencies;
        Assert.Equal(first, Assert.Single(dependencies[0]));
        Assert.Equal(second, Assert.Single(dependencies[2]));
    }

    [Fact]
    public void PreFirstCutIsAnEmptyResumableRootWithoutGrantsOrHistoricalEvents()
    {
        using var store = NewStore();
        store.AppendDirsEvent(["/other"]);
        store.AppendGoalEvent("active goal", null);
        store.AppendUnit(Prompt("hello"));
        store.AppendUnit(Reply("there"));
        var cut = store.ReadTurns().Cut(1, before: true);
        var header = Header();
        var branch = store.PublishBranch(cut, header, null, AgentMode.Ask, _ => false, default);
        branch.Store.Dispose();
        var (resumed, loaded) = SessionStore.Open(branch.Store.FilePath);
        using (resumed)
        {
            Assert.Empty(loaded.Units);
            Assert.Equal(header.SessionId, loaded.Header.SessionId);
            Assert.Null(loaded.Header.ParentId);
            Assert.Null(loaded.Goal);
            Assert.Null(loaded.DirectoryHistory);
            Assert.Equal("ask", loaded.Mode);
            Assert.Empty(resumed.ReadTurns().Turns);
            resumed.AppendUnit(Prompt("first here"));
            resumed.AppendUnit(Reply("ok"));
            Assert.Equal("first here", Assert.Single(resumed.ReadTurns().Turns).Prompt);
        }
        Assert.True(Assert.Single(SessionFiles.Events(branch.Store.FilePath, "fork")).GetProperty("before").GetBoolean());
    }

    [Fact]
    public void LegacySinglePromptCanBeProved_ButNextUnmarkedPromptCouldContinueIt()
    {
        using var store = NewStore();
        store.AppendModeEvent("ask");
        store.AppendUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, AgentMode.Ask.ContextBlock() + "\nold task")));
        store.AppendUnit(Reply("answer"));
        var first = store.ReadTurns();
        Assert.Equal("old task", Assert.Single(first.Turns).Prompt);
        Assert.Equal(2, first.Cut(1).Units.Count);
        store.AppendUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, "could be a hook reason")));
        store.AppendUnit(Reply("second"));
        var ambiguous = store.ReadTurns();
        Assert.False(Assert.Single(ambiguous.Turns).Complete);
        Assert.Throws<InvalidOperationException>(() => ambiguous.Cut(1));
        Assert.Throws<InvalidOperationException>(() => ambiguous.Cut(2));
    }

    [Theory]
    [InlineData("cn.promptStart", "broken offset")]
    [InlineData("cn.syntheticOrigin", "unknown-source")]
    [InlineData("cn.steers", "ambiguous")]
    public void MalformedProvenanceNeverFallsBackToAnOperatorPrompt(string key, string value)
    {
        using var store = NewStore();
        var prompt = Prompt("looks ordinary");
        prompt.UserMessage.AdditionalProperties![key] = value;
        store.AppendUnit(prompt);
        store.AppendUnit(Reply("ok"));
        var history = store.ReadTurns();
        Assert.Throws<InvalidOperationException>(() => history.Cut(1));
    }

    [Fact]
    public void InterruptedContinuationAndFinalToolRoundCannotBeSelected()
    {
        using var store = NewStore();
        store.AppendUnit(Prompt("first"));
        store.AppendUnit(Reply("ok"));
        store.AppendUnit(Prompt("second"));
        store.AppendUnit(Reply("another reply"));
        store.AppendUnit(Prompt("more", PromptProvenance.Synthetic("stop")));
        store.AppendUnit(Reply("canceled during commit"));
        store.AppendTurnInterrupted();
        store.AppendUnit(Prompt("third"));
        store.AppendUnit(Calls("a", "b"));
        var history = store.ReadTurns();
        Assert.Equal([true, false, false], history.Turns.Select(t => t.Complete));
        Assert.Equal(2, history.Cut(1).Units.Count);
        Assert.Throws<InvalidOperationException>(() => history.Cut(2));
        Assert.Throws<InvalidOperationException>(() => history.Cut(3));
    }

    [Fact]
    public void InFlightStaleAndFailedPublicationLeaveTheSourceOpenAndWritable()
    {
        using var store = NewStore();
        Assert.Empty(store.ReadTurns().Turns);
        Assert.False(store.IsCreated);
        store.AppendUnit(Prompt("first"));
        store.AppendUnit(Reply("answer"));
        var before = store.ReadTurns();
        var cut = before.Cut(1);
        using (store.BeginTurn())
        {
            Assert.Throws<InvalidOperationException>(() => store.ReadTurns());
            Assert.Throws<InvalidOperationException>(() => store.PublishBranch(cut, Header(), null, AgentMode.Edit, _ => false, default));
        }

        var collision = Header() with { SessionId = store.SessionId };
        Assert.ThrowsAny<IOException>(() => store.PublishBranch(cut, collision, null, AgentMode.Edit, _ => false, default));
        var after = store.ReadTurns();
        Assert.Equal(before.Fingerprint(before.SourceLength), after.Fingerprint(after.SourceLength));
        Assert.Single(Directory.GetFiles(_folder));
        store.AppendUnit(Prompt("new"));
        Assert.Throws<InvalidOperationException>(() => store.PublishBranch(cut, Header(), null, AgentMode.Edit, _ => false, default));
        store.AppendUnit(Reply("new reply"));
        Assert.Equal(4, store.ReadTurns().Cut(2).Units.Count);
    }

    [Theory]
    [InlineData("mismatch")]
    [InlineData("spawn")]
    [InlineData("external")]
    public void PickerRequiresAConsistentRootIdentityAfterResume(string fault)
    {
        var header = Header();
        using (var store = SessionStore.Create(_folder, header.SessionId, () => fault switch
        {
            "spawn" => header with { SpawnCallId = "child" },
            "external" => header with { ClaudeSessionId = "child" },
            _ => Header()
        }))
        {
            store.AppendUnit(Prompt("first"));
            store.AppendUnit(Reply("answer"));
        }
        var opened = SessionStore.Open(SessionStore.PathFor(_folder, header.SessionId));
        using (opened.Store)
        {
            Assert.Throws<InvalidDataException>(() => opened.Store.ReadTurns());
        }
    }

    [Fact]
    public void DuplicateToolResultsAreNeverCopiedOrRepairedByThePicker()
    {
        string path;
        using (var store = NewStore())
        {
            store.AppendUnit(Prompt("first"));
            store.AppendUnit(Calls("a", "a", "b"));
            store.AppendUnit(Reply("looks complete"));
            path = store.FilePath;
        }

        // The normal reader accepts this legacy transcript, but the strict picker must refuse it.
        var before = File.ReadAllBytes(path);
        using (var resumed = SessionStore.Open(path).Store)
        {
            Assert.Throws<SessionCorruptException>(() => resumed.ReadTurns());
        }
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Single(Directory.GetFiles(_folder));
    }
}
