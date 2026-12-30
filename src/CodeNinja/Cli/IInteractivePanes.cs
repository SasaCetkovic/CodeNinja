namespace CodeNinja.Cli;

// A runner owns a live terminal until it exits or is closed, independently of feed viewers.
internal interface IInteractivePanes
{
    IReadOnlyList<string> OwnCommand { get; }
    Task<TmuxInteractiveOpening> OpenInteractiveAsync(TmuxInteractiveRequest request, CancellationToken cancellationToken);
    Task<TmuxFailure?> PasteAsync(TmuxInteractivePane pane, string buffer, string text, CancellationToken cancellationToken);
    Task<TmuxFailure?> SendKeysAsync(TmuxInteractivePane pane, IReadOnlyList<string> keys, CancellationToken cancellationToken);
    Task<TmuxFailure?> TypeAsync(TmuxInteractivePane pane, string text, CancellationToken cancellationToken);
    Task<string?> CaptureAsync(TmuxInteractivePane pane, CancellationToken cancellationToken);
    Task<TmuxPaneState?> PaneStateAsync(TmuxInteractivePane pane, CancellationToken cancellationToken);
    Task<IReadOnlyList<TmuxFailure>> CloseInteractiveAsync(TmuxInteractivePane pane, bool kill, CancellationToken cancellationToken);
}
