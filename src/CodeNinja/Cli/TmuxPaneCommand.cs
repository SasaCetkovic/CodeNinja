using System.CommandLine;
using System.Diagnostics;
using System.Text;

namespace CodeNinja.Cli;

internal static class TmuxPaneCommand
{
    public const string Name = "tmux-pane";

    public static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);

    private const int _BufferSize = 16_384;

    public static Command Create(IStandardStreams streams)
    {
        ArgumentNullException.ThrowIfNull(streams);

        var feed = new Argument<string>("feed") { Description = "The feed file to print as it grows" };
        var pid = new Argument<int>("pid") { Description = "The CodeNinja process whose end ends the viewer" };
        var command = new Command(Name, "Show a sub-agent's live output in its tmux pane") { Hidden = true };
        command.Add(feed);
        command.Add(pid);
        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var parent = parseResult.GetValue(pid);
            await using var output = OpenViewerOutput(streams);

            return await RunAsync(parseResult.GetValue(feed)!, () => IsRunning(parent), output, streams.Error, PollInterval, cancellationToken, HerdrPanes.IsViewer);
        });

        return command;
    }

    internal static Stream OpenViewerOutput(IStandardStreams streams)
    {
        if (OperatingSystem.IsWindows())
        {
            Console.OutputEncoding = new UTF8Encoding(false);
        }

        // Herdr types the launcher into a fresh shell. Erase its echo and scrollback
        // before reading input or printing the feed, even when chat starts empty.
        if (HerdrPanes.IsViewer && !streams.IsOutputRedirected)
        {
            streams.Out.Write("\u001b[H\u001b[2J\u001b[3J");
            streams.Out.Flush();
        }

        return streams.OpenStandardOutput();
    }

    // Watch the parent so the viewer can exit even if CodeNinja crashes.
    public static async Task<int> RunAsync(
        string feedPath,
        Func<bool> parentAlive,
        Stream output,
        TextWriter error,
        TimeSpan pollInterval,
        CancellationToken cancellationToken,
        bool watchFeed = false)
    {
        ArgumentNullException.ThrowIfNull(feedPath);
        ArgumentNullException.ThrowIfNull(parentAlive);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);

        try
        {
            await using var feed = new FileStream(feedPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, _BufferSize, useAsync: false);
            // Native Herdr panes exec this viewer. Closing them by deleting the feed avoids
            // targeting a stale pane id. An unlinked file is still readable through its open handle.
            var buffer = new byte[_BufferSize];
            while (true)
            {
                // Checking after the copy could miss a final write between EOF and the parent's exit.
                var alive = parentAlive() && (!watchFeed || File.Exists(feedPath));
                int read;
                while ((read = await feed.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    await output.FlushAsync(cancellationToken);
                }

                if (!alive)
                {
                    return 0;
                }

                await Task.Delay(pollInterval, cancellationToken);
            }
        }
        catch (Exception ex) when (watchFeed && ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // The parent closed the pane before the queued viewer got as far as opening its feed.
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            await error.WriteLineAsync(DisplayText.Safe($"error: cannot read {feedPath}: {ex.Message}"), cancellationToken);

            return 1;
        }
    }

    internal static bool IsRunning(int pid)
    {
        // TryGetProcessById throws for a pid of zero or less.
        if (pid <= 0 || !Process.TryGetProcessById(pid, out var process))
        {
            return false;
        }

        process.Dispose();

        return true;
    }
}
