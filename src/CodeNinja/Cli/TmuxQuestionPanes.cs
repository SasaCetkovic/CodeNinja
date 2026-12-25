namespace CodeNinja.Cli;

internal sealed record TmuxQuestionRequest(string FeedPath, string InboxPath, string Title);

internal sealed record TmuxQuestionOpening(TmuxQuestionPane? Pane, IReadOnlyList<TmuxFailure> Failures);

internal sealed partial class TmuxPanes
{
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

        // A question can arrive while the user is typing. Don't steal focus.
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

        // The border between panes takes one column.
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

// Feed cleanup must leave the pane open until the question is settled.
internal sealed class TmuxQuestionPane : TmuxAgentPane
{
    private readonly TmuxLineFeed _feed;

    public TmuxQuestionPane(string id, string feedPath, string inboxPath, FileStream feed) : base(id)
    {
        FeedPath = feedPath;
        InboxPath = inboxPath;
        _feed = new TmuxLineFeed(feed);
    }

    public string FeedPath { get; }

    public string InboxPath { get; }

    public void WriteLine(string line)
    {
        _feed.WriteLine(line);
    }

    public void CloseFeed()
    {
        _feed.Close();
    }
}
