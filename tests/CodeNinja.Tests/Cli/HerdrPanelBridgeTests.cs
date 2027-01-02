using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Nodes;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Tests.Search;
using CodeNinja.Utilities;
using static CodeNinja.Tests.Cli.HerdrReporterTests;

namespace CodeNinja.Tests.Cli;

public sealed class HerdrPanelBridgeTests : IDisposable
{
    private readonly string _home = ProjectTrust.Canonical(Directory.CreateTempSubdirectory("cn-panel-").FullName);
    private readonly ConcurrentQueue<JsonObject> _received = new();
    private volatile string _session = "s1";
    private string? _hc;
    private string Hc => _hc ??= TestScripts.WriteExecutable(Path.Combine(_home, "hc"), $$"""
        #!/usr/bin/env bash
        printf '%s\n' "$@" >> {{ShellQuote.Quote(Path.Combine(_home, "args"))}}
        test "$2" != t9
        """);
    private string Live => Path.Combine(_home, "codeninja-live");
    private string Folder => Assert.Single(Directory.GetDirectories(Live));
    private string Channel => Path.GetFileName(Folder);
    private string Slot => Path.Combine(Folder, "request.json");
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public void Dispose() => Directory.Delete(_home, recursive: true);

    private JsonObject Snapshot() => new() { ["session"] = _session, ["goal"] = "private goal" };

    private Task<string?> AcceptAsync(JsonObject request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _received.Enqueue(request);
        return Task.FromResult<string?>(null);
    }

    private async Task<HerdrPanelBridge> StartAsync(Func<JsonObject, CancellationToken, Task<string?>>? handle = null, CancellationToken token = default) =>
        Assert.IsType<HerdrPanelBridge>(await HerdrPanelBridge.StartAsync(_home, "t7", Hc, Snapshot, handle ?? AcceptAsync, token));

    private JsonObject Request() => new()
    {
        ["version"] = 1, ["channel"] = Channel, ["id"] = Guid.NewGuid().ToString("N"), ["session"] = "s1",
        ["action"] = "chat", ["text"] = "private text"
    };

    private JsonObject Read(string name)
    {
        using var stream = new FileStream(Path.Combine(Folder, name), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return JsonNode.Parse(stream)!.AsObject();
    }

    private void Ping(long stamp)
    {
        var ping = Path.Combine(Folder, "ping");
        File.WriteAllText(ping + ".tmp", stamp.ToString(CultureInfo.InvariantCulture));
        File.Move(ping + ".tmp", ping, overwrite: true);
    }

    private async Task<string?> SendAsync(JsonObject action)
    {
        File.WriteAllText(Slot, TestJson.Serialize(action));
        await Until(() => !File.Exists(Slot) && File.Exists(Path.Combine(Folder, "response.json")) &&
            Read("response.json")["id"]!.GetValue<string>() == action["id"]!.GetValue<string>());
        return Read("response.json")["error"]?.GetValue<string>();
    }

    [Fact]
    public async Task PrivateUniqueDirectoriesAreDiscoveredByLabelAndOnlyTheOwnedOneIsRemoved()
    {
        await using var first = await StartAsync();
        var folder = Folder;
        var channel = Channel;
        Assert.Matches("^[0-9a-f]{32}$", channel);
        Assert.Equal(["label", "t7", "codeninja.bridge=" + channel], File.ReadAllLines(Path.Combine(_home, "args")));
        var data = Read("snapshot.json");
        Assert.Equal(1, data["version"]!.GetValue<int>());
        Assert.Equal("t7", data["terminal"]!.GetValue<string>());
        Assert.Equal(channel, data["channel"]!.GetValue<string>());
        Assert.Equal("private goal", data["goal"]!.GetValue<string>());
        Assert.InRange(data["timestamp"]!.GetValue<long>(), Now - 10_000, Now);
        Assert.False(first.Connected);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal((UnixFileMode)448, File.GetUnixFileMode(Live));
            Assert.Equal((UnixFileMode)448, File.GetUnixFileMode(folder));
            Assert.Equal((UnixFileMode)384, File.GetUnixFileMode(Path.Combine(folder, "snapshot.json")));
        }
        await using var second = await StartAsync();
        Assert.Equal(2, Directory.GetDirectories(Live).Length);
        await first.DisposeAsync();
        Assert.False(Directory.Exists(folder));
        Assert.NotEqual(channel, Channel);
        Assert.Equal(6, File.ReadAllLines(Path.Combine(_home, "args")).Length); // no unconditional label clear
    }

