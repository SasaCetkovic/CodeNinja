namespace CodeNinja.Cli;

/// <summary>
///     The panes of interactive claude children (<c>agents.claude.interactive</c>): <c>claude</c> runs in the pane itself,
///     placed like a feed pane, and CodeNinja drives it with <c>load-buffer</c> and <c>paste-buffer</c> (a prompt pasted
///     whole, then <c>Enter</c>), <c>send-keys</c>, <c>capture-pane</c> (to read a dialog) and <c>display-message</c> (whether
///     the pane's process still runs); <c>set-option -p allow-set-title off</c> keeps its title. Neither the finished-pane sweep nor <see cref="CloseAllAsync" /> closes such a pane.
/// </summary>
internal sealed partial class TmuxPanes
{
    /// <summary>
    ///     Opens a claude child's pane: closes every finished feed pane, places the pane as the layout places a feed pane,
    ///     splits it with <paramref name="request" />'s command started in its folder (<c>-c</c>), keeps the command from
    ///     retitling it (<c>set-option -p allow-set-title off</c>) and titles it. A split that fails opens no pane; a failed
    ///     option or title keeps it. Never throws: a cancellation opens no pane.
    /// </summary>
    public async Task<TmuxClaudeOpening> OpenClaudeAsync(TmuxClaudeRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var failures = new List<TmuxFailure>();
        try
        {
            await _lock.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return new TmuxClaudeOpening(null, failures);
        }

        try
        {
            if (!await CloseAsync(_panes.OfType<TmuxPane>().Where(p => p.Finished).ToList(), failures, cancellationToken) ||
                await PlaceAsync(failures, cancellationToken) is not { } placement)
            {
                return new TmuxClaudeOpening(null, failures);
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

                return new TmuxClaudeOpening(null, failures);
            }

            var pane = new TmuxClaudePane(id);
            _panes.Add(pane);

            // Claude Code titles its terminal after its session; the pane keeps CodeNinja's title, as every sub-agent pane.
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

            return new TmuxClaudeOpening(pane, failures);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    ///     Pastes <paramref name="text" /> into <paramref name="pane" /> as one bracketed paste and submits it:
    ///     <c>load-buffer -b &lt;buffer&gt; -</c> with the text on stdin, <c>paste-buffer -p -d</c> (the buffer deleted after),
    ///     then <c>send-keys Enter</c>. The first command that fails (or <c>canceled</c>) is returned; null when all succeeded.
    /// </summary>
    public async Task<TmuxFailure?> PasteAsync(TmuxClaudePane pane, string buffer, string text, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pane);
        ArgumentNullException.ThrowIfNull(text);

        return await SendAsync("load-buffer", ["load-buffer", "-b", buffer, "-"], text, cancellationToken)
               ?? await SendAsync("paste-buffer", ["paste-buffer", "-p", "-d", "-b", buffer, "-t", pane.Id], null, cancellationToken)
               ?? await SendAsync("send-keys", ["send-keys", "-t", pane.Id, "Enter"], null, cancellationToken);
    }

    /// <summary>Sends <paramref name="keys" /> (tmux key names, such as <c>Down</c> or <c>Escape</c>) to <paramref name="pane" />; the failure, or null.</summary>
    public Task<TmuxFailure?> SendKeysAsync(TmuxClaudePane pane, IReadOnlyList<string> keys, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pane);
        ArgumentNullException.ThrowIfNull(keys);

        return SendAsync("send-keys", ["send-keys", "-t", pane.Id, .. keys], null, cancellationToken);
    }

    /// <summary>Types <paramref name="text" /> into <paramref name="pane" /> as literal keys (<c>send-keys -l</c>), then <c>Enter</c>; the failure, or null.</summary>
    public async Task<TmuxFailure?> TypeAsync(TmuxClaudePane pane, string text, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pane);
        ArgumentNullException.ThrowIfNull(text);

        return await SendAsync("send-keys", ["send-keys", "-t", pane.Id, "-l", text], null, cancellationToken)
               ?? await SendAsync("send-keys", ["send-keys", "-t", pane.Id, "Enter"], null, cancellationToken);
    }

    /// <summary>The text <paramref name="pane" /> shows (<c>capture-pane -p</c>); null when the capture failed or was canceled.</summary>
    public async Task<string?> CaptureAsync(TmuxClaudePane pane, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pane);

        return await RunAsync(["capture-pane", "-p", "-t", pane.Id], cancellationToken) is { Succeeded: true } result ? result.Output : null;
    }

    /// <summary>
    ///     Whether <paramref name="pane" />'s process still runs (<c>display-message -p '#{pane_dead}'</c>): dead when tmux
    ///     says so, gone when the command failed (the pane closed with its process); null when it was canceled.
    /// </summary>
    public async Task<TmuxPaneState?> PaneStateAsync(TmuxClaudePane pane, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pane);
        var result = await RunAsync(["display-message", "-p", "-t", pane.Id, "#{pane_dead}"], cancellationToken);

        return result switch
        {
            null => null,
            { Succeeded: false } => TmuxPaneState.Gone,
            _ => FirstLine(result.Output) == "1" ? TmuxPaneState.Dead : TmuxPaneState.Alive
        };
    }

    /// <summary>
    ///     Takes <paramref name="pane" /> out of the layout, with <c>kill-pane</c> first when <paramref name="kill" />;
    ///     the kill's failure, if any. Never throws: a cancellation leaves the pane in place.
    /// </summary>
    public async Task<IReadOnlyList<TmuxFailure>> CloseClaudeAsync(TmuxClaudePane pane, bool kill, CancellationToken cancellationToken)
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

    /// <summary>Runs one sender command, with <paramref name="input" /> on its stdin when set; its failure, or null.</summary>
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
