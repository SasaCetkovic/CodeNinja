namespace CodeNinja.Cli;

internal sealed partial class TmuxPanes : IInteractivePanes
{
    // The interactive runner lives in the pane itself, so feed cleanup must not close it.
    public async Task<TmuxInteractiveOpening> OpenInteractiveAsync(TmuxInteractiveRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var failures = new List<TmuxFailure>();
        try
        {
            await _lock.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return new TmuxInteractiveOpening(null, failures);
        }

        try
        {
            if (!await CloseAsync(_panes.OfType<TmuxPane>().Where(p => p.Finished).ToList(), failures, cancellationToken) ||
                await PlaceAsync(failures, cancellationToken) is not { } placement)
            {
                return new TmuxInteractiveOpening(null, failures);
            }

            List<string> split = ["split-window", "-d", .. placement.Flags];
            if (placement.Target is { } target)
            {
                split.AddRange(["-t", target]);
            }

            split.AddRange(["-c", request.WorkingDirectory, "-P", "-F", "#{pane_id} #{pane_width}", "--", .. request.Command]);
            var result = await RunAsync(split, cancellationToken);
            if (result is not { Succeeded: true } || !TryParsePane(result.Output, out var id, out _))
            {
                if (result is not null)
                {
                    failures.Add(new TmuxFailure("split-window", result.Succeeded ? "no pane id in its output" : result.Error ?? "failed"));
                }

                return new TmuxInteractiveOpening(null, failures);
            }

            var pane = new TmuxInteractivePane(id);
            _panes.Add(pane);

            // Keep the runner from overwriting the pane title with its session name.
            var keep = await RunAsync(["set-option", "-p", "-t", id, "allow-set-title", "off"], cancellationToken);
            if (keep is { Succeeded: false })
            {
                failures.Add(new TmuxFailure("set-option", keep.Error ?? "failed"));
            }

            var title = await RunAsync(["select-pane", "-t", id, "-T", request.Title.Replace("#", "##", StringComparison.Ordinal)], cancellationToken);
            if (title is { Succeeded: false })
            {
                failures.Add(new TmuxFailure("select-pane", title.Error ?? "failed"));
            }

            return new TmuxInteractiveOpening(pane, failures);
        }
        finally
        {
            _lock.Release();
        }
    }

    // A bracketed paste keeps embedded newlines from submitting a partial prompt.
    public async Task<TmuxFailure?> PasteAsync(TmuxInteractivePane pane, string buffer, string text, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pane);
        ArgumentNullException.ThrowIfNull(text);

        return await SendAsync("load-buffer", ["load-buffer", "-b", buffer, "-"], text, cancellationToken)
               ?? await SendAsync("paste-buffer", ["paste-buffer", "-p", "-d", "-b", buffer, "-t", pane.Id], null, cancellationToken)
               ?? await SendAsync("send-keys", ["send-keys", "-t", pane.Id, "Enter"], null, cancellationToken);
    }

    public Task<TmuxFailure?> SendKeysAsync(TmuxInteractivePane pane, IReadOnlyList<string> keys, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pane);
        ArgumentNullException.ThrowIfNull(keys);

        return SendAsync("send-keys", ["send-keys", "-t", pane.Id, .. keys], null, cancellationToken);
    }

    public async Task<TmuxFailure?> TypeAsync(TmuxInteractivePane pane, string text, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pane);
        ArgumentNullException.ThrowIfNull(text);

        return await SendAsync("send-keys", ["send-keys", "-t", pane.Id, "-l", text], null, cancellationToken)
               ?? await SendAsync("send-keys", ["send-keys", "-t", pane.Id, "Enter"], null, cancellationToken);
    }

    public async Task<string?> CaptureAsync(TmuxInteractivePane pane, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pane);

        return await RunAsync(["capture-pane", "-p", "-t", pane.Id], cancellationToken) is { Succeeded: true } result ? result.Output : null;
    }

    // tmux may close the pane with its process, leaving no pane to report pane_dead.
    public async Task<TmuxPaneState?> PaneStateAsync(TmuxInteractivePane pane, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pane);
        var result = await RunAsync(["display-message", "-p", "-t", pane.Id, "#{pane_dead}"], cancellationToken);

        return result switch
        {
            null => null,
            { Succeeded: false } => TmuxPaneState.Gone,
            // Some tmux versions exit successfully with an empty line for a missing pane.
            _ => FirstLine(result.Output) switch
            {
                "0" => TmuxPaneState.Alive,
                "1" => TmuxPaneState.Dead,
                _ => TmuxPaneState.Gone
            }
        };
    }

    public async Task<IReadOnlyList<TmuxFailure>> CloseInteractiveAsync(TmuxInteractivePane pane, bool kill, CancellationToken cancellationToken)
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
            if (kill)
            {
                var result = await RunAsync(["kill-pane", "-t", pane.Id], cancellationToken);
                if (result is null)
                {
                    return failures;
                }

                if (!result.Succeeded)
                {
                    failures.Add(new TmuxFailure("kill-pane", result.Error ?? "failed"));
                }
            }

            _panes.Remove(pane);

            return failures;
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<TmuxFailure?> SendAsync(string command, IReadOnlyList<string> arguments, string? input, CancellationToken cancellationToken)
    {
        TmuxResult result;
        try
        {
            result = input is null ? await _runner.RunAsync(arguments, cancellationToken) : await _runner.RunAsync(arguments, input, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new TmuxFailure(command, "canceled");
        }

        return result.Succeeded ? null : new TmuxFailure(command, result.Error ?? "failed");
    }
}
