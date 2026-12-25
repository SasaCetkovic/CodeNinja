using System.CommandLine;
using System.Text;

namespace CodeNinja.Cli;

internal static class TmuxStatusCommand
{
    public const string Name = "tmux-status";

    private const int _DefaultWidth = 80;
    private const int _DefaultHeight = 2;

    private const string _HideCursor = "\u001b[?25l";
    private const string _Home = "\u001b[H";
    private const string _ClearLine = "\u001b[2K";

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
            // Checking after the read could miss the parent's final frame.
            var alive = parentAlive();
            try
            {
                var read = await ReadAsync(path, cancellationToken);
                // The writer may still be updating the file until the final newline appears.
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

    internal static string Frame(string text, int width, int height)
    {
        // The file ends with a newline, but drawing one after the last row would scroll the pane.
        var lines = text.Split('\n')[..^1];
        var rows = Enumerable.Range(0, height).Select(i => _ClearLine + (i < lines.Length ? ToolActivityRenderer.Fit(lines[i], width) : string.Empty));

        return _Home + string.Join("\r\n", rows);
    }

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

    private static async Task<string> ReadAsync(string path, CancellationToken cancellationToken)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(file, new UTF8Encoding(false));

        return await reader.ReadToEndAsync(cancellationToken);
    }
}