    [Fact]
    public async Task RequiresCurrentHeartbeatAndRejectsFutureAndStalePings()
    {
        await using var bridge = await StartAsync();
        Assert.NotNull(await SendAsync(Request()));
        Ping(Now + 60_000);
        Assert.NotNull(await SendAsync(Request()));
        Ping(Now);
        await Until(() => bridge.Connected);
        Ping(Now - 11_000);
        await Until(() => !bridge.Connected);
        Assert.NotNull(await SendAsync(Request()));
        Assert.Empty(_received);
        Ping(Now);
        Assert.Null(await SendAsync(Request()));
        Assert.Equal("private text", Assert.Single(_received)["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task PanelGitWaitsForAPingAndReconnectInterruptsEvenAFailedProbeBackoff()
    {
        await using var bridge = await StartAsync();
        var time = new ManualTimeProvider();
        var probes = new ConcurrentQueue<bool>();
        var polling = Repl.PollStatusGitAsync(false, bridge, (lines, _) =>
        {
            probes.Enqueue(lines);
            return Task.FromResult(probes.Count > 1);
        }, () => true, time, default);
        Assert.Empty(probes);
        Assert.Equal(0, time.Waiting);

        Ping(Now);
        await Until(() => time.NextDueIn == TimeSpan.FromSeconds(30));
        Assert.True(Assert.Single(probes));
        var next = bridge.ObserveConnection().Next;
        Ping(Now);
        Assert.Null(await SendAsync(Request())); // The worker has read the routine ping.
        Assert.False(next.IsCompleted);
        File.Delete(Path.Combine(Folder, "ping"));
        await Until(() => !bridge.Connected);
        Ping(Now);
        await Until(() => time.NextDueIn == TimeSpan.FromSeconds(3)); // No clock advance.
        Assert.Equal([true, true], probes.ToArray());

        File.Delete(Path.Combine(Folder, "ping"));
        await Until(() => !bridge.Connected);
        time.Advance(TimeSpan.FromSeconds(3));
        await Until(() => time.Waiting == 0);
        Assert.Equal([true, true], probes.ToArray());
        File.Delete(Path.Combine(Folder, "snapshot.json")); // Worker exits independently of REPL disposal.
        await polling.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task TmuxGitSurvivesBridgeExitAndOnlyRequestsLinesWithAPanel()
    {
        using var stop = new CancellationTokenSource();
        await using var bridge = await StartAsync();
        var time = new ManualTimeProvider();
        var probes = new ConcurrentQueue<bool>();
        var polling = Repl.PollStatusGitAsync(true, bridge, (lines, _) =>
        {
            probes.Enqueue(lines);
            return Task.FromResult(true);
        }, () => true, time, stop.Token);
        Assert.False(Assert.Single(probes));

        Ping(Now);
        await Until(() => probes.Count == 2 && time.Waiting == 1);
        Assert.Equal([false, true], probes.ToArray());
        await bridge.DisposeAsync();
        time.Advance(TimeSpan.FromSeconds(3));
        await Until(() => probes.Count == 3 && time.Waiting == 1);
        Assert.Equal([false, true, false], probes.ToArray());
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => polling);
        Assert.Equal(0, time.Waiting);
    }

    [Fact]
    public async Task AHeartbeatCannotAdmitQuestionsForTheNextSessionBeforeOrAfterPublication()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var bridge = await StartAsync(async (_, token) =>
        {
            entered.SetResult();
            await release.Task.WaitAsync(token);
            return null;
        });
        Ping(Now);
        File.WriteAllText(Slot, TestJson.Serialize(Request()));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10)); // Hold the worker between heartbeat and publication.
        Assert.True(bridge.ConnectedTo(_session));
        _session = "s2";
        Assert.False(bridge.ConnectedTo(_session));
        release.SetResult();
        await Until(() => Read("snapshot.json")["session"]!.GetValue<string>() == _session);
        Assert.False(bridge.ConnectedTo(_session));
        Ping(Now);
        await Until(() => bridge.ConnectedTo(_session));
        Assert.False(bridge.ConnectedTo("s1"));
    }

    [Fact]
    public async Task RoutesOnlyTheTwoActionsOnceAndRevalidatesTheLiveSessionBeforeDispatch()
    {
        await using var bridge = await StartAsync();
        Ping(Now);
        var chat = Request();
        Assert.Null(await SendAsync(chat));
        var answer = Request();
        answer["action"] = "answer";
        answer["question"] = "q1";
        Assert.Null(await SendAsync(answer));
        Assert.NotNull(await SendAsync(chat));
        var unknown = Request();
        unknown["action"] = "changeMode";
        Assert.NotNull(await SendAsync(unknown));
        var wrongChannel = Request();
        wrongChannel["channel"] = Guid.NewGuid().ToString("N");
        Assert.NotNull(await SendAsync(wrongChannel));
        _session = "s2";
        Assert.NotNull(await SendAsync(Request()));
        await Until(() => Read("snapshot.json")["session"]!.GetValue<string>() == "s2");
        Assert.False(bridge.Connected);
        Ping(Now);
        var fresh = Request();
        fresh["session"] = "s2";
        Assert.Null(await SendAsync(fresh));
        Assert.Equal(["chat", "answer", "chat"], _received.Select(r => r["action"]!.GetValue<string>()));
        Assert.Equal("q1", _received.ElementAt(1)["question"]!.GetValue<string>());
        Assert.DoesNotContain("private text", File.ReadAllText(Path.Combine(_home, "args")));
    }

