using System.Text;
using CodeNinja.Cli;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// The hidden <c>tmux-status</c> viewer's core: the first frame's bytes, a redraw when the file or the pane's size
/// changes, a pane one row high, lines cut to the width, unterminated text ignored, a parent that is gone, a missing
/// file, a file that goes away later, and the shutdown token.
/// </summary>
public sealed class TmuxStatusCommandTests : IDisposable
{
    private const string Hide = "\u001b[?25l";
    private const string Home = "\u001b[H";
    private const string Clear = "\u001b[2K";

    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(10);
    private readonly string _root = Directory.CreateTempSubdirectory("cn-tmux-status-").FullName;

    public void Dispose() => Directory.Delete(_root, true);

    private string FilePath => Path.Combine(_root, "status-42.pane");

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

    /// <summary>A whole frame write, as the REPL makes it: a temporary file moved over the status file.</summary>
    private void Publish(string text)
    {
        File.WriteAllText(FilePath + ".tmp", text);
        File.Move(FilePath + ".tmp", FilePath, overwrite: true);
    }

    private static int Frames(string output) => output.Split(Home).Length - 1;

    [Fact]
    public async Task ParentGone_DrawsOnce_HidingTheCursor_ExactlyHeightRows_AndExits0()
    {
        Publish("Session 00:00:01  ·  Mode ask\nContext ~812 tokens\n");
        var output = new Collected();
        using var error = new StringWriter();

        Assert.Equal(0, await TmuxStatusCommand.RunAsync(FilePath, () => false, output, error, () => (80, 2), Poll, CancellationToken.None));

        Assert.Equal($"{Hide}{Home}{Clear}Session 00:00:01  ·  Mode ask\r\n{Clear}Context ~812 tokens", output.Text);
        Assert.Equal(string.Empty, error.ToString());
    }

    [Fact]
    public async Task TallerPane_LeavesTheRowsPastTheLinesBlank_WithNoTrailingLineBreak()
    {
        Publish("one\ntwo\n");
        var output = new Collected();

        Assert.Equal(0, await TmuxStatusCommand.RunAsync(FilePath, () => false, output, TextWriter.Null, () => (80, 4), Poll, CancellationToken.None));

        Assert.Equal($"{Hide}{Home}{Clear}one\r\n{Clear}two\r\n{Clear}\r\n{Clear}", output.Text);
    }

    [Fact]
    public async Task OneRowHigh_DrawsOnlyTheFirstLine_CutToTheWidth()
    {
        Publish(new string('a', 150) + "\nsecond\n");
        var output = new Collected();

        Assert.Equal(0, await TmuxStatusCommand.RunAsync(FilePath, () => false, output, TextWriter.Null, () => (120, 1), Poll, CancellationToken.None));

        Assert.Equal($"{Hide}{Home}{Clear}{new string('a', 119)}…", output.Text);
    }

    [Fact]
    public async Task UnknownSize_Is80By2_AndALineIsMadeSafe()
    {
        Publish("bell\u0007 " + new string('b', 100) + "\nsecond\nthird\n");
        var output = new Collected();

        Assert.Equal(0, await TmuxStatusCommand.RunAsync(FilePath, () => false, output, TextWriter.Null, () => (0, 0), Poll, CancellationToken.None));

        Assert.Equal($"{Hide}{Home}{Clear}bell_ {new string('b', 73)}…\r\n{Clear}second", output.Text);
    }

