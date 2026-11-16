namespace CodeNinja.Cli;

/// <summary>
///     What <see cref="TmuxPanes.OpenQuestionAsync" /> opens a question pane with: its feed file, which the REPL writes the
///     question to, its inbox file, which the pane appends the lines typed in it to (both in the session folder), and its
///     title.
/// </summary>
internal sealed record TmuxQuestionRequest(string FeedPath, string InboxPath, string Title);

/// <summary>The question pane <see cref="TmuxPanes.OpenQuestionAsync" /> opened, null when none, and the tmux commands that failed.</summary>
internal sealed record TmuxQuestionOpening(TmuxQuestionPane? Pane, IReadOnlyList<TmuxFailure> Failures);

/// <summary>
///     The question panes: a sub-agent's question for the user gets a pane in the sub-agent column, placed as a feed pane
///     is, that runs the chat pane's viewer (<c>codeninja tmux-chat &lt;feed&gt; &lt;inbox&gt; &lt;pid&gt;</c>) over a feed
///     with the question (and main's replies to follow-ups) and an inbox the user's lines, an answer or a follow-up for
///     main, are appended to. It is split with <c>-d</c>, so it never takes
///     focus, and titled with <c>select-pane -T</c>; like a claude child's pane it is a split target for later panes, and
///     neither the finished-pane sweep nor <see cref="CloseAllAsync" /> closes it: its question does, once settled
///     (<see cref="CloseQuestionAsync" />).
/// </summary>
internal sealed partial class TmuxPanes
{
    /// <summary>
    ///     Opens a question pane: closes every finished feed pane, places the pane as the layout places a feed pane, creates
    ///     the feed and inbox files (emptying ones a killed run left), splits (<c>-d</c>) and titles it (each <c>#</c>
    ///     doubled). A split that fails (or a file that cannot be created) opens no pane and leaves no file; a failed title
    ///     keeps the pane. Never throws: a cancellation opens no pane.
    /// </summary>
    public async Task<TmuxQuestionOpening> OpenQuestionAsync(TmuxQuestionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var failures = new List<TmuxFailure>();
        try
        {
            await _lock.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return new TmuxQuestionOpening(null, failures);
        }

        try
        {
            if (!await CloseAsync(_panes.OfType<TmuxPane>().Where(p => p.Finished).ToList(), failures, cancellationToken) ||
                await PlaceAsync(failures, cancellationToken) is not { } placement)
            {
                return new TmuxQuestionOpening(null, failures);
            }

            return new TmuxQuestionOpening(await SplitQuestionAsync(request, placement, failures, cancellationToken), failures);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    ///     Closes <paramref name="pane" />: its feed is closed, <c>kill-pane</c> runs, and the feed and inbox files are
    ///     deleted, whether or not the kill succeeded. Returns the commands that failed. Never throws: a cancellation leaves
    ///     the pane open.
    /// </summary>
    public async Task<IReadOnlyList<TmuxFailure>> CloseQuestionAsync(TmuxQuestionPane pane, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pane);
        var failures = new List<TmuxFailure>();
        try
        {
            await _lock.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return failures;
        }

        try
        {
            pane.CloseFeed();
            var kill = await RunAsync(["kill-pane", "-t", pane.Id], cancellationToken);
            if (kill is null)
            {
                return failures;
            }

            if (!kill.Succeeded)
            {
                failures.Add(new TmuxFailure("kill-pane", kill.Error ?? "failed"));
            }

            DeleteFeed(pane.FeedPath);
            DeleteFeed(pane.InboxPath);
            _panes.Remove(pane);

            return failures;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Creates the files, splits the question pane at <paramref name="placement" /> and titles it, under the lock; null when the split failed.</summary>
    private async Task<TmuxQuestionPane?> SplitQuestionAsync(TmuxQuestionRequest request, TmuxPlacement placement, List<TmuxFailure> failures,
        CancellationToken cancellationToken)
    {
        FileStream feed;
        try
        {
            // Create, not CreateNew: a killed run can leave this session's files, and the session lock makes them ours.
            feed = new FileStream(request.FeedPath, FileMode.Create, FileAccess.Write, FileShare.Read | FileShare.Delete);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            failures.Add(new TmuxFailure("split-window", $"cannot create {request.FeedPath}: {DisplayText.OneLine(ex.Message)}"));

            return null;
        }

        try
        {
            using (new FileStream(request.InboxPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            {
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            failures.Add(new TmuxFailure("split-window", $"cannot create {request.InboxPath}: {DisplayText.OneLine(ex.Message)}"));
            feed.Dispose();
            DeleteFeed(request.FeedPath);

            return null;
        }

        List<string> split = ["split-window", "-d", .. placement.Flags];
        if (placement.Target is { } target)
        {
            split.AddRange(["-t", target]);
        }

        split.AddRange(["-P", "-F", "#{pane_id} #{pane_width}", "--"]);
        split.AddRange(_viewer);
        split.AddRange([TmuxChatCommand.Name, request.FeedPath, request.InboxPath, _parentPid]);

        var result = await RunAsync(split, cancellationToken);
        if (result is not { Succeeded: true } || !TryParsePane(result.Output, out var id, out var width))
        {
            if (result is not null)
            {
                failures.Add(new TmuxFailure("split-window", result.Succeeded ? "no pane id in its output" : result.Error ?? "failed"));
            }

            feed.Dispose();
            DeleteFeed(request.FeedPath);
            DeleteFeed(request.InboxPath);

            return null;
        }

        var pane = new TmuxQuestionPane(id, request.FeedPath, request.InboxPath, feed);

        // Side by side, the split feed pane keeps what the new one and the border between them leave of its width.
        if (placement is { Flags: ["-h", ..], Listed: { } listed } && _panes.Find(p => p.Id == listed.Id) is TmuxPane narrowed)
        {
            narrowed.View.SetWidth(Math.Max(1, listed.Width - width - 1));
        }

        _panes.Add(pane);

        // tmux expands formats in a title, so each # is doubled to show it as written.
        var title = await RunAsync(["select-pane", "-t", id, "-T", request.Title.Replace("#", "##", StringComparison.Ordinal)], cancellationToken);
        if (title is { Succeeded: false })
        {
            failures.Add(new TmuxFailure("select-pane", title.Error ?? "failed"));
        }

        return pane;
    }
}

/// <summary>
///     A question pane, as CodeNinja writes it: its tmux id, its feed (<see cref="TmuxLineFeed" />) and the inbox file its
///     viewer appends the typed lines to. No sweep closes it; its question does (<see cref="TmuxPanes.CloseQuestionAsync" />).
/// </summary>
internal sealed class TmuxQuestionPane : TmuxAgentPane
{
    private readonly TmuxLineFeed _feed;

    public TmuxQuestionPane(string id, string feedPath, string inboxPath, FileStream feed) : base(id)
    {
        FeedPath = feedPath;
        InboxPath = inboxPath;
        _feed = new TmuxLineFeed(feed);
    }

    /// <summary>The feed file the pane's viewer prints.</summary>
    public string FeedPath { get; }

    /// <summary>The file the pane's viewer appends each typed line to.</summary>
    public string InboxPath { get; }

    /// <summary>Appends <paramref name="line" /> and a line break to the feed; dropped once the feed is closed or when it fails.</summary>
    public void WriteLine(string line)
    {
        _feed.WriteLine(line);
    }

    /// <summary>Closes the feed; anything written after this is dropped.</summary>
    public void CloseFeed()
    {
        _feed.Close();
    }
}
