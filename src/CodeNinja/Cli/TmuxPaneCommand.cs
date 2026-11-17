using System.CommandLine;
using System.Diagnostics;
using System.Text;

namespace CodeNinja.Cli;

/// <summary>
///     The hidden <c>codeninja tmux-pane &lt;feed&gt; &lt;pid&gt;</c> command, the viewer a sub-agent's tmux pane runs
///     (<see cref="TmuxPanes" />): it prints the feed file, the sub-agent's output that CodeNinja appends to it, to stdout
///     as the file grows. Once process <c>&lt;pid&gt;</c> (the CodeNinja that opened the pane) is no longer running, it prints
///     the rest of the feed and exits 0, so a viewer never outlives a CodeNinja that crashed. A feed it cannot read prints
///     <c>error: cannot read &lt;path&gt;: &lt;reason&gt;</c> to stderr and exits 1. It loads no settings, reads no
///     input and starts no session; on Windows it sets the console's output to UTF-8.
/// </summary>
internal static class TmuxPaneCommand
{
    /// <summary>The command's name.</summary>
    public const string Name = "tmux-pane";

    /// <summary>How often the viewer looks for new output once it has printed everything.</summary>
    public static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);

    private const int _BufferSize = 16_384;

    /// <summary>Builds the hidden command over the process's standard streams.</summary>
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
            if (OperatingSystem.IsWindows())
            {
                Console.OutputEncoding = new UTF8Encoding(false);
            }

            var parent = parseResult.GetValue(pid);
            await using var output = streams.OpenStandardOutput();

            return await RunAsync(parseResult.GetValue(feed)!, () => IsRunning(parent), output, streams.Error, PollInterval, cancellationToken);
        });

        return command;
    }

    /// <summary>
    ///     The viewer: copies the bytes of <paramref name="feedPath" /> to <paramref name="output" /> as they are appended,
    ///     looking again every <paramref name="pollInterval" />, until <paramref name="parentAlive" /> says the parent is gone;
    ///     then it copies what is left and returns 0. A feed that cannot be opened or read writes
    ///     <c>error: cannot read &lt;path&gt;: &lt;reason&gt;</c> to <paramref name="error" /> and returns 1.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken" /> was canceled.</exception>
    public static async Task<int> RunAsync(
        string feedPath,
        Func<bool> parentAlive,
        Stream output,
        TextWriter error,
        TimeSpan pollInterval,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(feedPath);
        ArgumentNullException.ThrowIfNull(parentAlive);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);

        try
        {
            await using var feed = new FileStream(feedPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, _BufferSize, useAsync: false);
            var buffer = new byte[_BufferSize];
            while (true)
            {
                // Asked before the copy: once the parent is gone, everything it wrote is in the file, so this copy ends it.
                var alive = parentAlive();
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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            await error.WriteLineAsync(DisplayText.Safe($"error: cannot read {feedPath}: {ex.Message}"), cancellationToken);

            return 1;
        }
    }

    /// <summary>Whether a process with id <paramref name="pid" /> is running.</summary>
    internal static bool IsRunning(int pid)
    {
        // TryGetProcessById throws for a pid of zero or less, which the guard keeps out.
        if (pid <= 0 || !Process.TryGetProcessById(pid, out var process))
        {
            return false;
        }

        process.Dispose();

        return true;
    }
}
