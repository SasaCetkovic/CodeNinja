using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Hooks;
using CodeNinja.Session;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodeNinja.Tests.Cli;

public sealed class VerifySessionTests : IAsyncLifetime
{
    private readonly string _folder = ProjectTrust.Canonical(Directory.CreateTempSubdirectory("verify-session-").FullName);
    private readonly string _source;
    private readonly SessionChat _chat;
    private readonly ChatRoom _room;
    private readonly MutationRoom _mutations;
    private readonly VerifySession _verification;
    private readonly TaskCompletionSource _notified = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _builds;
    private bool _repair;
    private bool _transfer;
    private string _extraDiagnostic = "";

    public VerifySessionTests()
    {
        var root = Path.Combine(_folder, "project");
        Directory.CreateDirectory(root);
        _source = Path.Combine(root, "File with spaces.cs");
        File.WriteAllText(_source, "uncompilable");
        File.WriteAllText(Path.Combine(root, "App.slnx"), "<Solution><Project Path=\"App.csproj\" /></Solution>");
        File.WriteAllText(Path.Combine(root, "App.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>");
        // One diagnostic fits with the dispatch hint; two fit only without it.
        _chat = new SessionChat(_folder, "test", new SessionChatLimits(155, 0, 20));
        _chat.AddMember("agent-1", "owner");
        _chat.AddMember("agent-2", "tester");
        _room = new ChatRoom(_chat, 0, default);
        _mutations = MutationRoom.Open(root, _room.Claims.Owner);
        _room.CoordinatedFiles = _mutations;
        var batch = new VerifyBatch(root, "App.slnx", new SensitiveFiles(root), _mutations) { Build = Compile, Test = (_, _) => throw new InvalidOperationException("Blocked test started") };
        _verification = new VerifySession(_room, root, _folder, batch, (_, _, _, _) => { });
        _room.Verification = _verification;
        _verification.RegisterNative("agent-1");
        _verification.RegisterNative("agent-2");
        _chat.MessageAdded += m => { if (m.Sender == "verify") _notified.TrySetResult(); };
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await _verification.DisposeAsync();
        await _room.Scheduler.CloseAsync();
        _mutations.Dispose();
        _chat.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    private Task<VerifyExecution> Compile(CancellationToken cancellationToken)
    {
        _builds++;
        if (_repair) return Task.FromResult(new VerifyExecution(true, "built"));
        if (_transfer) _room.Claims.Change("agent-1", "transfer", Path.GetFileName(_source), "agent-2", _chat);
        var error = $"{_source}(4,17): error CS1002: never paste raw compiler text in chat [App.csproj]";
        return Task.FromResult(new VerifyExecution(false, $"{error}\n{error}\n{_extraDiagnostic}\n../elsewhere(1,2): error CS1999") { BuildFailed = true });
    }

    private ToolInvoker Invoker(bool deny = false)
    {
        var hook = deny ? new HookRunner(new HookSettings(PostToolUse: [new("Verify", [new(Command: "block")])]), new Deny(), NullLogger<HookRunner>.Instance) : null;
        return new ToolInvoker(_folder, "test", new ToolSettings(), new DisplayReadBudget(), NullLogger<ToolInvoker>.Instance, null, hook);
    }

    private sealed class Deny : IHookProcessExecutor
    {
        public Task<HookProcessOutput> ExecuteAsync(
            string command,
            string cwd,
            string stdinPayload,
            int? timeoutSeconds,
            CancellationToken cancellationToken = default) => Task.FromResult(new HookProcessOutput(2, "", "denied", false, TimeSpan.Zero));
    }

    private static async Task<string> Invoke(ToolInvoker invoker, ToolFunction tool, Dictionary<string, object?> args)
    {
        var call = new FunctionInvocationContext
        {
            Function = tool,
            Arguments = new AIFunctionArguments(args),
            CallContent = new FunctionCallContent(Guid.NewGuid().ToString(), tool.Name, args)
        };
        return Assert.IsType<string>(await invoker.InvokeAsync(call, default));
    }

    private Task<string> Check(string agent, bool test = false, bool deny = false) =>
        Invoke(Invoker(deny), VerifyTools.Create(agent, () => _room), new() { ["action"] = test ? "test" : "build" });

    [Fact]
    public async Task SharedBlockedTestsNotifyTheMatchingWriterOnceAndAnnounceRecoveryWithoutMentions()
    {
        var writer = Invoker();
        var binding = _mutations.Bind("agent-1");
        writer.Mutations = () => binding;
        var write = await Invoke(writer, WriteTool.Create(), new() { ["file_path"] = _source, ["content"] = "broken" });
        Assert.DoesNotContain("error:", write);
        var results = await Task.WhenAll(Check("main"), Check("agent-2", test: true));
        Assert.Equal(1, _builds);
        Assert.StartsWith("error: failed B1 shared", results[0]);
        Assert.StartsWith("error: blocked T1", results[1]);
        await _notified.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var failure = Assert.Single(_chat.Messages);
        Assert.Equal("verify", failure.Sender);
        Assert.Equal("agent-1", Assert.Single(failure.Mentions));
        Assert.Contains("File with spaces.cs(4,17) CS1002", failure.Text);
        Assert.Contains("This message automatically notifies agent-1. No manual dispatch needed.", _room.TakeDeliveryBlock("main"));
        Assert.Equal(2, failure.Text.Split("CS1002").Length);
        Assert.DoesNotContain("CS1999", failure.Text);
        Assert.DoesNotContain("compiler text", failure.Text);
        Assert.DoesNotContain(_folder, failure.Text);

        _repair = true;
        File.WriteAllText(_source, "repaired");
        var recovery = new TaskCompletionSource<SessionChatMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _chat.MessageAdded += message => recovery.TrySetResult(message);
        Assert.StartsWith("passed B2", await Check("main"));
        var notice = await recovery.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(notice.Mentions);
        Assert.Contains("B2", notice.Text);
        Assert.DoesNotContain("No manual dispatch needed", notice.Text);
        Assert.Equal(2, _chat.Messages.Count);
    }

    [Fact]
    public async Task DispatchHintNeverCrowdsOutDiagnosticsOrTheMention()
    {
        _room.Claims.Change("agent-1", "claim", Path.GetFileName(_source), null, _chat);
        _extraDiagnostic = $"{_source}(7,3): error CS0103: unknown name [App.csproj]";
        Assert.StartsWith("error: failed B1", await Check("main"));
        await _verification.PendingDelivery;
        var failure = Assert.Single(_chat.Messages);
        Assert.Equal("agent-1", Assert.Single(failure.Mentions));
        Assert.EndsWith("File with spaces.cs(4,17) CS1002; File with spaces.cs(7,3) CS0103", failure.Text);
    }

    [Fact]
    public async Task UnownedFailureDoesNotSuggestAnAgentWasNotified()
    {
        Assert.StartsWith("error: failed B1", await Check("main"));
        await _verification.PendingDelivery;
        var failure = Assert.Single(_chat.Messages);
        Assert.Empty(failure.Mentions);
        Assert.EndsWith("File with spaces.cs(4,17) CS1002", failure.Text);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ABlockedPostHookOrClaimHandoffSuppressesTheWholeSharedNotice(bool deny)
    {
        _room.Claims.Change("agent-1", "claim", Path.GetFileName(_source), null, _chat);
        _transfer = !deny;
        var results = await Task.WhenAll(Check("main"), Check("agent-2", deny: deny));
        Assert.Equal(1, _builds);
        Assert.StartsWith("error: failed B1 shared", results[0]);
        if (deny) Assert.Contains("denied", results[1]);
        await _verification.PendingDelivery;
        Assert.Empty(_chat.Messages);
    }

    [Theory]
    [InlineData("build", "FullyQualifiedName~Some.Test")]
    [InlineData("test", "FullyQualifiedName~Some.Test|Category=other")]
    [InlineData("test", "--list-tests")]
    [InlineData("test", "FullyQualifiedName~A..B")]
    public async Task InvalidFiltersDoNotQueueOrFallBackToAllTests(string action, string filter)
    {
        var result = await Invoke(Invoker(), VerifyTools.Create("main", () => _room), new() { ["action"] = action, ["filters"] = new[] { filter } });
        Assert.StartsWith("error:", result);
        Assert.Equal(0, _builds);
    }
}
