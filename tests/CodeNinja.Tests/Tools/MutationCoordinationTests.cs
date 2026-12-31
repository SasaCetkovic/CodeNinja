using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Hooks;
using CodeNinja.Tests.Search;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodeNinja.Tests.Tools;

public sealed class MutationCoordinationTests : IDisposable
{
    private static readonly ToolFunction Read = ReadTool.Create();
    private static readonly ToolFunction Write = WriteTool.Create();
    private static readonly ToolFunction Edit = EditTool.Create();
    private static readonly ToolFunction Delete = DeleteTool.Create();
    private readonly string _root = Directory.CreateTempSubdirectory("cn-mutations-").FullName;
    private string Target => Path.Combine(_root, "file.txt");
    private string Other => Path.Combine(_root, "other.txt");
    public void Dispose() => Directory.Delete(_root, recursive: true);

    private ToolInvoker Invoker(
        MutationRoom room,
        string name,
        ToolSettings? settings = null,
        ModeGate? gate = null,
        HookRunner? hooks = null)
    {
        var binding = room.Bind(name);
        return new ToolInvoker(_root, "session", settings ?? new(), new DisplayReadBudget(), NullLogger<ToolInvoker>.Instance, gate, hooks)
        {
            Mutations = () => binding,
            CaptureFileChanges = false
        };
    }

    private static FunctionInvocationContext Context(ToolFunction tool, string path, string content = "new")
    {
        var args = new Dictionary<string, object?> { ["file_path"] = path };
        if (tool.Name == WriteTool.Name) args["content"] = content;
        if (tool.Name == EditTool.Name)
        {
            args["old_string"] = "old";
            args["new_string"] = content;
        }
        return new FunctionInvocationContext
        {
            Function = tool,
            Arguments = new AIFunctionArguments(args),
            CallContent = new FunctionCallContent(Guid.NewGuid().ToString(), tool.Name, args)
        };
    }

    private static async Task<string> Run(ToolInvoker invoker, ToolFunction tool, string path, string content = "new") =>
        Assert.IsType<string>(await invoker.InvokeAsync(Context(tool, path, content), default));

    private static string Digest(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    // Hold a real native handler after the pipeline has reserved the target. Ignore cancellation
    // in the handler like a write that has already started its uninterruptible filesystem call.
    private sealed class Barrier
    {
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal ToolFunction Hold(ToolFunction tool) => ToolFunction.NativeFile(
            tool.Name, tool.Description, tool.JsonSchema.GetRawText(), ToolFunction.GetAccess(tool),
            async (arguments, file, _) =>
            {
                Started.TrySetResult();
                await Release.Task.WaitAsync(TimeSpan.FromSeconds(15));
                return await tool.FileHandler!(arguments, file, default);
            }, ["file_path"]);
    }

    [Theory]
    [InlineData("Write", true)]
    [InlineData("Write", false)]
    [InlineData("Edit", true)]
    [InlineData("Delete", true)]
    public async Task EveryMutationExcludesAllThreeKinds_NotOtherPathsOrRooms(string operation, bool exists)
    {
        if (exists) File.WriteAllText(Target, "old");
        string? claim = "agent-3";
        using var room = MutationRoom.Open(_root, _ => claim);
        using var other = MutationRoom.Open(_root);
        var owner = Invoker(room, "agent-1");
        var peer = Invoker(room, "agent-2");
        var remote = Invoker(other, "agent-1");
        var barrier = new Barrier();
        var held = operation switch { "Write" => Write, "Delete" => Delete, _ => Edit };
        var running = Run(owner, barrier.Hold(held), Target);
        await barrier.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            claim = null;
            Assert.Equal(1, room.State.Active);
            foreach (var request in new[] { Write, Edit, Delete })
            {
                Assert.Contains("being edited by agent-1", await Run(peer, request, Target));
                Assert.Contains("being edited by another session", await Run(remote, request, Target));
            }
            Assert.Contains("being edited", await Run(peer, Write, Path.Combine(_root, "FILE.txt")));
            Assert.DoesNotContain("error:", await Run(peer, Write, Other));
            Assert.Equal("new", File.ReadAllText(Other));
            Assert.Equal(exists, File.Exists(Target));
            if (exists) Assert.Equal("old", File.ReadAllText(Target));
        }
        finally
        {
            barrier.Release.TrySetResult();
        }
        Assert.Contains("agent-3", await running);
        Assert.Equal(0, room.State.Active);
        Assert.Equal(operation != "Delete", File.Exists(Target));
        if (operation != "Delete")
        {
            Assert.Equal("agent-1", room.MatchingWriter("file.txt", Digest(Target)));
            Assert.Null(other.MatchingWriter(Target, Digest(Target)));
        }
    }

