using System.CommandLine;
using System.Text;

namespace CodeNinja.Cli;

/// <summary>
///     The hidden <c>codeninja tmux-status &lt;file&gt; &lt;pid&gt;</c> command, the viewer the status pane runs
///     (<see cref="TmuxPanes.OpenStatusAsync" />): it draws the status file's lines in place, at the top of the pane, each
///     time the file or the pane's size changes, and never scrolls. Once process <c>&lt;pid&gt;</c> (the CodeNinja that opened
///     the pane) is no longer running, it draws the file once more and exits 0. A file it cannot read at start prints
///     <c>error: cannot read &lt;path&gt;: &lt;reason&gt;</c> to stderr and exits 1; a later failed read keeps the last frame.
///     It loads no settings, reads no input and starts no session; on Windows it sets the console's output to UTF-8.
/// </summary>
internal static class TmuxStatusCommand
{
    /// <summary>The command's name.</summary>
    public const string Name = "tmux-status";

    // The size assumed when the console does not know its own.
    private const int _DefaultWidth = 80;
    private const int _DefaultHeight = 2;

    private const string _HideCursor = "\u001b[?25l";
    private const string _Home = "\u001b[H";
    private const string _ClearLine = "\u001b[2K";

    /// <summary>Builds the hidden command over the process's standard streams.</summary>
    public static Command Create(IStandardStreams streams)
    {
        ArgumentNullException.ThrowIfNull(streams);

        var file = new Argument<string>("file") { Description = "The status file to draw" };
        var pid = new Argument<int>("pid") { Description = "The CodeNinja process whose end ends the viewer" };
        var command = new Command(Name, "Show the session's status lines in their tmux pane") { Hidden = true };
        command.Add(file);
        command.Add(pid);
        command.SetAction(async (parseResult, cancellationToken) =>
        {
            if (OperatingSystem.IsWindows())
            {
                Console.OutputEncoding = new UTF8Encoding(false);
            }

            var parent = parseResult.GetValue(pid);
            await using var output = streams.OpenStandardOutput();

            return await RunAsync(
                parseResult.GetValue(file)!,
                () => TmuxPaneCommand.IsRunning(parent),
                output,
                streams.Error,
                ConsoleSize,
                TmuxPaneCommand.PollInterval,
                cancellationToken);
        });

        return command;
    }

    /// <summary>
    ///     The viewer: reads <paramref name="path" /> whole every <paramref name="pollInterval" /> and keeps its text only when
    ///     it ends in <c>\n</c> (a whole frame). When the text or <paramref name="size" /> changed, it draws a frame: the first
    ///     one hides the cursor, then each is <c>ESC[H</c> and exactly the pane's height in rows joined by <c>\r\n</c>, each
    ///     <c>ESC[2K</c> and the line cut to the pane's width, or nothing. Once <paramref name="parentAlive" /> says the
    ///     parent is gone, it draws what changed and returns 0. A file that cannot be read at start writes
    ///     <c>error: cannot read &lt;path&gt;: &lt;reason&gt;</c> to <paramref name="error" /> and returns 1.
    /// </summary>
    /// <param name="size">The pane's width and height; a value that is not positive counts as 80 by 2.</param>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken" /> was canceled.</exception>
    public static async Task<int> RunAsync(
        string path,
        Func<bool> parentAlive,
        Stream output,
        TextWriter error,
        Func<(int Width, int Height)> size,
        TimeSpan pollInterval,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(parentAlive);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        ArgumentNullException.ThrowIfNull(size);

        var text = string.Empty;
        string? shownText = null;
        (int Width, int Height) shownSize = default;
        var first = true;
        while (true)
        {
            // Asked before the read: once the parent is gone, its last frame is in the file, so this read ends it.
            var alive = parentAlive();
            try
            {
                var read = await ReadAsync(path, cancellationToken);
                if (read.EndsWith('\n'))
                {
                    text = read;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                if (first)
                {
                    await error.WriteLineAsync(DisplayText.Safe($"error: cannot read {path}: {ex.Message}"), cancellationToken);

                    return 1;
                }

                // A later failed read keeps the last frame.
            }

            var now = Normalize(size());
            if (first || text != shownText || now != shownSize)
            {
                var frame = Frame(text, now.Width, now.Height);
                var bytes = Encoding.UTF8.GetBytes(first ? _HideCursor + frame : frame);
                await output.WriteAsync(bytes, cancellationToken);
                await output.FlushAsync(cancellationToken);
                shownText = text;
                shownSize = now;
                first = false;
            }

            if (!alive)
            {
                return 0;
            }

            await Task.Delay(pollInterval, cancellationToken);
        }
    }

    /// <summary>
    ///     One frame: <c>ESC[H</c>, then <paramref name="height" /> rows joined by <c>\r\n</c> with no line break after the
    ///     last, so the pane never scrolls; row n is <c>ESC[2K</c> and line n of <paramref name="text" />, made safe and cut to
    ///     <paramref name="width" /> columns, or nothing past the last line.
    /// </summary>
    internal static string Frame(string text, int width, int height)
    {
        // The text ends in \n, so the last element is empty and is no line.
        var lines = text.Split('\n')[..^1];
        var rows = Enumerable.Range(0, height).Select(i => _ClearLine + (i < lines.Length ? ToolActivityRenderer.Fit(lines[i], width) : string.Empty));

        return _Home + string.Join("\r\n", rows);
    }

    /// <summary>The console's size, or 80 by 2 when it has none.</summary>
    private static (int Width, int Height) ConsoleSize()
    {
        try
        {
            return (Console.WindowWidth, Console.WindowHeight);
        }
        catch (Exception ex) when (ex is IOException or PlatformNotSupportedException or InvalidOperationException)
        {
            return (_DefaultWidth, _DefaultHeight);
        }
    }

    private static (int Width, int Height) Normalize((int Width, int Height) size)
    {
        return size.Width > 0 && size.Height > 0 ? size : (_DefaultWidth, _DefaultHeight);
    }

    /// <summary>The file's whole text, read without blocking its writer.</summary>
    private static async Task<string> ReadAsync(string path, CancellationToken cancellationToken)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(file, new UTF8Encoding(false));

        return await reader.ReadToEndAsync(cancellationToken);
    }
}
