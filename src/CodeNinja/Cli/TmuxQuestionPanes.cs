namespace CodeNinja.Cli;

internal sealed record TmuxQuestionRequest(string FeedPath, string InboxPath, string Title);

internal sealed record TmuxQuestionOpening(TmuxQuestionPane? Pane, IReadOnlyList<TmuxFailure> Failures);

internal abstract partial class ViewerPanes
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
            var viewer = PrepareViewer(new Viewer(request.FeedPath, request.InboxPath, request.Title));
            if (!await CloseAsync(_panes.OfType<TmuxPane>().Where(p => p.Finished).ToList(), failures, cancellationToken) ||
                await OpenViewerAsync(viewer, failures, cancellationToken) is not { } opened)
            {
                return new TmuxQuestionOpening(null, failures);
            }

            var pane = new TmuxQuestionPane(opened.Split.Id, viewer.FeedPath, viewer.InboxPath!, opened.Feed);
            _panes.Add(pane);

            return new TmuxQuestionOpening(pane, failures);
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
            if (!await StopAsync(pane.Id, failures, cancellationToken))
            {
                return failures;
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