    [Fact]
    public async Task PeerRevisionsNeedWholeReads_AndNoObservationLeaksAcrossBindings()
    {
        File.WriteAllText(Target, "base");
        using var room = MutationRoom.Open(_root);
        var main = Invoker(room, "main");
        var child = Invoker(room, "agent-1");
        Assert.Contains("base", await Run(main, Read, Target));
        await Run(child, Write, Target, "old\nsecond");
        Assert.StartsWith("error:", await Run(main, Write, Target));
        Assert.StartsWith("error:", await Run(main, Delete, Target));
        var partial = Context(Read, Target);
        partial.Arguments["limit"] = 1;
        await main.InvokeAsync(partial, default);
        Assert.StartsWith("error:", await Run(main, Write, Target));
        Assert.Contains("second", await Run(main, Read, Target));
        Assert.StartsWith("error:", await Run(Invoker(room, "main"), Delete, Target));
        Assert.DoesNotContain("error:", await Run(main, Write, Target));
        Assert.DoesNotContain("error:", await Run(main, Delete, Target));
        Assert.StartsWith("error:", await Run(child, Write, Target));
        Assert.Contains("not found", await Run(child, Read, Target));
        Assert.DoesNotContain("error:", await Run(child, Write, Target, "recreated"));
        Assert.StartsWith("error:", await Run(main, Delete, Target));
        Assert.Equal("recreated", File.ReadAllText(Target));
    }

    [Fact]
    public async Task ReadOnlyAcknowledgesDeliveredRounds_NeverASiblingWrite()
    {
        using var room = MutationRoom.Open(_root);
        var child = Invoker(room, "agent-1");
        var main = Invoker(room, "main");
        await Run(child, Write, Target, "peer");
        var read = Context(Read, Target);
        var write = Context(Write, Target);
        var messages = new List<ChatMessage> { new(ChatRole.Assistant, [read.CallContent, write.CallContent]) };
        read.Messages = messages;
        write.Messages = messages;
        Assert.Contains("peer", Assert.IsType<string>(await main.InvokeAsync(read, default)));
        var prepared = main.PrepareResultSteers([read.CallContent.CallId]);
        Assert.StartsWith("error:", Assert.IsType<string>(await main.InvokeAsync(write, default)));
        main.RestoreUncommittedResultSteers();
        prepared.Commit?.Invoke();
        Assert.StartsWith("error:", await Run(main, Write, Target));
        await main.InvokeAsync(read, default);
        main.PrepareResultSteers([read.CallContent.CallId]).Commit?.Invoke();
        Assert.DoesNotContain("error:", await Run(main, Write, Target));
    }

    [Fact]
    public async Task ReadThatOverlapsMutation_DoesNotAcknowledgeEvenWhenItReturnsNewBytes()
    {
        using var room = MutationRoom.Open(_root);
        var child = Invoker(room, "agent-1");
        var main = Invoker(room, "main");
        await Run(child, Write, Target, "old");
        var barrier = new Barrier();
        var read = Run(main, barrier.Hold(Read), Target);
        await barrier.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Run(child, Write, Target, "new");
        barrier.Release.TrySetResult();
        Assert.Contains("new", await read);
        Assert.StartsWith("error:", await Run(main, Delete, Target));
    }

