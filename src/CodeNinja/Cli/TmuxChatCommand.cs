using System.CommandLine;
using System.Text;

namespace CodeNinja.Cli;

/// <summary>
///     The hidden <c>codeninja tmux-chat &lt;feed&gt; &lt;inbox&gt; &lt;pid&gt;</c> command, the viewer the session chat's
///     tmux pane runs (<see cref="TmuxPanes.OpenChatAsync" />) and each question pane too
///     (<see cref="TmuxPanes.OpenQuestionAsync" />): it prints the feed file (the chat, or the question, which CodeNinja
///     appends to it) to stdout as it grows, as <see cref="TmuxPaneCommand" /> does, and appends each line read from stdin
///     (the human typing in the pane) to the inbox file, which CodeNinja reads: the chat pane's lines it posts as
///     <c>operator</c>, a question pane's it takes as the answer or as a follow-up for main. Once process
///     <c>&lt;pid&gt;</c> is gone it prints the rest of the feed and exits 0. A feed it cannot read prints
///     <c>error: cannot read &lt;path&gt;: &lt;reason&gt;</c> to stderr and exits 1; an inbox it cannot write prints
///     <c>error: cannot write &lt;path&gt;: &lt;reason&gt;</c> and drops that line. It loads no settings and starts no session.
/// </summary>
internal static class TmuxChatCommand
{
    /// <summary>The command's name.</summary>
    public const string Name = "tmux-chat";

    /// <summary>Builds the hidden command over the process's standard streams.</summary>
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

    /// <summary>
    ///     The viewer: copies <paramref name="feedPath" /> to <paramref name="output" /> as it grows until
    ///     <paramref name="parentAlive" /> says the parent is gone (<see cref="TmuxPaneCommand.RunAsync" />), while each line of
    ///     <paramref name="input" /> is appended to <paramref name="inboxPath" />. Returns the feed copy's exit code; the end
    ///     of the input ends only the forwarding.
    /// </summary>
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
            return await TmuxPaneCommand.RunAsync(feedPath, parentAlive, output, error, pollInterval, cancellationToken);
        }
        finally
        {
            // A console read may never end; it is left behind, and the process ends without it.
            await stop.CancelAsync();
            _ = forward.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
        }
    }

    /// <summary>Appends each line of <paramref name="input" /> to <paramref name="inboxPath" /> until the input ends.</summary>
    private static async Task ForwardAsync(TextReader input, string inboxPath, TextWriter error, CancellationToken cancellationToken)
    {
        while (await input.ReadLineAsync(cancellationToken) is { } line)
        {
            try
            {
                await using var inbox = new FileStream(inboxPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                await inbox.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), cancellationToken);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                await error.WriteLineAsync(DisplayText.Safe($"error: cannot write {inboxPath}: {ex.Message}"), cancellationToken);
            }
        }
    }
}
