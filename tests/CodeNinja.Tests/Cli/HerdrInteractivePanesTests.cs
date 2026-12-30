using System.Diagnostics;
using CodeNinja.Cli;
using CodeNinja.Tests.Session;

namespace CodeNinja.Tests.Cli;

public sealed class HerdrInteractivePanesTests : IDisposable
{
    private const string Secret = "private 'token'\n$(touch injected); $HOME\t☀";
    private readonly string _root = Directory.CreateTempSubdirectory("cn-herdr-runner'").FullName;
    private readonly Runner _runner = new();
    private readonly List<(string? Text, IReadOnlyList<string> Keys)> _input = [];
    private readonly List<(string Id, string Terminal)> _closed = [];

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private sealed class Runner : ITmuxRunner
    {
        public string Terminal { get; set; } = "term_original";
        public List<string[]> Calls { get; } = [];
        public Func<string[], TmuxResult?>? Respond { get; set; }
        public string LaunchVariable => Calls.First(args => args[1] == "split")[^1];
        public string Script => LaunchVariable.Split('=', 2)[1];

        public Task<TmuxResult> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
        {
            var args = arguments.ToArray();
            Calls.Add(args);
            return Task.FromResult(Respond?.Invoke(args) ?? args switch
            {
                ["pane", "split" or "get", ..] => TmuxResult.Success("{\"result\":{\"pane\":{\"pane_id\":\"w1:p2\",\"terminal_id\":\"" + Terminal + "\"}}}"),
                ["pane", "read", "w1:p2", "--source", "visible", "--format", "text", "--raw"] => TmuxResult.Success("visible screen"),
                ["pane", "layout", ..] => TmuxResult.Failure("layout not available"),
                _ => throw new InvalidOperationException(string.Join(' ', args))
            });
        }
    }

    private TmuxInteractiveRequest Request => new("private title", _root, ["/bin/sh", "-c", "printf %s \"$1\" >received", "sh", Secret]);

    private HerdrPanes Panes(Func<string, CancellationToken, Task<TmuxFailure?>>? launch = null) => new(_runner, "w1:p1", ["dotnet", "CodeNinja.dll"], 123, "/socket")
    {
        SendInput = (socket, id, terminal, text, keys, token) =>
        {
            Assert.Equal(("/socket", "w1:p2", "term_original"), (socket, id, terminal));
            _input.Add((text, keys));
            if (_input.Count == 1)
            {
                Assert.Equal(["Enter"], keys);
                if (launch is not null)
                {
                    return launch(text!, token);
                }

                File.WriteAllText(_runner.Script + ".ready", "");
            }

            return Task.FromResult<TmuxFailure?>(null);
        },
        CloseTerminal = (socket, id, terminal, token) =>
        {
            Assert.Equal("/socket", socket);
            Assert.False(token.IsCancellationRequested);
            _closed.Add((id, terminal));
            return Task.FromResult<TmuxFailure?>(null);
        }
    };

    [PlatformFact(Needs.Unix)]
    public async Task PrivateLauncher_ExecutesLiteralArgvInProject_WithoutPassingTitleOrArgumentsThroughHerdr()
    {
        var panes = Panes(async (command, token) =>
        {
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(_runner.Script));
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(Path.GetDirectoryName(_runner.Script)!));
            }