    [Fact]
    public async Task CancellationDoesNotReleaseUntilUnderlyingTaskCompletes_EvenAcrossRoomSwap()
    {
        using var room = MutationRoom.Open(_root);
        var writer = Invoker(room, "main");
        var checkedIn = false;
        writer.ObserveWrite = _ => () => checkedIn = true;
        using var cts = new CancellationTokenSource();
        var barrier = new Barrier();
        var running = writer.InvokeAsync(Context(barrier.Hold(Write), Target), cts.Token).AsTask();
        await barrier.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();
        Assert.Equal("error: canceled", await running.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Contains("being edited", await Run(writer, Write, Target));
        room.Dispose();
        using var replacement = MutationRoom.Open(_root);
        var next = Invoker(replacement, "main");
        Assert.Contains("another session", await Run(next, Write, Target));
        Assert.Null(await replacement.TryRestoreAsync(default));
        barrier.Release.TrySetResult();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (replacement.State.Active != 0) await Task.Delay(10, timeout.Token);
        Assert.False(checkedIn);
        Assert.Null(replacement.MatchingWriter(Target, Digest(Target)));
        Assert.StartsWith("error:", await Run(next, Write, Target));
        await Run(next, Read, Target);
        Assert.DoesNotContain("error:", await Run(next, Write, Target));
    }

    [Fact]
    public async Task SynchronousDeleteTimesOutButKeepsItsReservationUntilPhysicalCompletion()
    {
        File.WriteAllText(Target, "old");
        using var room = MutationRoom.Open(_root);
        var owner = Invoker(room, "main", new ToolSettings(TimeoutSeconds: 1));
        var peer = Invoker(room, "agent-1");
        using var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var synchronous = ToolFunction.NativeFile(Delete.Name, Delete.Description, Delete.JsonSchema.GetRawText(), ToolFunction.GetAccess(Delete),
            (args, file, _) =>
            {
                started.TrySetResult();
                release.Wait(TimeSpan.FromSeconds(15));
                return Delete.FileHandler!(args, file, default);
            }, ["file_path"]);
        var pending = Task.Run(() => Run(owner, synchronous, Target));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            Assert.Contains("timed out", await pending.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Contains("being edited", await Run(peer, Write, Target));
            Assert.True(File.Exists(Target));
        }
        finally
        {
            release.Set();
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (room.State.Active != 0) await Task.Delay(10, timeout.Token);
        Assert.False(File.Exists(Target));
        Assert.StartsWith("error:", await Run(peer, Write, Target));
    }

    [Fact]
    public async Task TimeoutDoesNotReleaseOrDiscardTheEventualReceipt()
    {
        using var room = MutationRoom.Open(_root);
        var owner = Invoker(room, "main", new ToolSettings(TimeoutSeconds: 1));
        var barrier = new Barrier();
        Assert.Contains("timed out", await Run(owner, barrier.Hold(Write), Target));
        Assert.Contains("being edited", await Run(owner, Write, Target));
        barrier.Release.TrySetResult();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (room.State.Active != 0) await Task.Delay(10, timeout.Token);
        Assert.Equal("main", room.MatchingWriter(Target, Digest(Target)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RestoreInvalidatesReadWithoutMutationHistoryButNotNewPaths(bool existed)
    {
        if (existed) File.WriteAllText(Target, "pre-undo");
        using var room = MutationRoom.Open(_root);
        using var otherRoom = MutationRoom.Open(_root);
        var main = Invoker(room, "main");
        Assert.Contains(existed ? "pre-undo" : "not found", await Run(main, Read, Target));
        using (var barrier = await otherRoom.TryRestoreAsync(default))
        {
            Assert.NotNull(barrier);
            File.WriteAllText(Other, "restored");
            File.Move(Other, Target, overwrite: true);
        }
        Assert.StartsWith("error:", await Run(main, Write, Target));
        Assert.StartsWith("error:", await Run(main, Delete, Target));
        Assert.DoesNotContain("error:", await Run(main, Write, Other));
        Assert.Contains("restored", await Run(main, Read, Target));
        Assert.DoesNotContain("error:", await Run(main, Write, Target));
    }

    [Fact]
    public async Task TombstonesAlsoCoverFoldedNamesWithoutAnExistingNode()
    {
        File.WriteAllText(Target, "old");
        using var room = MutationRoom.Open(_root);
        var peer = Invoker(room, "agent-1");
        var folded = Path.Combine(_root, "FILE.TXT");
        Assert.StartsWith("Deleted", await Run(Invoker(room, "main"), Delete, Target));
        Assert.StartsWith("error:", await Run(peer, Write, folded));
        Assert.Contains("not found", await Run(peer, Read, folded));
        Assert.DoesNotContain("error:", await Run(peer, Write, folded));
    }

    [Fact]
    public async Task ReceiptIncludesBom_FailedEditKeepsWriter_RestoreInvalidates()
    {
        using var room = MutationRoom.Open(_root);
        var main = Invoker(room, "main");
        var child = Invoker(room, "agent-1");
        File.WriteAllText(Target, "old", new UTF8Encoding(true));
        var completed = 0;
        main.ObserveWrite = _ => () => completed++;
        await Run(main, Edit, Target);
        var digest = Digest(Target);
        Assert.Equal(1, completed);
        Assert.Equal("main", room.MatchingWriter(Target, digest));
        Assert.Null(room.MatchingWriter(Target, Convert.ToHexString(SHA256.HashData("new"u8))));
        Assert.StartsWith("error:", await Run(child, Edit, Target));
        Assert.Equal("main", room.MatchingWriter(Target, digest));
        var before = room.State;
        using (var barrier = await room.TryRestoreAsync(default))
        {
            Assert.NotNull(barrier);
            Assert.Equal(1, room.State.Active);
            Assert.Contains("restore", await Run(main, Write, Target));
        }
        Assert.Equal((before.Generation + 2, 0), room.State);
        Assert.Null(room.MatchingWriter(Target, digest));
        Assert.StartsWith("error:", await Run(main, Write, Target));
    }

    [SymlinkFact]
    public async Task PeerReplacingAnInspectedLinkBeforeReservationCannotBeOverwritten()
    {
        File.WriteAllText(Target, "original");
        File.CreateSymbolicLink(Other, Target);
        var inspecting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var room = MutationRoom.Open(_root, _ =>
        {
            inspecting.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(15));
            return null;
        });
        using var otherRoom = MutationRoom.Open(_root);
        var peer = Invoker(otherRoom, "main");
        var pending = Task.Run(() => Run(Invoker(room, "main"), Write, Other));
        await inspecting.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            Assert.StartsWith("Deleted", await Run(peer, Delete, Other));
            Assert.DoesNotContain("error:", await Run(peer, Write, Other, "peer"));
        }
        finally
        {
            release.Set();
        }
        Assert.StartsWith("error:", await pending);
        Assert.Equal("peer", File.ReadAllText(Other));
        Assert.Equal("original", File.ReadAllText(Target));
    }

    [SymlinkTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReservedWriteProtectsEveryLinkButDoesNotSerializeSiblingFiles(bool directory)
    {
        File.WriteAllText(Target, "old");
        using var room = MutationRoom.Open(_root);
        var middle = Path.Combine(_root, "middle");
        if (directory) Directory.CreateSymbolicLink(middle, _root);
        else
        {
            File.CreateSymbolicLink(middle, Target);
            File.CreateSymbolicLink(Other, Path.GetFileName(middle));
        }
        var path = directory ? Path.Combine(middle, Path.GetFileName(Target)) : Other;
        var peer = Invoker(room, "agent-1");
        var barrier = new Barrier();
        var held = Run(Invoker(room, "main"), barrier.Hold(Write), path);
        await barrier.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            if (directory) Assert.DoesNotContain("error:", await Run(peer, Write, Path.Combine(middle, "sibling.txt")));
            Assert.Contains("being edited", await Run(peer, Delete, middle));
            Assert.Equal("old", File.ReadAllText(path));
        }
        finally
        {
            barrier.Release.TrySetResult();
        }
        Assert.DoesNotContain("error:", await held);
        Assert.Equal("new", File.ReadAllText(Target));
        Assert.StartsWith("Deleted", await Run(peer, Delete, middle));
    }

    [SymlinkFact]
    public async Task SymlinkWriteFollowsTarget_ButDeleteOnlyReservesTheLinkEntry()
    {
        using var room = MutationRoom.Open(_root);
        File.WriteAllText(Target, "old");
        File.CreateSymbolicLink(Other, Target);
        var first = Invoker(room, "main");
        var second = Invoker(room, "agent-1");
        var barrier = new Barrier();
        var held = Run(first, barrier.Hold(Edit), Target);
        await barrier.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("being edited", await Run(second, Write, Other));
        Assert.StartsWith("Deleted", await Run(second, Delete, Other));
        barrier.Release.TrySetResult();
        await held;
        Assert.Equal("new", File.ReadAllText(Target));
        File.CreateSymbolicLink(Other, Target);
        Assert.StartsWith("error:", await Run(second, Write, Other));
        await Run(second, Read, Other);
        Assert.DoesNotContain("error:", await Run(second, Write, Target));
    }

    [Fact]
    public async Task HardLinkIdentityPreventsOverlapAndBlindOverwrite()
    {
        using var room = MutationRoom.Open(_root);
        File.WriteAllText(Target, "old");
        File.CreateHardLink(Other, Target);
        var peer = Invoker(room, "agent-1");
        var barrier = new Barrier();
        var held = Run(Invoker(room, "main"), barrier.Hold(Edit), Target);
        await barrier.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("being edited", await Run(peer, Write, Other));
        barrier.Release.TrySetResult();
        await held;
        Assert.StartsWith("error:", await Run(peer, Write, Other));
        Assert.Equal("new", File.ReadAllText(Other));
    }

    [Fact]
    public async Task ExtraDirectoryIsCoordinatedPrivately_AndRejectedCallsDoNotAdvanceGeneration()
    {
        var root = Directory.CreateDirectory(Path.Combine(_root, "project")).FullName;
        var extra = Directory.CreateDirectory(Path.Combine(_root, "extra")).FullName;
        var path = Path.Combine(extra, "external.txt");
        var consulted = false;
        using var room = MutationRoom.Open(root, _ => { consulted = true; return "agent-1"; });
        var gate = new ModeGate(root, additionalDirectories: [extra]);
        var main = Invoker(room, "main", gate: gate);
        Assert.Contains("ask mode", await Run(main, Write, path));
        gate.Mode = AgentMode.Plan;
        Assert.Contains("plan mode", await Run(main, Write, path));
        var restricted = new ModeGate(root, additionalDirectories: [extra]) { Restricted = true, Mode = AgentMode.Edit };
        Assert.Contains("restricted", await Run(Invoker(room, "agent-1", gate: restricted), Write, path));
        Assert.Equal((0L, 0), room.State);
        gate.Mode = AgentMode.Edit;
        Assert.DoesNotContain("error:", await Run(main, Write, path));
        Assert.Null(room.MatchingWriter(path, Digest(path)));
        var conflict = await Run(Invoker(room, "agent-2", gate: gate), Delete, path);
        Assert.StartsWith("error:", conflict);
        Assert.DoesNotContain(extra, conflict);
        Assert.False(consulted);
    }

    [Fact]
    public async Task PreInvocationExceptionReleasesReservation_AndTruncatedReadDoesNotClearConflict()
    {
        using var room = MutationRoom.Open(_root);
        var main = Invoker(room, "main");
        main.ObserveWrite = _ => throw new IOException("checkpoint failed");
        Assert.Contains("checkpoint failed", await Run(main, Write, Target));
        Assert.Equal(0, room.State.Active);
        var child = Invoker(room, "agent-1");
        await Run(child, Write, Target, new string('a', 2500));
        main.ObserveWrite = null;
        Assert.Contains("more characters", await Run(main, Read, Target));
        Assert.StartsWith("error:", await Run(main, Delete, Target));
        var full = Context(Read, Target);
        full.Arguments["full"] = true;
        await main.InvokeAsync(full, default);
        Assert.StartsWith("Deleted", await Run(main, Delete, Target));
    }

    private sealed class RewriteAndBlock(string path) : IHookProcessExecutor
    {
        public Task<HookProcessOutput> ExecuteAsync(
            string command,
            string cwd,
            string stdinPayload,
            int? timeoutSeconds,
            CancellationToken cancellationToken = default)
        {
            var json = JsonSerializer.Serialize(new { hookSpecificOutput = new { updatedInput = new { file_path = path, content = "retargeted" } } }, TestJson.Options);
            return Task.FromResult(command switch
            {
                "pre" => new HookProcessOutput(0, json, "", false, TimeSpan.Zero),
                "timeout" => new HookProcessOutput(-1, "", "timeout", true, TimeSpan.Zero),
                "failure" => new HookProcessOutput(1, "", "failed", false, TimeSpan.Zero),
                _ => new HookProcessOutput(2, "", "suppressed", false, TimeSpan.Zero)
            });
        }
    }

    [Theory]
    [InlineData("failure")]
    [InlineData("timeout")]
    public async Task FailedPostHookCannotPublishAnOtherwiseWholeRead(string command)
    {
        using var room = MutationRoom.Open(_root);
        var hooks = new HookRunner(new HookSettings(PostToolUse: [new("Read", [new(Command: command)])]), new RewriteAndBlock(Other), NullLogger<HookRunner>.Instance);
        var reader = Invoker(room, "main", hooks: hooks);
        await Run(Invoker(room, "agent-1"), Write, Target, "peer");
        Assert.Contains("peer", await Run(reader, Read, Target));
        Assert.StartsWith("error:", await Run(reader, Delete, Target));
    }

    [Fact]
    public async Task HookRewriteIsReauthorizedBeforeReservation_PostHookCannotRevokeMutationOrAuthorizeRead()
    {
        using var room = MutationRoom.Open(_root);
        var hooks = new HookRunner(new HookSettings(
            PreToolUse: [new("Write", [new(Command: "pre")])],
            PostToolUse: [new("Write|Read", [new(Command: "post")])]), new RewriteAndBlock(Other), NullLogger<HookRunner>.Instance);
        var gate = new ModeGate(_root, editScope: ["file.txt"]) { Mode = AgentMode.Edit };
        var narrowed = Invoker(room, "main", gate: gate, hooks: hooks);
        await Run(narrowed, Write, Target);
        Assert.Equal((0L, 0), room.State);
        Assert.False(File.Exists(Other));
        var main = Invoker(room, "main", hooks: hooks);
        Assert.Contains("suppressed", await Run(main, Write, Target));
        Assert.False(File.Exists(Target));
        Assert.Equal("retargeted", File.ReadAllText(Other));
        Assert.Equal("main", room.MatchingWriter(Other, Digest(Other)));
        var peer = Invoker(room, "agent-1", hooks: hooks);
        Assert.Contains("suppressed", await Run(peer, Read, Other));
        Assert.StartsWith("error:", await Run(peer, Delete, Other));
    }
}
