using System.CommandLine;
using System.Text;

namespace CodeNinja.Cli;

internal static class TmuxChatCommand
{
    public const string Name = "tmux-chat";

    public static Command Create(IStandardStreams streams)
    {
        ArgumentNullException.ThrowIfNull(streams);

        var feed = new Argument<string>("feed") { Description = "The feed file to print as it grows: the chat, or a question" };
        var inbox = new Argument<string>("inbox") { Description = "The file each typed line is appended to" };
        var pid = new Argument<int>("pid") { Description = "The CodeNinja process whose end ends the viewer" };
        var command = new Command(Name, "Show the session chat or a sub-agent question in its tmux pane and send the lines typed there") { Hidden = true };
        command.Add(feed);
        command.Add(inbox);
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
                parseResult.GetValue(feed)!,
                parseResult.GetValue(inbox)!,
                () => TmuxPaneCommand.IsRunning(parent),
                output,
                streams.In,
                streams.Error,
                TmuxPaneCommand.PollInterval,
                cancellationToken);
        });

        return command;
    }

    public static async Task<int> RunAsync(
        string feedPath,
        string inboxPath,
        Func<bool> parentAlive,
        Stream output,
        TextReader input,
        TextWriter error,
        TimeSpan pollInterval,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(inboxPath);
        ArgumentNullException.ThrowIfNull(input);

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        // On a thread of its own: the console's reader blocks in ReadLineAsync, which would hold up the feed.
        var forward = Task.Run(() => ForwardAsync(input, inboxPath, error, stop.Token), stop.Token);
        try
        {
            return await TmuxPaneCommand.RunAsync(feedPath, parentAlive, output, error, pollInterval, cancellationToken, HerdrPanes.IsViewer);
        }
        finally
        {
            // A console read may never end; it is left behind, and the process ends without it.
            await stop.CancelAsync();
            _ = forward.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
        }
    }

    internal static async Task ForwardAsync(TextReader input, string inboxPath, TextWriter error, CancellationToken cancellationToken)
    {
        while (await input.ReadLineAsync(cancellationToken) is { } line)
        {
            try
            {
                // One viewer writes this inbox. Never recreate it if a line arrives after cleanup.
                await using var inbox = new FileStream(inboxPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                inbox.Seek(0, SeekOrigin.End);
                await inbox.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), cancellationToken);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                await error.WriteLineAsync(DisplayText.Safe($"error: cannot write {inboxPath}: {ex.Message}"), cancellationToken);
            }
        }
    }
}