    [Fact]
    public async Task MalformedAndOversizedInputsDoNotWedgeTheSlotOrExposeHandlerExceptions()
    {
        await using var bridge = await StartAsync((request, _) =>
        {
            _received.Enqueue(request);
            throw new InvalidOperationException("secret diagnostic");
        });
        Ping(Now);
        var oversized = Request();
        oversized["text"] = new string('a', 32 * 1024);
        foreach (var payload in new[] { TestJson.Serialize(oversized), "{", "{\"id\":\"abcdefgh\",\"id\":\"abcdefgh\"}" })
        {
            File.WriteAllText(Slot, payload);
            await Until(() => !File.Exists(Slot));
        }
        var error = await SendAsync(Request());
        Assert.NotNull(error);
        Assert.DoesNotContain("secret", error);
        Assert.Single(_received);
        await Until(() => Directory.GetFiles(Folder, "*.tmp").Length == 0);
    }

    [Fact]
    public async Task CancellationDrainsTheHandlerAndRemovesTheChannelBeforeDisposalCompletes()
    {
        using var lifetime = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = false;
        await using var bridge = await StartAsync(async (_, token) =>
        {
            entered.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { stopped = true; }
            return null;
        }, lifetime.Token);
        Ping(Now);
        File.WriteAllText(Slot, TestJson.Serialize(Request()));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await lifetime.CancelAsync();
        await bridge.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(stopped);
        Assert.False(bridge.Connected);
        Assert.Empty(Directory.GetDirectories(Live));
    }

    [Fact]
    public async Task StartupRejectsRemoteAddressUntrustedArgvOversizedSnapshotAndFailedLabel()
    {
        Assert.Null(await HerdrPanelBridge.StartAsync(_home, "there/t1", Hc, Snapshot, AcceptAsync, default));
        Assert.Null(await HerdrPanelBridge.StartAsync(_home, "t7", "hc", Snapshot, AcceptAsync, default));
        Assert.False(Directory.Exists(Live));
        Assert.Null(await HerdrPanelBridge.StartAsync(_home, "t7", Hc, () => new JsonObject { ["session"] = "s", ["goal"] = new string('x', 1024 * 1024) }, AcceptAsync, default));
        Assert.False(File.Exists(Path.Combine(_home, "args")));
        Assert.Null(await HerdrPanelBridge.StartAsync(_home, "t9", Hc, Snapshot, AcceptAsync, default));
        Assert.Empty(Directory.GetDirectories(Live));
    }

    [Fact]
    public async Task DoesNotAdoptOrChangePermissionsOnSharedStorage()
    {
        if (OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(Live);
        var shared = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead;
        File.SetUnixFileMode(Live, shared);
        Assert.Null(await HerdrPanelBridge.StartAsync(_home, "t7", Hc, Snapshot, AcceptAsync, default));
        Assert.Equal(shared, File.GetUnixFileMode(Live));
        Assert.Empty(Directory.GetFileSystemEntries(Live));
        Assert.False(File.Exists(Path.Combine(_home, "args")));
    }

    [SymlinkFact]
    public async Task RejectsLinkedHomeAncestorsAndStorageWithoutWritingThroughThem()
    {
        var other = Directory.CreateDirectory(Path.Combine(_home, "other")).FullName;
        var linked = Directory.CreateSymbolicLink(Path.Combine(_home, "alias"), other).FullName;
        Assert.Null(await HerdrPanelBridge.StartAsync(Path.Combine(linked, "home"), "t7", Hc, Snapshot, AcceptAsync, default));
        Directory.CreateSymbolicLink(Live, other);
        Assert.Null(await HerdrPanelBridge.StartAsync(_home, "t7", Hc, Snapshot, AcceptAsync, default));
        Assert.Empty(Directory.GetFileSystemEntries(other));
        Assert.False(File.Exists(Path.Combine(_home, "args")));
    }

    [SymlinkFact]
    public async Task RefusesLinkedRequestsAndDoesNotDeleteThroughAReplacedChannel()
    {
        await using var bridge = await StartAsync();
        var folder = Folder;
        Ping(Now);
        var target = Path.Combine(_home, "outside");
        var action = TestJson.Serialize(Request());
        File.WriteAllText(target, action);
        File.CreateSymbolicLink(Slot, target);
        await Until(() => !File.Exists(Slot));
        File.CreateHardLink(Slot, target);
        await Until(() => !File.Exists(Slot));
        Assert.Empty(_received);
        Assert.Equal(action, File.ReadAllText(target));
        var original = Path.Combine(_home, "moved");
        Directory.Move(folder, original);
        Directory.CreateSymbolicLink(folder, original);
        await bridge.DisposeAsync();
        Assert.True(File.Exists(Path.Combine(original, "snapshot.json")));
    }
}