            var start = new ProcessStartInfo("/bin/sh") { ArgumentList = { "-c", command } };
            start.Environment.Clear();
            var variable = _runner.LaunchVariable.Split('=', 2);
            start.Environment[variable[0]] = variable[1];
            using var shell = Process.Start(start)!;
            await shell.WaitForExitAsync(token);
            Assert.Equal(0, shell.ExitCode);
            Assert.False(File.Exists(_runner.Script));
            return null;
        });
        Assert.Equal(["dotnet", "CodeNinja.dll"], panes.OwnCommand);
        var opening = await panes.OpenInteractiveAsync(Request, CancellationToken.None);
        Assert.Empty(opening.Failures);
        Assert.Equal("w1:p2", opening.Pane?.Id);
        var split = Assert.Single(_runner.Calls);
        Assert.Equal(["pane", "split", "--no-focus", "--direction", "right", "--pane", "w1:p1", "--env"], split[..^1]);
        Assert.Matches("^CN_[a-f0-9]+=/", split[^1]);
        Assert.DoesNotContain(Secret, split[^1]);
        Assert.DoesNotContain(Request.Title, split[^1]);
        Assert.Matches("^test -n \"\\$CN_[a-f0-9]+\" && exec /bin/sh \"\\$CN_[a-f0-9]+\"$", Assert.Single(_input).Text!);
        Assert.Equal(Secret, File.ReadAllText(Path.Combine(_root, "received")));
        Assert.False(File.Exists(Path.Combine(_root, "injected")));
        Assert.False(Directory.Exists(Path.GetDirectoryName(_runner.Script)));
        await panes.CloseInteractiveAsync(opening.Pane!, false, CancellationToken.None);
        Assert.Empty(_closed);
    }

    [PlatformFact(Needs.Unix)]
    public async Task InteractiveInput_UsesCheckedSocket_NotCli_RejectsControlsAndForeignHandles()
    {
        var panes = Panes();
        var pane = (await panes.OpenInteractiveAsync(Request, CancellationToken.None)).Pane!;
        await panes.CloseAllAsync(CancellationToken.None);
        Assert.Equal(TmuxPaneState.Alive, await panes.PaneStateAsync(pane, CancellationToken.None));
        Assert.Equal("visible screen", await panes.CaptureAsync(pane, CancellationToken.None));
        Assert.Null(await panes.PasteAsync(pane, "unused", "one\r\ntwo\tthree", CancellationToken.None));
        Assert.Null(await panes.TypeAsync(pane, "/exit", CancellationToken.None));
        Assert.Null(await panes.SendKeysAsync(pane, ["Escape"], CancellationToken.None));
        Assert.Equal("one\ntwo\tthree", _input[1].Text);
        Assert.Equal(["Enter"], _input[1].Keys);
        Assert.Equal("/exit", _input[2].Text);
        Assert.Equal(["Enter"], _input[2].Keys);
        Assert.Null(_input[3].Text);
        Assert.Equal(["Escape"], _input[3].Keys);
        foreach (var text in new[] { "\x1b[201~", "\0", "\r", "\u009b", "\x03", "\x7f" })
        {
            Assert.NotNull(await panes.PasteAsync(pane, "unused", text, CancellationToken.None));
        }

        var fake = new TmuxInteractivePane(pane.Id);
        Assert.NotNull(await panes.TypeAsync(fake, "/exit", CancellationToken.None));
        Assert.Null(await panes.CaptureAsync(fake, CancellationToken.None));
        await panes.CloseInteractiveAsync(fake, true, CancellationToken.None);
        Assert.Empty(_closed);
        await panes.CloseInteractiveAsync(pane, true, CancellationToken.None);
        await panes.CloseInteractiveAsync(pane, true, CancellationToken.None);
        Assert.Equal((pane.Id, "term_original"), Assert.Single(_closed));
        Assert.Equal(TmuxPaneState.Gone, await panes.PaneStateAsync(pane, CancellationToken.None));
        Assert.NotNull(await panes.SendKeysAsync(pane, ["Enter"], CancellationToken.None));
        Assert.Equal(4, _input.Count);
        Assert.All(_runner.Calls, call => Assert.Contains(call[1], new[] { "split", "get", "read" }));
    }

    [PlatformFact(Needs.Unix)]
    public async Task Capture_DiscardsScreenIfTerminalChangesDuringRead_AndMissingPaneIsGone()
    {
        var panes = Panes();
        var pane = (await panes.OpenInteractiveAsync(Request, CancellationToken.None)).Pane!;
        _runner.Respond = args =>
        {
            if (args[1] == "read") _runner.Terminal = "term_other";
            return null;
        };
        Assert.Null(await panes.CaptureAsync(pane, CancellationToken.None));
        Assert.Equal(TmuxPaneState.Gone, await panes.PaneStateAsync(pane, CancellationToken.None));
        Assert.Null(await panes.CaptureAsync(pane, CancellationToken.None));
        Assert.Single(_runner.Calls, args => args[1] == "read");
        var attempts = 0;
        _runner.Respond = _ => ++attempts == 1 ? TmuxResult.Failure("timed out") : null;
        _runner.Terminal = "term_original";
        Assert.Equal(TmuxPaneState.Alive, await panes.PaneStateAsync(pane, CancellationToken.None));
        Assert.Equal(2, attempts);
        _runner.Respond = _ => TmuxResult.Failure("timed out");
        Assert.Null(await panes.PaneStateAsync(pane, CancellationToken.None));
        _runner.Respond = _ => TmuxResult.Failure("{\"error\":{\"code\":\"pane_not_found\"}}");
        Assert.Equal(TmuxPaneState.Gone, await panes.PaneStateAsync(pane, CancellationToken.None));
        await panes.CloseInteractiveAsync(pane, false, CancellationToken.None);
        Assert.Empty(_closed);
    }

    [PlatformFact(Needs.Unix)]
    public async Task CanceledAfterSplit_ClosesOnlyTheVerifiedTerminal_WithoutLaunching()
    {
        using var cancel = new CancellationTokenSource();
        _runner.Respond = _ => { cancel.Cancel(); return null; };
        var opening = await Panes().OpenInteractiveAsync(Request, cancel.Token);
        Assert.Null(opening.Pane);
        Assert.Empty(_input);
        Assert.Equal(("w1:p2", "term_original"), Assert.Single(_closed));
        Assert.False(Directory.Exists(Path.GetDirectoryName(_runner.Script)));
    }

    [PlatformFact(Needs.Unix)]
    public async Task QueuedLaunch_WaitsForShellReplacement_AndCancellationCleansUp()
    {
        using var cancel = new CancellationTokenSource();
        var panes = Panes((_, _) => Task.FromResult<TmuxFailure?>(null));
        var opening = panes.OpenInteractiveAsync(Request, cancel.Token);
        Assert.Single(_input);
        Assert.False(opening.IsCompleted);
        cancel.Cancel();
        Assert.Null((await opening).Pane);
        Assert.Equal(("w1:p2", "term_original"), Assert.Single(_closed));
        Assert.False(Directory.Exists(Path.GetDirectoryName(_runner.Script)));
    }

    [PlatformFact(Needs.Unix)]
    public async Task FailedLaunch_NotRetried_AndDuplicateOwnedPaneNeverReceivesAnotherLaunch()
    {
        var failure = new TmuxFailure("pane input", "failed");
        var failed = await Panes((_, _) => Task.FromResult<TmuxFailure?>(failure)).OpenInteractiveAsync(Request, CancellationToken.None);
        Assert.Null(failed.Pane);
        Assert.Equal(failure, Assert.Single(failed.Failures));
        Assert.Single(_input);
        Assert.Single(_closed);
        Assert.False(Directory.Exists(Path.GetDirectoryName(_runner.Script)));

        _runner.Calls.Clear();
        _input.Clear();
        var panes = Panes();
        var pane = (await panes.OpenInteractiveAsync(Request, CancellationToken.None)).Pane!;
        var duplicate = await panes.OpenInteractiveAsync(Request, CancellationToken.None);
        Assert.Null(duplicate.Pane);
        Assert.Single(_input);
        Assert.Single(_closed);
        Assert.Equal(TmuxPaneState.Alive, await panes.PaneStateAsync(pane, CancellationToken.None));
        await panes.CloseInteractiveAsync(pane, false, CancellationToken.None);
    }
}
