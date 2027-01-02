using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Tests.Session;

namespace CodeNinja.Tests.Cli;

public sealed class HerdrCorePanesTests : IDisposable
{
    private const string Secret = "private 'token'\n$(touch injected); $HOME\t☀";
    private readonly string _root = Directory.CreateTempSubdirectory("cn-hc-").FullName;
    private string Project => Directory.CreateDirectory(Path.Combine(_root, "project's dir")).FullName;
    private string Hc => Path.Combine(_root, "hc");
    private TmuxInteractiveRequest Request => new("private title", Project, ["/bin/sh", "-c", "printf %s \"$1\" >received", "sh", Secret]);
    private JsonElement[] Calls => ReadCalls(_root);
    private string[] Methods => ReadMethods(_root);

    private static JsonElement[] ReadCalls(string root)
    {
        var path = Path.Combine(root, "calls");
        return File.Exists(path) ? File.ReadLines(path).Select(line => JsonElement.Parse(line)).ToArray() : [];
    }

    internal static string[] ReadMethods(string root) => ReadCalls(root).Select(call => call.GetProperty("method").GetString()!).ToArray();

    internal static async Task PollScreenAsync(string root, ManualTimeProvider time, CancellationToken cancellationToken)
    {
        var reads = ReadMethods(root).Count(method => method == "terminal.read");
        // If a hook won the last startup wait, the discarded delay may still fire before the next screen poll.
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (time.NextDueIn is { } delay) time.Advance(delay);
            while (time.NextDueIn is null) await Task.Delay(10, cancellationToken);
            if (ReadMethods(root).Count(method => method == "terminal.read") > reads) return;
        }
    }
    private void Mode(string mode) => File.WriteAllText(Path.Combine(_root, "mode"), mode);
    public void Dispose() => Directory.Delete(_root, true);

    // Exercise real process pipes and the private launcher, never an installed hc or a live server.
    private HerdrCorePanes Panes(string mode = "normal")
    {
        Mode(mode);
        WriteHc(Hc);
        return new HerdrCorePanes(Hc, "t7", ["dotnet", "CodeNinja.dll"]);
    }

    internal static string WriteHc(string path) => TestScripts.WriteExecutable(path, """
            #!/usr/bin/env python3
            import json, os, shlex, stat, subprocess, sys, time
            from pathlib import Path
            assert sys.argv[1:] == ['connect']
            root = Path(__file__).parent
            terminal = root / 'terminal'
            for line in sys.stdin:
                request = json.loads(line)
                assert request['jsonrpc'] == '2.0'
                with (root / 'calls').open('a') as log: print(line.rstrip(), file=log)
                method, p, mode = request['method'], request['params'], (root / 'mode').read_text()
                response = dict(jsonrpc='2.0', id=request['id'])
                if method == 'terminal.run':
                    assert p['parent'] == 't7' and p['rm'] and p['no_notify'] and p['die_with_parent']
                    assert p['argv'][0] == '/bin/sh' and len(p['argv']) == 2
                    script = Path(p['argv'][1])
                    assert stat.S_IMODE(script.stat().st_mode) == 0o600 and stat.S_IMODE(script.parent.stat().st_mode) == 0o700
                    record = dict(address='t1b', pid=87, parent='t7', state='live', keep=False, labels=p['labels'],
                                  notify=False, rm=True, die_with_parent=True)
                    terminal.write_text(json.dumps(record))
                    if mode == 'launch':
                        child = subprocess.Popen(p['argv'], cwd=p['cwd'], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL)
                    elif mode == 'relay':
                        argv = shlex.split(script.read_text())
                        if '--settings' in argv:
                            (root / 'settings').write_text(argv[argv.index('--settings') + 1])
                        else:
                            # Capture only the fake Agy relay folder and launch prompt, inside the private test root.
                            args = ['--add-dir', argv[argv.index('--add-dir') + 1], '-i', argv[argv.index('-i') + 1]]
                            (root / 'agy-args').write_text(json.dumps(args))
                        Path(str(script) + '.ready').touch()
                    elif mode == 'remote': record['address'] = 'another/t1b'
                    elif mode == 'self': record['address'] = 't7'
                    elif mode != 'wait': Path(str(script) + '.ready').touch()
                    response['result'] = record
                else:
                    assert p['terminal'] == 't1b'
                    record = json.loads(terminal.read_text())
                    if method == 'terminal.get':
                        if mode == 'label': record['labels'] = {'codeninja.runner': 'other'}
                        if mode == 'pid': record['pid'] += 1
                        if mode == 'parent': record['parent'] = 't9'
                        if mode == 'finished': record['state'] = 'finished'
                        if mode == 'relay': record['status'] = {'state': 'idle'}
                        if mode == 'working': record['status'] = {'state': 'working'}
                        if mode == 'keep':
                            record['keep'] = True
                            (root / 'kept').touch()
                        if mode == 'reply-id': response['id'] += 1
                        if mode == 'missing': response['error'] = {'data': {'kind': 'not_found'}}
                        else: response['result'] = record
                    elif method == 'terminal.read':
                        assert p.get('lines', 0) == 0
                        screen = root / 'screen'
                        if (root / 'screen-unavailable').exists(): response['error'] = {'data': {'kind': 'not_found'}}
                        else: response['result'] = dict(text=screen.read_text() if screen.exists() else 'visible\nscreen', complete=True, how='screen')
                    elif method == 'terminal.kill':
                        response['error'] = {'data': {'kind': 'not_found'}} # rm won the race
                    elif method == 'terminal.send' and mode == 'lost':
                        print('private diagnostic: ' + p['text'], file=sys.stderr)
                        sys.exit(1)
                    elif method == 'terminal.send':
                        assert 'caller' not in p and not p.get('force')
                        if mode == 'relay':
                            assert p['if'] == 'idle'
                            (root / 'prompt').write_text(p['text'])
                            (root / 'sending').touch()
                            while (root / 'sending').exists(): time.sleep(0.01)
                        if mode == 'sending':
                            (root / 'sending').touch()
                            sys.stdin.readline() # interrupted by cancellation of hc connect
                            sys.exit(1)
                        response['result'] = dict(status=None, turn=0, started=None)
                    elif method == 'terminal.interrupt':
                        assert mode == 'working' and p['timeout'] == 2
                        response['result'] = dict(outcome='stopped', key='esc')
                    elif method == 'terminal.keys':
                        assert p['keys'] == ['esc'] and 'timeout' not in p
                        response['result'] = dict(status=None, turn=0)
                    else: raise Exception(method)
                print(json.dumps(response), flush=True)
                if mode == 'launch' and method == 'terminal.run': assert child.wait(timeout=5) == 0
            """);

    [PlatformFact(Needs.Unix | Needs.Python3)]
    public async Task PrivateLaunch_RunsLiteralCommand_WithoutPublishingSensitiveArguments_AndRoutesInputOnce()
    {
        var panes = Panes("launch");
        Assert.Equal(["dotnet", "CodeNinja.dll"], panes.OwnCommand);
        const string tab = "0123456789abcdef0123456789abcdef:agent-7";
        var opening = await panes.OpenInteractiveAsync(Request with { AgentTab = tab }, CancellationToken.None);
        Assert.Empty(opening.Failures);
        var pane = Assert.IsType<TmuxInteractivePane>(opening.Pane);
        Assert.Equal("t1b", pane.Id);
        try
        {
            var run = Assert.Single(Calls).GetProperty("params");
            Assert.DoesNotContain(Request.Title, run.GetRawText());
            Assert.Equal(tab, run.GetProperty("labels").GetProperty("codeninja.agent").GetString());
            Assert.DoesNotContain("touch injected", run.GetRawText());
            Assert.Matches("^[0-9a-f]{32}$", run.GetProperty("labels").GetProperty("codeninja.runner").GetString()!);
            Assert.False(Directory.Exists(Path.GetDirectoryName(run.GetProperty("argv")[1].GetString()!)));
            Assert.Equal(TmuxPaneState.Alive, await panes.PaneStateAsync(pane, CancellationToken.None));
            Assert.Equal(Secret, File.ReadAllText(Path.Combine(Project, "received")));
            Assert.False(File.Exists(Path.Combine(Project, "injected")));
            Assert.Equal("visible\nscreen", await panes.CaptureAsync(pane, CancellationToken.None));
            Assert.Null(await panes.PasteAsync(pane, "unused", "one\r\ntwo\t☀", CancellationToken.None));
            Assert.NotNull(await panes.SendKeysAsync(pane, ["Down", "Enter"], CancellationToken.None));
            Assert.Null(await panes.SendKeysAsync(pane, ["Escape"], CancellationToken.None));
            Assert.Null(await panes.TypeAsync(pane, "/exit", CancellationToken.None));
            var input = Calls.Where(c => c.GetProperty("method").GetString() == "terminal.send").Select(c => c.GetProperty("params").GetProperty("text").GetString());
            Assert.Equal(["one\ntwo\t☀", "/exit"], input);
        }
        finally
        {
            Assert.Empty(await panes.CloseInteractiveAsync(pane, true, CancellationToken.None));
        }
        Assert.Empty(await panes.CloseInteractiveAsync(pane, true, CancellationToken.None));
        Assert.Equal(TmuxPaneState.Gone, await panes.PaneStateAsync(pane, CancellationToken.None));
        Assert.Equal(["terminal.run", "terminal.get", "terminal.get", "terminal.read", "terminal.get", "terminal.send", "terminal.get", "terminal.keys",
            "terminal.get", "terminal.send", "terminal.get", "terminal.kill"], Methods);
    }

    [PlatformFact(Needs.Unix | Needs.Python3)]
    public async Task ForeignHandles_StaleIdentity_AndControlSequences_NeverReachTheTerminal()
    {
        var panes = Panes();
        var pane = Assert.IsType<TmuxInteractivePane>((await panes.OpenInteractiveAsync(Request, CancellationToken.None)).Pane);
        try
        {
            var fake = new TmuxInteractivePane(pane.Id);
            Assert.NotNull(await panes.TypeAsync(fake, "/exit", CancellationToken.None));
            Assert.Empty(await panes.CloseInteractiveAsync(fake, true, CancellationToken.None));
            foreach (var text in new[] { "\x1b[201~", "\0", "\r", "\u009b", "\x03", "\x7f" })
                Assert.NotNull(await panes.PasteAsync(pane, "unused", text, CancellationToken.None));
            Assert.NotNull(await panes.SendKeysAsync(pane, ["ctrl+c"], CancellationToken.None));
            Assert.Single(Calls);
            foreach (var mode in new[] { "reply-id", "label", "pid", "parent", "keep" })
            {
                Mode(mode);
                Assert.Null(await panes.PaneStateAsync(pane, CancellationToken.None));
                Assert.Null(await panes.CaptureAsync(pane, CancellationToken.None));
                Assert.NotNull(await panes.TypeAsync(pane, "/exit", CancellationToken.None));
                Assert.Single(await panes.CloseInteractiveAsync(pane, true, CancellationToken.None));
                Assert.Null(await panes.PaneStateAsync(pane, CancellationToken.None));
            }
            Mode("normal");
            Assert.Equal(TmuxPaneState.Alive, await panes.PaneStateAsync(pane, CancellationToken.None));
            Assert.All(Methods.Skip(1), method => Assert.Equal("terminal.get", method));
        }
        finally
        {
            Mode("normal");
            Assert.Empty(await panes.CloseInteractiveAsync(pane, true, CancellationToken.None));
        }
        Assert.Single(Methods, method => method == "terminal.kill");
    }

    [PlatformFact(Needs.Unix | Needs.Python3)]
    public async Task LostInputReply_IsNotRetriedOrLogged_AndOnlyObservedExitIsGone()
    {
        var panes = Panes();
        var pane = Assert.IsType<TmuxInteractivePane>((await panes.OpenInteractiveAsync(Request, CancellationToken.None)).Pane);
        try
        {
            Mode("lost");
            var failure = await panes.PasteAsync(pane, "unused", Secret, CancellationToken.None);
            Assert.NotNull(failure);
            Assert.DoesNotContain("private", failure.Error);
            Assert.Equal(TmuxPaneState.Alive, await panes.PaneStateAsync(pane, CancellationToken.None));
            Mode("finished");
            Assert.Equal(TmuxPaneState.Gone, await panes.PaneStateAsync(pane, CancellationToken.None));
            Mode("missing");
            Assert.Equal(TmuxPaneState.Gone, await panes.PaneStateAsync(pane, CancellationToken.None));
        }
        finally
        {
            Assert.Empty(await panes.CloseInteractiveAsync(pane, false, CancellationToken.None));
        }
        Assert.Single(Methods, method => method == "terminal.send");
        Assert.DoesNotContain("terminal.kill", Methods);
    }

    [PlatformFact(Needs.Unix | Needs.Python3)]
    public async Task CanceledSend_RechecksOwnershipBeforeInterruptingAndNeverRetriesOrConfirmsADialog()
    {
        var panes = Panes();
        var pane = Assert.IsType<TmuxInteractivePane>((await panes.OpenInteractiveAsync(Request, CancellationToken.None)).Pane);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            foreach (var mode in new[] { "working", "keep", "draft", "manual" })
            {
                var marker = Path.Combine(_root, "sending");
                File.Delete(marker);
                Mode("sending");
                using var cancel = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                var paste = panes.SendAsync(pane, Secret, () => mode is "working" or "keep", cancel.Token);
                while (!File.Exists(marker)) await Task.Delay(10, timeout.Token);
                Mode(mode);
                cancel.Cancel();
                Assert.NotNull(await paste);
            }
            Assert.Equal(4, Methods.Count(method => method == "terminal.send"));
            Assert.Single(Methods, method => method == "terminal.interrupt");
            Assert.DoesNotContain("terminal.keys", Methods);
            Assert.Equal(["terminal.get", "terminal.send", "terminal.get", "terminal.interrupt"], Methods[1..5]);
        }
        finally
        {
            Mode("normal");
            await panes.CloseInteractiveAsync(pane, true, CancellationToken.None);
        }
    }

    [PlatformFact(Needs.Unix | Needs.Python3)]
    public async Task SendDeadline_DoesNotInterruptAQueuedDraftOrAnUnacknowledgedTurn()
    {
        Mode("sending");
        var hc = WriteHc(Hc);
        var panes = new HerdrCorePanes(hc, "t7", ["dotnet"]) { SendTimeout = TimeSpan.FromSeconds(1) };
        var pane = Assert.IsType<TmuxInteractivePane>((await panes.OpenInteractiveAsync(Request, default)).Pane);
        try
        {
            Assert.NotNull(await panes.SendAsync(pane, Secret, () => true, CancellationToken.None));
            Assert.True(File.Exists(Path.Combine(_root, "sending")));
            Assert.Equal(["terminal.run", "terminal.get", "terminal.send"], Methods);
        }
        finally
        {
            await panes.CloseInteractiveAsync(pane, true, default);
        }
    }

    [PlatformFact(Needs.Unix | Needs.Python3)]
    public async Task FailedLaunch_RejectsRemoteAndParentAddresses_AndNeverKillsThem()
    {
        var panes = Panes();
        foreach (var mode in new[] { "self", "remote" })
        {
            Mode(mode);
            var opening = await panes.OpenInteractiveAsync(Request, CancellationToken.None);
            Assert.Null(opening.Pane);
            Assert.Single(opening.Failures);
        }
        Assert.Equal(["terminal.run", "terminal.run"], Methods);
        Assert.Equal(2, Calls.Select(c => c.GetProperty("params").GetProperty("labels").GetRawText()).Distinct().Count());
        Assert.All(Calls, c => Assert.False(Directory.Exists(Path.GetDirectoryName(c.GetProperty("params").GetProperty("argv")[1].GetString()!))));
    }

    [PlatformFact(Needs.Unix | Needs.Python3)]
    public async Task CancelDuringLauncherHandshake_ClosesTheVerifiedTerminalAndDeletesSecrets()
    {
        var panes = Panes("wait");
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var opening = panes.OpenInteractiveAsync(Request, cancel.Token);
        while (!File.Exists(Path.Combine(_root, "terminal"))) await Task.Delay(10, cancel.Token);
        var script = Assert.Single(Calls).GetProperty("params").GetProperty("argv")[1].GetString()!;
        while (!File.Exists(script + ".go")) await Task.Delay(10, cancel.Token);
        cancel.Cancel();
        Assert.Null((await opening).Pane);
        Assert.False(Directory.Exists(Path.GetDirectoryName(script)));
        Assert.Equal(["terminal.run", "terminal.get", "terminal.kill"], Methods);
    }

    [Fact]
    public void PathResolution_AsksForTheNativeExecutableName()
    {
        var name = OperatingSystem.IsWindows() ? "hc.exe" : "hc";
        var path = TestScripts.WriteExecutable(Path.Combine(_root, name), "#!/bin/sh\nexit 0");
        Assert.Equal(ProjectTrust.Canonical(path), HerdrCorePanes.ResolveHc(Project, requested => requested == name ? path : null));
    }

    [PlatformFact(Needs.Unix)]
    public void PathResolution_RejectsProjectControlledLinksAndRelativeEntries()
    {
        var binary = TestScripts.WriteExecutable(Hc, "#!/bin/sh\nexit 0");
        Assert.Equal(ProjectTrust.Canonical(binary), HerdrCorePanes.ResolveHc(Project, _ => binary));
        Assert.Null(HerdrCorePanes.ResolveHc(Project, _ => "hc"));
        var link = File.CreateSymbolicLink(Path.Combine(Project, "hc"), binary);
        Assert.Null(HerdrCorePanes.ResolveHc(Project, _ => link.FullName));
        var local = TestScripts.WriteExecutable(Path.Combine(Project, "local"), "#!/bin/sh\nexit 0");
        var outside = File.CreateSymbolicLink(Path.Combine(_root, "link"), local);
        Assert.Null(HerdrCorePanes.ResolveHc(Project, _ => outside.FullName));
    }

    [Fact]
    public void HcConnection_PinsTheTerminalEndpoint_ButDoesNotActAsTheParent()
    {
        var start = new System.Diagnostics.ProcessStartInfo();
        start.Environment.Clear();
        start.Environment["HC_TERMINAL_ID"] = "t7";
        start.Environment["HC_TERMINAL_SOCKET"] = Hc;
        start.Environment["HC_SOCKET"] = "other";
        start.Environment["OSC7577_TOKEN"] = Secret;
        HcConnection.Configure(start);
        Assert.Equal(Hc, start.Environment["HC_SOCKET"]);
        Assert.False(start.Environment.ContainsKey("HC_TERMINAL_ID"));
        Assert.False(start.Environment.ContainsKey("HC_TERMINAL_SOCKET"));
        Assert.False(start.Environment.ContainsKey("OSC7577_TOKEN"));
        start.Environment["HC_TERMINAL_SOCKET"] = "./socket";
        Assert.Throws<IOException>(() => HcConnection.Configure(start));
    }

    private sealed class NoViewers : ITmuxRunner
    {
        public Task<TmuxResult> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken) => Task.FromResult(TmuxResult.Failure("offline"));
    }

    [Theory]
    [InlineData("legacy", typeof(HerdrPanes))]
    [InlineData("core", typeof(HerdrCorePanes))]
    [InlineData("agy", typeof(HerdrCorePanes))]
    [InlineData("tmux", typeof(HerdrCorePanes))]
    [InlineData("missing", typeof(TmuxPanes))]
    [InlineData("core-disabled", null)]
    [InlineData("restricted", null)]
    [InlineData("default", null)]
    [InlineData("remote", null)]
    public async Task Repl_UsesOnlyOptedInLocalBackends_InPrecedenceOrder(string mode, Type? expected)
    {
        var hc = TestScripts.WriteExecutable(Hc, "#!/bin/sh\nexit 1");
        var settings = new Settings(DefaultProfile: "test", Profiles: [new("test", Model: "m", Endpoint: "https://example.com/v1", ApiKey: "key", PromptVariant: "glm")],
            Jev: new JevSettings(ApiKey: ""), Tmux: new TmuxSettings(mode is "tmux" or "missing"),
            Agents: new AgentsSettings(Claude: new ClaudeRunnerSettings(mode != "agy"), Agy: new AgyRunnerSettings(mode == "agy")),
            Herdr: new HerdrSettings(Panes: mode != "default", Core: mode != "core-disabled")) { Restricted = mode == "restricted" };
        var options = new ReplOptions
        {
            SessionFolder = Path.Combine(_root, "sessions"), UserHomeOverride = _root, XdgConfigHomeOverride = _root,
            ResolveExecutable = name => name switch { "hc" when mode != "missing" => hc, "tmux" => "/fake/tmux", _ => null },
            HerdrEnvironment = key => key == "HC_TERMINAL_ID" ? mode == "remote" ? "other/t7" : "t7" : mode == "legacy" ? HerdrReporterTests.InsideHerdr(key) : null,
            TmuxEnvironment = key => key == "TMUX_PANE" ? "%0" : "socket", TmuxRunner = new NoViewers(),
            HerdrRunner = new HerdrReporterTests.FakeHerdr(), HerdrPaneRunner = new NoViewers()
        };
        using var terminal = new ConsoleTerminal(TextReader.Null, TextWriter.Null, TextWriter.Null, _ => { }, width: 120);
        await using var repl = await TestRepl.CreateAsync(Project, settings, settings.ProfileNamed("test"), terminal, options);
        Assert.Equal(0, await repl.RunAsync());
        if (OperatingSystem.IsWindows()) expected = mode is "tmux" or "missing" ? typeof(TmuxPanes) : null;
        Assert.Equal(expected, repl.InteractivePanes?.GetType());
    }
}
