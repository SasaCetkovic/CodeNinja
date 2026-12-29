using CodeNinja.Config;
using CodeNinja.Lsp;
using static CodeNinja.Tests.Lsp.FakeLspServer;

namespace CodeNinja.Tests.Lsp;

public sealed class LspWorkspaceTests : IDisposable
{
    private readonly FakeLspServer _fake = new();

    public void Dispose() => _fake.Dispose();

    private LspManager Manager(int limit)
    {
        var entry = _fake.ServerSettings with { RootMarkers = ["go.mod"] };
        var settings = new LspSettings(new() { ["go"] = entry, ["rust"] = entry }, Timeout: 10);
        return new LspManager(_fake.Root, settings, timings: Fast) { ServerLimit = limit };
    }

    private string Module(string name)
    {
        _fake.Write($"{name}/go.mod", $"module {name}\n");
        return _fake.Write($"{name}/main.go", "package main\n");
    }

    private static Task<LspServer> WarmAsync(LspManager manager, string path, CancellationToken cancellationToken = default) =>
        manager.GetServerAsync(manager.ServerFor(path)!, path, cancellationToken);

    private static Task<string> HoverAsync(LspManager manager, string path) =>
        InvokeAsync(Tool(manager), new() { ["operation"] = "hover", ["file_path"] = path, ["line"] = 1, ["character"] = 1 });

    [Fact]
    public async Task Limit_IsSharedAcrossServerIds_AndEvictsTheLeastRecentlyUsedIdleRoot()
    {
        var a = Module("a");
        var b = Module("b");
        var rust = _fake.Write("a/lib.rs", "fn main() {}\n");
        await using (var manager = Manager(2))
        {
            var first = await WarmAsync(manager, a);
            int evicted = (await WarmAsync(manager, b)).ProcessId;
            Assert.Same(first, await WarmAsync(manager, a));

            var replacement = await WarmAsync(manager, rust);
            Assert.False(ProcessRunning(evicted));
            Assert.True(ProcessRunning(first.ProcessId));
            Assert.True(ProcessRunning(replacement.ProcessId));
            var exit = Assert.Single(_fake.Received("exit"));
            Assert.Equal(evicted, exit.GetProperty("pid").GetInt32());
            Assert.True(exit.GetProperty("t").GetDouble() <= _fake.Events("start")[2].GetProperty("t").GetDouble());

            Assert.NotEqual(evicted, (await WarmAsync(manager, b)).ProcessId);
            Assert.True(first.HasExited);
            Assert.False(replacement.HasExited);
        }

        var starts = _fake.Events("start");
        Assert.Equal(4, starts.Length);
        Assert.All(starts, start => Assert.False(ProcessRunning(start.GetProperty("pid").GetInt32())));
    }

    [Fact]
    public async Task Jdtls_UsesLanguageStatusToWaitForProjectImport()
    {
        _fake.SetOptions(new()
        {
            ["javaImport"] = true,
            ["results"] = new Dictionary<string, object?> { ["textDocument/hover"] = new { contents = "ok" } }
        });
        var entry = _fake.ServerSettings with { LanguageIds = new() { [".java"] = "java" } };
        var file = _fake.Write("Main.java", "class Main {}");
        await using var manager = new LspManager(_fake.Root, new LspSettings(new() { ["jdtls"] = entry }, Timeout: 5), timings: Fast);
        Assert.Equal("ok", await HoverAsync(manager, file));
        var ready = Assert.Single(_fake.Events("java-ready"));
        var hover = Assert.Single(_fake.Received("textDocument/hover"));
        Assert.True(ready.GetProperty("t").GetDouble() <= hover.GetProperty("t").GetDouble());
    }

