using System.Text;
using CodeNinja.Cli;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// The pieces of the sub-agent tmux panes below the REPL: the hidden <c>tmux-pane</c> viewer's core (a growing feed,
/// a parent that is gone, a missing feed, the shutdown token), the startup check with an injected environment and
/// resolver, the viewer's command line, and the production tmux runner on a fake <c>tmux</c> script.
/// </summary>
public sealed class TmuxPaneCommandTests : IDisposable
{
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(10);
    private readonly string _root = Directory.CreateTempSubdirectory("cn-tmux-pane-").FullName;

    public void Dispose() => Directory.Delete(_root, true);

    private string FeedPath => Path.Combine(_root, "parent.1.pane");

    /// <summary>A stream that collects what is written to it and can be read while it is written.</summary>
    private sealed class Collected : Stream
    {
        private readonly MemoryStream _bytes = new();
        private readonly Lock _lock = new();

        public string Text
        {
            get { lock (_lock) return Encoding.UTF8.GetString(_bytes.ToArray()); }
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            lock (_lock) _bytes.Write(buffer, offset, count);
        }

        public override void Flush() { }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private static async Task Until(Func<bool> condition)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition()) await Task.Delay(10, deadline.Token);
    }

    [Fact]
    public async Task Viewer_CopiesTheFeedAsItGrows_ThenTheRestOnceTheParentIsGone()
    {
        await using var writer = new FileStream(FeedPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read | FileShare.Delete);
        var output = new Collected();
        using var error = new StringWriter();
        bool alive = true;

        var viewer = TmuxPaneCommand.RunAsync(FeedPath, () => Volatile.Read(ref alive), output, error, Poll, CancellationToken.None);

        await writer.WriteAsync("Agent p.1: started: é ✓\n"u8.ToArray());
        await writer.FlushAsync();
        await Until(() => output.Text.EndsWith("✓\n", StringComparison.Ordinal));
        Assert.False(viewer.IsCompleted);

        await writer.WriteAsync("child text\nAgent p.1: completed (0 tool calls)\n"u8.ToArray());
        await writer.FlushAsync();
        Volatile.Write(ref alive, false);

        Assert.Equal(0, await viewer.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal("Agent p.1: started: é ✓\nchild text\nAgent p.1: completed (0 tool calls)\n", output.Text);
        Assert.Equal(string.Empty, error.ToString());
    }

    [Fact]
    public async Task Viewer_ParentGone_PrintsTheWholeFeedAndExits0()
    {
        await File.WriteAllTextAsync(FeedPath, "whole\nfeed\n");
        var output = new Collected();
        using var error = new StringWriter();

        Assert.Equal(0, await TmuxPaneCommand.RunAsync(FeedPath, () => false, output, error, Poll, CancellationToken.None));

        Assert.Equal("whole\nfeed\n", output.Text);
        Assert.Equal(string.Empty, error.ToString());
    }

    [Fact]
    public async Task Viewer_NoFeed_WritesOneErrorLineAndExits1()
    {
        var output = new Collected();
        using var error = new StringWriter();

        Assert.Equal(1, await TmuxPaneCommand.RunAsync(FeedPath, () => true, output, error, Poll, CancellationToken.None));

        string line = Assert.Single(error.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.StartsWith($"error: cannot read {FeedPath}: ", line);
        Assert.Equal(string.Empty, output.Text);
    }

    [Fact]
    public async Task Viewer_HonorsTheShutdownToken()
    {
        await File.WriteAllTextAsync(FeedPath, "line\n");
        var output = new Collected();
        using var cancel = new CancellationTokenSource();

        var viewer = TmuxPaneCommand.RunAsync(FeedPath, () => true, output, TextWriter.Null, Poll, cancel.Token);
        await Until(() => output.Text == "line\n");
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => viewer.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void IsRunning_TellsAProcessThatRunsFromOneThatDoesNot()
    {
        Assert.True(TmuxPaneCommand.IsRunning(Environment.ProcessId));
        Assert.False(TmuxPaneCommand.IsRunning(int.MaxValue));
    }

    private static Func<string, string?> Environment_(string? tmux, string? pane = "%3") => name => name switch
    {
        "TMUX" => tmux,
        "TMUX_PANE" => pane,
        _ => null
    };

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Check_TmuxUnset_GivesNoPanes_AndANoteThatCodeNinjaIsNotInsideTmux(string? tmux)
    {
        var check = TmuxPanes.Check(Environment_(tmux), _ => "/usr/bin/tmux", "/usr/local/bin/codeninja", null);

        Assert.Null(check.Panes);
        Assert.Equal("tmux.enabled is on, but CodeNinja is not running inside tmux (TMUX is not set), so sub-agents get no panes", check.Note);
    }

    [Fact]
    public void Check_NoTmuxExecutable_GivesNoPanes_AndANoteNamingIt()
    {
        string? asked = null;
        var check = TmuxPanes.Check(Environment_("/tmp/tmux-1000/default,1,0"), name => { asked = name; return null; }, "/usr/local/bin/codeninja", null);

        Assert.Equal("tmux", asked);
        Assert.Null(check.Panes);
        Assert.Equal("tmux.enabled is on, but no tmux executable was found on PATH, so sub-agents get no panes", check.Note);
    }

    [Fact]
    public void Check_NoProcessPath_GivesNoPanes_AndANoteNamingIt()
    {
        var check = TmuxPanes.Check(Environment_("/tmp/tmux-1000/default,1,0"), _ => "/usr/bin/tmux", null, null);

        Assert.Null(check.Panes);
        Assert.Equal("tmux.enabled is on, but the path of CodeNinja's own executable is unknown, so sub-agents get no panes", check.Note);
    }

    // The note names the keys that are on and what they lose; tmux.enabled alone keeps its text.
    [Theory]
    [InlineData(true, false, null, "tmux.enabled is on, but CodeNinja is not running inside tmux (TMUX is not set), so sub-agents get no panes")]
    [InlineData(false, true, null, "tmux.statusPane is on, but CodeNinja is not running inside tmux (TMUX is not set), so no status pane opens")]
    [InlineData(true, true, null, "tmux.enabled and tmux.statusPane are on, but CodeNinja is not running inside tmux (TMUX is not set), so sub-agents get no panes and no status pane opens")]
    [InlineData(false, true, "no-tmux", "tmux.statusPane is on, but no tmux executable was found on PATH, so no status pane opens")]
    [InlineData(true, true, "no-tmux", "tmux.enabled and tmux.statusPane are on, but no tmux executable was found on PATH, so sub-agents get no panes and no status pane opens")]
    [InlineData(false, true, "no-path", "tmux.statusPane is on, but the path of CodeNinja's own executable is unknown, so no status pane opens")]
    [InlineData(true, true, "no-path", "tmux.enabled and tmux.statusPane are on, but the path of CodeNinja's own executable is unknown, so sub-agents get no panes and no status pane opens")]
    public void Check_FailedCheck_TheNoteNamesTheKeysThatAreOn(bool agentPanes, bool statusPane, string? failing, string note)
    {
        var check = TmuxPanes.Check(
            Environment_(failing is null ? null : "/tmp/tmux-1000/default,1,0"),
            _ => failing == "no-tmux" ? null : "/usr/bin/tmux",
            failing == "no-path" ? null : "/usr/local/bin/codeninja",
            null,
            agentPanes: agentPanes,
            statusPane: statusPane);

        Assert.Null(check.Panes);
        Assert.Equal(note, check.Note);
    }

    [Fact]
    public async Task StatusPane_SplitsAFullWidthStripAtTheBottom_TitlesIt_WritesWholeFrames_AndCloseDeletesItsFiles()
    {
        var commands = new List<string[]>();
        var panes = new TmuxPanes(new RecordingRunner(commands), "%3", ["/usr/local/bin/codeninja"], 42);
        string file = Path.Combine(_root, "status-42.pane");

        var opening = await panes.OpenStatusAsync(new TmuxStatusRequest(file), CancellationToken.None);

        var pane = Assert.IsType<TmuxStatusPane>(opening.Pane);
        Assert.Empty(opening.Failures);
        Assert.Equal(
            ["split-window", "-d", "-v", "-f", "-l", "2", "-t", "%3", "-P", "-F", "#{pane_id} #{pane_width}", "--", "/usr/local/bin/codeninja", "tmux-status", file, "42"],
            commands[0]);
        Assert.Equal(["select-pane", "-t", "%9", "-T", "Status"], commands[1]);
        Assert.Equal("%9", pane.Id);
        Assert.Equal("", await File.ReadAllTextAsync(file));

        pane.Write("one\ntwo\n");
        Assert.Equal("one\ntwo\n", await File.ReadAllTextAsync(file));
        Assert.False(File.Exists(file + ".tmp"));

        // The same text is not written again: a file changed behind its back stays as it is.
        await File.WriteAllTextAsync(file, "other\n");
        pane.Write("one\ntwo\n");
        Assert.Equal("other\n", await File.ReadAllTextAsync(file));

        // Neither a sweep nor a chat close touches it.
        Assert.Empty(await panes.CloseAllAsync(CancellationToken.None));
        Assert.Empty(await panes.CloseChatAsync(CancellationToken.None));
        Assert.Equal(2, commands.Count);

        await File.WriteAllTextAsync(file + ".tmp", "left over");
        Assert.Empty(await panes.CloseStatusAsync(CancellationToken.None));
        Assert.Equal(["kill-pane", "-t", "%9"], commands[2]);
        Assert.False(File.Exists(file));
        Assert.False(File.Exists(file + ".tmp"));

        // Closed: a write is dropped.
        pane.Write("late\n");
        Assert.False(File.Exists(file));
    }

    [Fact]
    public async Task StatusPane_IsNeverASplitTarget_TheFirstChildPaneStillSplitsTheMainPane()
    {
        var commands = new List<string[]>();
        var panes = new TmuxPanes(new RecordingRunner(commands), "%0", ["/usr/local/bin/codeninja"], 42);

        Assert.NotNull((await panes.OpenStatusAsync(new TmuxStatusRequest(Path.Combine(_root, "status-42.pane")), CancellationToken.None)).Pane);
        var opening = await panes.OpenAsync(new TmuxPaneRequest(FeedPath, "Agent p.1: look", false, _root), CancellationToken.None);

        Assert.NotNull(opening.Pane);
        Assert.Equal(["split-window", "-d", "-h", "-f", "-t", "%0"], commands[2][..6]);
        await panes.CloseAllAsync(CancellationToken.None);
        Assert.Equal(["kill-pane", "-t", "%9"], commands[^1]);
        Assert.Single(commands, c => c[0] == "kill-pane");
        await panes.CloseStatusAsync(CancellationToken.None);
    }

    [Fact]
    public async Task StatusPane_SplitFails_OpensNoPane_AndLeavesNoFile()
    {
        var commands = new List<string[]>();
        var panes = new TmuxPanes(new RecordingRunner(commands, split: TmuxResult.Failure("no space for new pane")), "%0", ["/usr/local/bin/codeninja"], 42);
        string file = Path.Combine(_root, "status-42.pane");

        var opening = await panes.OpenStatusAsync(new TmuxStatusRequest(file), CancellationToken.None);

        Assert.Null(opening.Pane);
        Assert.Equal([new TmuxFailure("split-window", "no space for new pane")], opening.Failures);
        Assert.Equal(["split-window"], commands.Select(c => c[0]));
        Assert.False(File.Exists(file));
        Assert.Empty(await panes.CloseStatusAsync(CancellationToken.None));
        Assert.Single(commands);
    }

    [Fact]
    public async Task StatusPane_TitleFails_TheStripIsKilled_AndNoPaneOpens()
    {
        var commands = new List<string[]>();
        var panes = new TmuxPanes(new RecordingRunner(commands, title: TmuxResult.Failure("can't set the title")), "%0", ["/usr/local/bin/codeninja"], 42);
        string file = Path.Combine(_root, "status-42.pane");

        var opening = await panes.OpenStatusAsync(new TmuxStatusRequest(file), CancellationToken.None);

        Assert.Null(opening.Pane);
        Assert.Equal([new TmuxFailure("select-pane", "can't set the title")], opening.Failures);
        Assert.Equal(["split-window", "select-pane", "kill-pane"], commands.Select(c => c[0]));
        Assert.False(File.Exists(file));
    }

    [Fact]
    public async Task StatusPane_FileCannotBeCreated_RunsNoCommand()
    {
        var commands = new List<string[]>();
        var panes = new TmuxPanes(new RecordingRunner(commands), "%0", ["/usr/local/bin/codeninja"], 42);
        string file = Path.Combine(_root, "missing-folder", "status-42.pane");

        var opening = await panes.OpenStatusAsync(new TmuxStatusRequest(file), CancellationToken.None);

        Assert.Null(opening.Pane);
        var failure = Assert.Single(opening.Failures);
        Assert.Equal("split-window", failure.Command);
        Assert.StartsWith($"cannot create {file}: ", failure.Error);
        Assert.Empty(commands);
    }

    [Fact]
    public async Task Check_InsideTmuxWithAnExecutable_GivesPanesThatSplitTheMainPane()
    {
        var commands = new List<string[]>();
        var runner = new RecordingRunner(commands);

        var check = TmuxPanes.Check(Environment_("/tmp/tmux-1000/default,1,0"), _ => "/usr/bin/tmux", "/usr/local/bin/codeninja", null, runner);

        Assert.Null(check.Note);
        var panes = Assert.IsType<TmuxPanes>(check.Panes);
        var opening = await panes.OpenAsync(new TmuxPaneRequest(FeedPath, "Agent p.1: look", false, _root), CancellationToken.None);
        Assert.NotNull(opening.Pane);
        Assert.Empty(opening.Failures);
        Assert.Equal(
            ["split-window", "-d", "-h", "-f", "-t", "%3", "-P", "-F", "#{pane_id} #{pane_width}", "--", "/usr/local/bin/codeninja", "tmux-pane", FeedPath,
                Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture)],
            commands[0]);
        Assert.Equal(["select-pane", "-t", "%9", "-T", "Agent p.1: look"], commands[1]);

        opening.Pane.Finish("Agent p.1: completed (0 tool calls)");
        Assert.Empty(await panes.CloseAllAsync(CancellationToken.None));
        Assert.Equal(["kill-pane", "-t", "%9"], commands[2]);
        Assert.False(File.Exists(FeedPath));
    }

    [Fact]
    public async Task Panes_WithoutAMainPane_SplitTmuxsCurrentPane()
    {
        var commands = new List<string[]>();
        var panes = new TmuxPanes(new RecordingRunner(commands), null, ["/usr/local/bin/codeninja"], 42);

        var opening = await panes.OpenAsync(new TmuxPaneRequest(FeedPath, "Agent p.1: look", false, _root), CancellationToken.None);

        Assert.NotNull(opening.Pane);
        Assert.Equal(["split-window", "-d", "-h", "-f", "-P"], commands[0][..5]);
        await panes.CloseAllAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Panes_DoubleEveryHashInTheTitle_SoTmuxShowsItAsWritten()
    {
        var commands = new List<string[]>();
        var panes = new TmuxPanes(new RecordingRunner(commands), "%0", ["/usr/local/bin/codeninja"], 42);

        var opening = await panes.OpenAsync(new TmuxPaneRequest(FeedPath, "Agent p.1: show #{pane_id} ##x #(date)", false, _root), CancellationToken.None);

        Assert.NotNull(opening.Pane);
        Assert.Equal(["select-pane", "-t", "%9", "-T", "Agent p.1: show ##{pane_id} ####x ##(date)"], commands[1]);
        await panes.CloseAllAsync(CancellationToken.None);
    }

    private sealed class RecordingRunner(List<string[]> commands, TmuxResult? split = null, TmuxResult? title = null) : ITmuxRunner
    {
        public Task<TmuxResult> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
        {
            commands.Add(arguments.ToArray());
            return Task.FromResult(arguments[0] switch
            {
                "split-window" => split ?? TmuxResult.Success("%9 120\n"),
                "select-pane" => title ?? TmuxResult.Success(),
                _ => TmuxResult.Success()
            });
        }
    }

    [Theory]
    [InlineData("/home/u/.dotnet/tools/codeninja", "/home/u/.dotnet/tools/.store/codeninja/CodeNinja.dll", new[] { "/home/u/.dotnet/tools/codeninja" })]
    [InlineData("/usr/lib/dotnet/dotnet", "/src/bin/CodeNinja.dll", new[] { "/usr/lib/dotnet/dotnet", "/src/bin/CodeNinja.dll" })]
    [InlineData("/opt/dotnet/Dotnet.exe", "/src/bin/CodeNinja.DLL", new[] { "/opt/dotnet/Dotnet.exe", "/src/bin/CodeNinja.DLL" })]
    [InlineData("/usr/lib/dotnet/dotnet", "/usr/lib/dotnet/dotnet", new[] { "/usr/lib/dotnet/dotnet" })]
    [InlineData("/usr/lib/dotnet/dotnet", null, new[] { "/usr/lib/dotnet/dotnet" })]
    public void ViewerCommand_IsTheProcessPath_PlusTheEntryDllAfterADotnetHost(string processPath, string? entryPath, string[] expected)
    {
        Assert.Equal(expected, TmuxPanes.ViewerCommand(processPath, entryPath));
    }

    /// <summary>A fake <c>tmux</c> that prints its arguments and exits as the first one says.</summary>
    private string FakeTmux()
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        string path = Path.Combine(_root, "tmux");
        File.WriteAllText(path, """
            #!/usr/bin/env bash
            case "$1" in
              ok) printf '%s|' "$@"; echo ;;
              fail) echo 'no space for new pane' >&2; echo 'second line' >&2; exit 1 ;;
              silent) exit 3 ;;
              load-buffer) printf 'stdin:'; cat ;;
            esac
            """);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    [Fact]
    public async Task ProcessRunner_PassesArgumentsWithoutAShell_AndReportsTheFirstStderrLineOrTheExitCode()
    {
        if (OperatingSystem.IsWindows()) return;
        var runner = new TmuxProcessRunner(FakeTmux());

        var ok = await runner.RunAsync(["ok", "#{pane_id} #{pane_width}", "$HOME; echo x"], CancellationToken.None);
        var fail = await runner.RunAsync(["fail"], CancellationToken.None);
        var silent = await runner.RunAsync(["silent"], CancellationToken.None);
        var missing = await new TmuxProcessRunner(Path.Combine(_root, "no-tmux")).RunAsync(["kill-pane"], CancellationToken.None);

        Assert.Equal(TmuxResult.Success("ok|#{pane_id} #{pane_width}|$HOME; echo x|\n"), ok);
        Assert.Equal(TmuxResult.Failure("no space for new pane"), fail);
        Assert.Equal(TmuxResult.Failure("exited with code 3"), silent);
        Assert.False(missing.Succeeded);
        Assert.StartsWith("cannot start tmux: ", missing.Error);
    }

    /// <summary>The stdin overload hands its text to the command's stdin, as <c>load-buffer -</c> reads it, whole and as UTF-8.</summary>
    [Fact]
    public async Task ProcessRunner_PassesStandardInput()
    {
        if (OperatingSystem.IsWindows()) return;
        var runner = new TmuxProcessRunner(FakeTmux());

        var loaded = await runner.RunAsync(["load-buffer", "-b", "b", "-"], "line one\nzwei ✓\n", CancellationToken.None);

        Assert.Equal(TmuxResult.Success("stdin:line one\nzwei ✓\n"), loaded);
    }
}

/// <summary>
/// The hidden <c>codeninja tmux-pane</c> command through <see cref="ProgramHarness"/>: it prints a feed whose parent is
/// gone as raw bytes and exits 0, fails a missing feed with exit 1, and <c>--help</c> does not list it.
/// </summary>
[Collection("SequentialCli")]
public sealed class TmuxPaneCliTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-tmux-pane-cli-").FullName;
    private readonly string? _originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");

    public TmuxPaneCliTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "project"));
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", Path.Combine(_root, "project"));
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _originalProjectRoot);
        Directory.Delete(_root, true);
    }

    // No process has this id, so the viewer prints the whole feed and ends.
    private static readonly string GonePid = int.MaxValue.ToString(System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public async Task TmuxPane_ParentGone_PrintsTheFeedsBytes_AndExits0()
    {
        string feed = Path.Combine(_root, "parent.1.pane");
        byte[] bytes = Encoding.UTF8.GetBytes("Agent parent.1: started: \u001b[2mdim\u001b[0m ✓\n");
        File.WriteAllBytes(feed, bytes);

        var result = await ProgramHarness.RunAsync(["tmux-pane", feed, GonePid]);

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Equal(bytes, result.RawStdout);
        Assert.Equal(string.Empty, result.Stderr);
    }

    [Fact]
    public async Task TmuxPane_NoFeed_Exits1WithOneErrorLine()
    {
        string feed = Path.Combine(_root, "missing.pane");

        var result = await ProgramHarness.RunAsync(["tmux-pane", feed, GonePid]);

        Assert.Equal(1, result.ExitCode);
        Assert.StartsWith($"error: cannot read {feed}: ", result.Stderr);
        Assert.Empty(result.RawStdout);
    }

    [Fact]
    public async Task Help_DoesNotListTheHiddenCommand()
    {
        var result = await ProgramHarness.RunAsync(["--help"]);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("login", result.Stdout);
        Assert.DoesNotContain("tmux", result.Stdout);
    }
}