    [Fact]
    public async Task Redraws_InPlace_WhenTheFileChanges_AndWhenThePaneIsResized_AndOnlyThen()
    {
        Publish("first\n");
        var output = new Collected();
        bool alive = true;
        int height = 2;
        var viewer = TmuxStatusCommand.RunAsync(FilePath, () => Volatile.Read(ref alive), output, TextWriter.Null, () => (80, Volatile.Read(ref height)), Poll, CancellationToken.None);

        await Until(() => Frames(output.Text) == 1);
        await Task.Delay(100);
        Assert.Equal(1, Frames(output.Text));

        Publish("second\n");
        await Until(() => Frames(output.Text) == 2);
        Assert.EndsWith($"{Home}{Clear}second\r\n{Clear}", output.Text);

        Volatile.Write(ref height, 1);
        await Until(() => Frames(output.Text) == 3);
        Assert.EndsWith($"{Home}{Clear}second", output.Text);

        Volatile.Write(ref alive, false);
        Assert.Equal(0, await viewer.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(3, Frames(output.Text));
        Assert.Equal(1, output.Text.Split(Hide).Length - 1);
    }

    [Fact]
    public async Task UnterminatedText_IsIgnored_TheLastWholeFrameStays()
    {
        Publish("whole\n");
        var output = new Collected();
        bool alive = true;
        var viewer = TmuxStatusCommand.RunAsync(FilePath, () => Volatile.Read(ref alive), output, TextWriter.Null, () => (80, 1), Poll, CancellationToken.None);
        await Until(() => Frames(output.Text) == 1);

        Publish("torn fra");
        await Task.Delay(100);
        Volatile.Write(ref alive, false);

        Assert.Equal(0, await viewer.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal($"{Hide}{Home}{Clear}whole", output.Text);
    }

    [Fact]
    public async Task EmptyFile_DrawsBlankRows_UntilTheFirstFrameArrives()
    {
        await File.WriteAllTextAsync(FilePath, "");
        var output = new Collected();
        bool alive = true;
        var viewer = TmuxStatusCommand.RunAsync(FilePath, () => Volatile.Read(ref alive), output, TextWriter.Null, () => (80, 2), Poll, CancellationToken.None);
        await Until(() => Frames(output.Text) == 1);
        Assert.Equal($"{Hide}{Home}{Clear}\r\n{Clear}", output.Text);

        Publish("now\nthen\n");
        Volatile.Write(ref alive, false);

        Assert.Equal(0, await viewer.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.EndsWith($"{Home}{Clear}now\r\n{Clear}then", output.Text);
    }

    [Fact]
    public async Task NoFile_WritesOneErrorLineAndExits1()
    {
        var output = new Collected();
        using var error = new StringWriter();

        Assert.Equal(1, await TmuxStatusCommand.RunAsync(FilePath, () => true, output, error, () => (80, 2), Poll, CancellationToken.None));

        string line = Assert.Single(error.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.StartsWith($"error: cannot read {FilePath}: ", line);
        Assert.Equal(string.Empty, output.Text);
    }

    [Fact]
    public async Task FileGoneLater_KeepsTheLastFrame()
    {
        Publish("kept\n");
        var output = new Collected();
        using var error = new StringWriter();
        bool alive = true;
        var viewer = TmuxStatusCommand.RunAsync(FilePath, () => Volatile.Read(ref alive), output, error, () => (80, 1), Poll, CancellationToken.None);
        await Until(() => Frames(output.Text) == 1);

        File.Delete(FilePath);
        await Task.Delay(100);
        Volatile.Write(ref alive, false);

        Assert.Equal(0, await viewer.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal($"{Hide}{Home}{Clear}kept", output.Text);
        Assert.Equal(string.Empty, error.ToString());
    }

    [Fact]
    public async Task HonorsTheShutdownToken()
    {
        Publish("line\n");
        var output = new Collected();
        using var cancel = new CancellationTokenSource();

        var viewer = TmuxStatusCommand.RunAsync(FilePath, () => true, output, TextWriter.Null, () => (80, 1), Poll, cancel.Token);
        await Until(() => Frames(output.Text) == 1);
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => viewer.WaitAsync(TimeSpan.FromSeconds(10)));
    }
}

/// <summary>
/// The hidden <c>codeninja tmux-status</c> command through <see cref="ProgramHarness"/>: it draws a file whose parent is
/// gone once and exits 0, and fails a missing file with exit 1 (<see cref="TmuxPaneCliTests"/> checks that <c>--help</c>
/// lists no tmux command).
/// </summary>
[Collection("SequentialCli")]
public sealed class TmuxStatusCliTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-tmux-status-cli-").FullName;
    private readonly string? _originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");

    public TmuxStatusCliTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "project"));
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", Path.Combine(_root, "project"));
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _originalProjectRoot);
        Directory.Delete(_root, true);
    }

    // No process has this id, so the viewer draws once and ends.
    private static readonly string GonePid = int.MaxValue.ToString(System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public async Task TmuxStatus_ParentGone_DrawsTheLinesOnce_AndExits0()
    {
        string file = Path.Combine(_root, "status-1.pane");
        File.WriteAllText(file, "Session 00:00:01  ·  Idle\nAgents 0\n");

        var result = await ProgramHarness.RunAsync(["tmux-status", file, GonePid]);

        Assert.True(result.ExitCode == 0, result.Stderr);
        // The size is the harness console's, so only the first row is certain.
        Assert.StartsWith("\u001b[?25l\u001b[H\u001b[2KSession 00:00:01", Encoding.UTF8.GetString(result.RawStdout));
        Assert.Equal(string.Empty, result.Stderr);
    }

    [Fact]
    public async Task TmuxStatus_NoFile_Exits1WithOneErrorLine()
    {
        string file = Path.Combine(_root, "missing.pane");

        var result = await ProgramHarness.RunAsync(["tmux-status", file, GonePid]);

        Assert.Equal(1, result.ExitCode);
        Assert.StartsWith($"error: cannot read {file}: ", result.Stderr);
        Assert.Empty(result.RawStdout);
    }
}