    [Fact]
    public async Task ServerTempDir_IsPrivateToEachStart_AndCleanedOnFailureEvictionAndShutdown()
    {
        var fake = _fake.ServerSettings;
        var java = LspPresetExamples.Load().Servers!["java"];
        var entry = java with { Command = fake.Command, Args = [.. fake.Args!, .. java.Args!, "${HOME}"] };
        var a = _fake.Write("first/app/gradlew", "");
        var b = _fake.Write("second/app/gradlew", "");
        var first = _fake.Write("first/app/Main.java", "class Main {}");
        var second = _fake.Write("second/app/Main.java", "class Main {}");
        var third = _fake.Write("Main.java", "class Main {}");
        string[] DataPaths() => _fake.Events("start").Select(start => start.GetProperty("args")[1].GetString()!).ToArray();

        await using (var manager = new LspManager(_fake.Root, new LspSettings(new() { ["java"] = entry }), timings: Fast) { ServerLimit = 2 })
        {
            _fake.SetOptions(new() { ["initError"] = "failed" });
            await Assert.ThrowsAsync<CodeNinja.Exceptions.LspException>(() => WarmAsync(manager, first));
            Assert.False(Directory.Exists(Assert.Single(DataPaths())));
            _fake.SetOptions([]);
            await WarmAsync(manager, first);
            await WarmAsync(manager, second);
            var paths = DataPaths();
            Assert.NotEqual(paths[1], paths[2]);
            Assert.True(Directory.Exists(paths[1]));
            Assert.True(Directory.Exists(paths[2]));
            await WarmAsync(manager, third);
            Assert.False(Directory.Exists(paths[1]));
            Assert.True(Directory.Exists(paths[2]));
        }

        Assert.All(DataPaths(), path => Assert.False(Directory.Exists(path)));
        Assert.All(_fake.Events("start"), start => Assert.Equal("${HOME}", start.GetProperty("args")[2].GetString()));
        Assert.True(File.Exists(a) && File.Exists(b));
    }

    [Fact]
    public async Task BusyServer_CanBeSharedButNotEvicted_AndCancellationFreesTheSlot()
    {
        _fake.SetOptions(new()
        {
            ["hangOn"] = "textDocument/documentSymbol",
            ["results"] = new Dictionary<string, object?> { ["textDocument/hover"] = new { contents = "ok" } }
        });
        var a = Module("a");
        var b = Module("b");
        await using var manager = Manager(1);
        using var cancel = new CancellationTokenSource();
        var request = InvokeAsync(Tool(manager), new() { ["operation"] = "documentSymbol", ["file_path"] = a }, cancel.Token);
        try
        {
            await LspTestWait.ForAsync(() => _fake.Received("textDocument/documentSymbol").Length > 0);
            Assert.Equal("ok", await HoverAsync(manager, a));
            Assert.Contains("busy or starting, retry later", await HoverAsync(manager, b));
            Assert.Empty(_fake.Received("shutdown"));
            Assert.False(request.IsCompleted);
        }
        finally
        {
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        }

        int pid = Assert.Single(_fake.Events("start")).GetProperty("pid").GetInt32();
        Assert.Equal("ok", await HoverAsync(manager, b));
        Assert.False(ProcessRunning(pid));
    }

    [Fact]
    public async Task InitializingServer_IsNotIdleEvenWhenItsOnlyWaiterCancels()
    {
        _fake.SetOptions(new() { ["initDelay"] = 30 });
        await using (var manager = Manager(1))
        {
            using var cancel = new CancellationTokenSource();
            var start = WarmAsync(manager, Module("a"), cancel.Token);
            await LspTestWait.ForAsync(() => _fake.Received("initialize").Length > 0);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start);
            Assert.Contains("busy or starting, retry later", await HoverAsync(manager, Module("b")));
        }

