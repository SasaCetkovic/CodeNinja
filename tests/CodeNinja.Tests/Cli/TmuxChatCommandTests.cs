using System.Text;
using CodeNinja.Cli;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// The hidden <c>tmux-chat</c> viewer of the session chat's pane: it prints the feed as it grows, appends each line typed
/// in the pane to the inbox, ends once the parent is gone, and reports an inbox it cannot write.
/// </summary>
public sealed class TmuxChatCommandTests : IDisposable
{
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(10);
    private readonly string _root = Directory.CreateTempSubdirectory("cn-tmux-chat-").FullName;

    public void Dispose() => Directory.Delete(_root, true);

    private string FeedPath => Path.Combine(_root, "s.chat.pane");
    private string InboxPath => Path.Combine(_root, "s.chat.inbox");

    private static async Task Until(Func<bool> condition)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition()) await Task.Delay(10, deadline.Token);
    }

    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    [Fact]
    public async Task Viewer_CopiesTheFeed_AndAppendsEachTypedLineToTheInbox_UntilTheParentIsGone()
    {
        await using var writer = new FileStream(FeedPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read | FileShare.Delete);
        File.WriteAllText(InboxPath, "");
        var output = new MemoryStream();
        using var error = new StringWriter();
        bool alive = true;

        var viewer = TmuxChatCommand.RunAsync(FeedPath, InboxPath, () => Volatile.Read(ref alive), Stream.Synchronized(output),
            new StringReader("hello\n@main look ✓\n"), error, Poll, CancellationToken.None);

        await writer.WriteAsync("#1 10:42:03 operator: hello\n"u8.ToArray());
        await writer.FlushAsync();
        await Until(() => ReadShared(InboxPath) == "hello\n@main look ✓\n");
        Assert.False(viewer.IsCompleted);

        Volatile.Write(ref alive, false);
        Assert.Equal(0, await viewer.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal("#1 10:42:03 operator: hello\n", Encoding.UTF8.GetString(output.ToArray()));
        Assert.Equal(string.Empty, error.ToString());
    }

    [Fact]
    public async Task Viewer_KeepsShowingTheFeed_WhileTheInputBlocksAsTheConsoleDoes()
    {
        await using var writer = new FileStream(FeedPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read | FileShare.Delete);
        File.WriteAllText(InboxPath, "");
        var output = new MemoryStream();
        using var error = new StringWriter();
        using var input = new BlockingInput();
        bool alive = true;

        var viewer = TmuxChatCommand.RunAsync(FeedPath, InboxPath, () => Volatile.Read(ref alive), Stream.Synchronized(output),
            input, error, Poll, CancellationToken.None);

        await writer.WriteAsync("#1 10:42:03 agent-1: shown while nothing is typed\n"u8.ToArray());
        await writer.FlushAsync();
        await Until(() => Encoding.UTF8.GetString(output.ToArray()).Contains("shown while nothing is typed", StringComparison.Ordinal));
        input.Give("typed later");
        await Until(() => ReadShared(InboxPath) == "typed later\n");

        Volatile.Write(ref alive, false);
        Assert.Equal(0, await viewer.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    /// <summary>A reader whose reads block the calling thread, as the console's do, until a line is given.</summary>
    private sealed class BlockingInput : TextReader
    {
        private readonly System.Collections.Concurrent.BlockingCollection<string> _lines = new();

        public void Give(string line) => _lines.Add(line);

        public override string? ReadLine() => _lines.TryTake(out var line, TimeSpan.FromSeconds(30)) ? line : null;

        public override ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken) => ValueTask.FromResult(ReadLine());

        protected override void Dispose(bool disposing)
        {
            if (disposing) _lines.Dispose();
            base.Dispose(disposing);
        }
    }

    [Fact]
    public async Task Viewer_AnInboxThatCannotBeWritten_PrintsOneErrorLinePerLine_AndKeepsShowingTheFeed()
    {
        File.WriteAllText(FeedPath, "feed\n");
        Directory.CreateDirectory(InboxPath);
        var output = new MemoryStream();
        using var error = new StringWriter();
        bool alive = true;

        var viewer = TmuxChatCommand.RunAsync(FeedPath, InboxPath, () => Volatile.Read(ref alive), Stream.Synchronized(output),
            new StringReader("lost\n"), error, Poll, CancellationToken.None);

        await Until(() => error.ToString().Length > 0);
        Volatile.Write(ref alive, false);
        Assert.Equal(0, await viewer.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.StartsWith($"error: cannot write {InboxPath}: ", error.ToString());
        Assert.Equal("feed\n", Encoding.UTF8.GetString(output.ToArray()));
    }
}

/// <summary>The hidden <c>tmux-chat</c> command through <see cref="ProgramHarness"/>.</summary>
[Collection("SequentialCli")]
public sealed class TmuxChatCommandLineTests : IDisposable
{
    // No process has this id, so the viewer prints the whole feed and ends.
    private static readonly string GonePid = int.MaxValue.ToString(System.Globalization.CultureInfo.InvariantCulture);
    private readonly string _root = Directory.CreateTempSubdirectory("cn-tmux-chat-cli-").FullName;

    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public async Task TmuxChat_ParentGone_PrintsTheFeed_AndExits0()
    {
        string feed = Path.Combine(_root, "s.chat.pane");
        string inbox = Path.Combine(_root, "s.chat.inbox");
        byte[] bytes = Encoding.UTF8.GetBytes("#1 10:42:03 agent-1 → @main: hi ✓\n");
        File.WriteAllBytes(feed, bytes);
        File.WriteAllText(inbox, "");

        var result = await ProgramHarness.RunAsync(["tmux-chat", feed, inbox, GonePid]);

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Equal(bytes, result.RawStdout);
        Assert.Equal(string.Empty, result.Stderr);
    }
}