        Assert.False(ProcessRunning(Assert.Single(_fake.Events("start")).GetProperty("pid").GetInt32()));
    }

    [Fact]
    public async Task Dispose_WaitsForInFlightEviction_WithoutLaunchingTheCanceledReplacement()
    {
        _fake.SetOptions(new() { ["hangOn"] = "shutdown" });
        var a = Module("a");
        var b = Module("b");
        var c = Module("c");
        await using (var manager = Manager(2))
        {
            int retiring = (await WarmAsync(manager, a)).ProcessId;
            var other = await WarmAsync(manager, b);
            using var cancel = new CancellationTokenSource();
            var replacement = WarmAsync(manager, c, cancel.Token);
            await LspTestWait.ForAsync(() => _fake.Received("shutdown").Length > 0);
            Assert.True(ProcessRunning(retiring));
            Assert.False(replacement.IsCompleted);
            Assert.Same(other, await WarmAsync(manager, b));
            Assert.Contains("stopping; retry", await HoverAsync(manager, a));
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => replacement);
        }

        var starts = _fake.Events("start");
        Assert.Equal(2, starts.Length);
        Assert.All(starts, start => Assert.False(ProcessRunning(start.GetProperty("pid").GetInt32())));
    }

    [Fact]
    public async Task DifferentlyCasedPath_NeverSelectsAMarkerAboveTheProject()
    {
        _fake.Write("go.mod", "module outside");
        _fake.Write("project/src/main.go", "package main");
        var root = _fake.PathOf("project");
        var entry = _fake.ServerSettings with { RootMarkers = ["go.mod"] };
        await using var manager = new LspManager(root, new LspSettings(new() { ["go"] = entry }), timings: Fast);
        await WarmAsync(manager, _fake.PathOf("PROJECT/src/main.go"));
        Assert.Equal(root, Assert.Single(_fake.Events("start")).GetProperty("cwd").GetString());
    }

    [Fact]
    public async Task MarkedWorkspace_RespectsParentIgnoreRulesButStillSyncsAnExplicitlyOpenedFile()
    {
        _fake.SetOptions(new() { ["results"] = new Dictionary<string, object?> { ["textDocument/hover"] = new { contents = "ok" } } });
        _fake.Write(".ignore", "vendor/\n");
        var main = Module("vendor/module");
        _fake.Write("vendor/module/other.go", "package main");
        await using var manager = Manager(1);
        Assert.Equal("ok", await HoverAsync(manager, main));
        Assert.Equal(_fake.Uri("vendor/module"), Assert.Single(_fake.Received("initialize")).GetProperty("params").GetProperty("rootUri").GetString());

        _fake.Write("vendor/module/other.go", "package main\nvar x = 1");
        _fake.Write("vendor/module/main.go", "package main\nvar y = 2");
        Assert.Equal("ok", await HoverAsync(manager, main));
        Assert.Empty(_fake.Received("workspace/didChangeWatchedFiles"));
        Assert.Single(_fake.Received("textDocument/didChange"));
    }

    [Session.PlatformFact(Session.Needs.Unix | Session.Needs.Unprivileged)]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task UnreadableDirectory_DoesNotHideAnAncestorMarker()
    {
        _fake.Write("mod/go.mod", "module mod");
        var main = _fake.Write("mod/private/src/main.go", "package main");
        var directory = _fake.PathOf("mod/private");
        var mode = File.GetUnixFileMode(directory);
        try
        {
            File.SetUnixFileMode(directory, UnixFileMode.UserExecute);
            await using var manager = Manager(1);
            await WarmAsync(manager, main);
            Assert.Equal(_fake.PathOf("mod"), Assert.Single(_fake.Events("start")).GetProperty("cwd").GetString());
        }
        finally
        {
            File.SetUnixFileMode(directory, mode);
        }
    }

    [Fact]
    public async Task VanishedDirectory_SkipsToAncestorMarkerOrProjectRoot_AndRespectsCancellation()
    {
        var missing = _fake.PathOf("mod/gone/main.go");
        _fake.Write("mod/go.mod", "module mod\n");
        await using var manager = Manager(2);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WarmAsync(manager, missing, new CancellationToken(canceled: true)));
        Assert.Empty(_fake.Messages);

        await WarmAsync(manager, missing);
        await WarmAsync(manager, _fake.PathOf("gone/main.go"));
        Assert.Equal([_fake.PathOf("mod"), _fake.Root], _fake.Events("start").Select(start => start.GetProperty("cwd").GetString()));
    }
}
