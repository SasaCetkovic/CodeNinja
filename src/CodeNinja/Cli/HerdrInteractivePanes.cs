using System.Collections.Concurrent;

namespace CodeNinja.Cli;

internal sealed partial class HerdrPanes
{
    // Viewer bookkeeping shares _lock. Polling and input must not block other agents' startups.
    private readonly ConcurrentDictionary<TmuxInteractivePane, string> _terminals = new(ReferenceEqualityComparer.Instance);

    internal Func<string, string, string, string?, IReadOnlyList<string>, CancellationToken, Task<TmuxFailure?>> SendInput { get; init; } = HerdrPaneInput.SendAsync;
    internal Func<string, string, string, CancellationToken, Task<TmuxFailure?>> CloseTerminal { get; init; } = HerdrPaneInput.CloseAsync;

    public IReadOnlyList<string> OwnCommand => _viewer;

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

        string? folder = null;
        try
        {
            if (!await CloseAsync(_panes.OfType<TmuxPane>().Where(p => p.Finished).ToList(), failures, cancellationToken))
            {
                return new TmuxInteractiveOpening(null, failures);
            }

            var target = _panes.Count == 0 ? null : await LargestAsync(cancellationToken);
            var direction = target is null || target.Width >= 2 * target.Height ? "right" : "down";
            cancellationToken.ThrowIfCancellationRequested();
            folder = PrivateRuntimeFolder.Create();
            var variable = "CN_" + Guid.NewGuid().ToString("N");
            var script = Path.Combine(folder, "run");
            WriteLauncher(request, script, variable);
            // Finish collecting the split identity on cancellation so it can still be closed safely.
            using var split = new CancellationTokenSource(TmuxProcessRunner.Timeout);
            var created = await RunAsync(["pane", "split", "--no-focus", "--direction", direction, "--pane", target?.Id ?? parent, "--env", variable + "=" + script], split.Token);
            if (created is not { Succeeded: true } || NewPane(created.Output) is not { } identity)
            {
                failures.Add(new TmuxFailure("pane split", "cannot identify the new terminal"));
                return new TmuxInteractiveOpening(null, failures);
            }

            var pane = await StartRunnerAsync(identity, variable, script, failures, cancellationToken);
            return new TmuxInteractiveOpening(pane, failures);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new TmuxInteractiveOpening(null, failures);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or PlatformNotSupportedException)
        {
            failures.Add(new TmuxFailure("pane launch", "cannot prepare the private launcher"));
            return new TmuxInteractiveOpening(null, failures);
        }
        finally
        {
            if (folder is not null)
            {
                PrivateRuntimeFolder.TryDelete(folder);
            }

            _lock.Release();
        }
    }

    // The title, prompt, hook token and argv must never become terminal input or split environment.
    // exec replaces the interactive shell. Only the noninteractive launcher can signal readiness,
    // so a queued command, slow shell startup or failed exec cannot leave a shell accepting prompts.
    private static void WriteLauncher(TmuxInteractiveRequest request, string script, string variable)
    {
        if (OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException();
        }

        if (request.Command.Count == 0 || request.Command.Any(arg => arg.Contains('\0')) || !Path.IsPathFullyQualified(request.WorkingDirectory))
        {
            throw new ArgumentException("Invalid runner command or working directory.", nameof(request));
        }

        using var file = new FileStream(script, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
        });
        using var writer = new StreamWriter(file);
        writer.WriteLine("set +x");
        writer.WriteLine("command rm -f \"$0\" || exit 1");
        writer.WriteLine("unset " + variable);
        writer.WriteLine("cd " + ShellQuote.Quote(request.WorkingDirectory) + " || exit 1");
        writer.WriteLine(": >\"$0.ready\" || exit 1");
        writer.WriteLine("exec " + ShellQuote.Join(request.Command));
    }

    private async Task<TmuxInteractivePane?> StartRunnerAsync(
        (string Id, string Terminal) identity,
        string variable,
        string script,
        List<TmuxFailure> failures,
        CancellationToken cancellationToken)
    {
        var (id, terminal) = identity;
        var registered = false;
        using var launch = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        launch.CancelAfter(TmuxProcessRunner.Timeout * 2);
        try
        {
            launch.Token.ThrowIfCancellationRequested();
            var command = $"test -n \"${variable}\" && exec /bin/sh \"${variable}\"";
            if (await SendInput(socketPath, id, terminal, command, ["Enter"], launch.Token) is { } failure)
            {
                if (!cancellationToken.IsCancellationRequested)
                {
                    failures.Add(failure);
                }

                return null;
            }

            while (!File.Exists(script + ".ready"))
            {
                await Task.Delay(25, launch.Token);
            }

            launch.Token.ThrowIfCancellationRequested();
            var pane = new TmuxInteractivePane(id);
            _terminals[pane] = terminal;
            _panes.Add(pane);
            registered = true;
            return pane;
        }
        catch (OperationCanceledException) when (launch.IsCancellationRequested)
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                failures.Add(new TmuxFailure("pane launch", "timed out waiting for the runner"));
            }

            return null;
        }
        finally
        {
            if (!registered)
            {
                using var cleanup = new CancellationTokenSource(TmuxProcessRunner.Timeout);
                if (await CloseTerminal(socketPath, id, terminal, cleanup.Token) is { } failure)
                {
                    failures.Add(failure);
                }
            }
        }
    }

    public Task<TmuxFailure?> PasteAsync(TmuxInteractivePane pane, string buffer, string text, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(text);
        // Herdr applies the terminal's bracketed-paste framing to send_input.text itself.
        text = text.Replace("\r\n", "\n", StringComparison.Ordinal);
        return SendAsync(pane, text, ["Enter"], cancellationToken);
    }

    public Task<TmuxFailure?> TypeAsync(TmuxInteractivePane pane, string text, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(text);
        return SendAsync(pane, text, ["Enter"], cancellationToken);
    }

    public Task<TmuxFailure?> SendKeysAsync(TmuxInteractivePane pane, IReadOnlyList<string> keys, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(keys);
        return SendAsync(pane, null, keys, cancellationToken);
    }

    private async Task<TmuxFailure?> SendAsync(TmuxInteractivePane pane, string? text, IReadOnlyList<string> keys, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pane);
        if (!_terminals.TryGetValue(pane, out var terminal))
        {
            return new TmuxFailure("pane input", "pane is no longer owned");
        }

        if (text?.Any(c => char.IsControl(c) && c is not ('\n' or '\t')) == true)
        {
            return new TmuxFailure("pane input", "unsupported control character");
        }

        return await SendInput(socketPath, pane.Id, terminal, text, keys, cancellationToken);
    }

    public async Task<string?> CaptureAsync(TmuxInteractivePane pane, CancellationToken cancellationToken)
    {
        // The text-only CLI snapshot doesn't include the terminal id. Discard it on a server restart.
        if (await PaneStateAsync(pane, cancellationToken) != TmuxPaneState.Alive ||
            await RunAsync(["pane", "read", pane.Id, "--source", "visible", "--format", "text", "--raw"], cancellationToken) is not { Succeeded: true } result)
        {
            return null;
        }

        return await PaneStateAsync(pane, cancellationToken) == TmuxPaneState.Alive ? result.Output : null;
    }

    public async Task<TmuxPaneState?> PaneStateAsync(TmuxInteractivePane pane, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pane);
        if (!_terminals.TryGetValue(pane, out var terminal))
        {
            return TmuxPaneState.Gone;
        }

        // Retry only the read. An unreachable server isn't evidence that the runner exited:
        // reopening could start a second copy of the same conversation.
        for (var attempt = 0; attempt < 2 && !cancellationToken.IsCancellationRequested; attempt++)
        {
            var result = await RunAsync(["pane", "get", pane.Id], cancellationToken);
            if (result is { Succeeded: true } && Identity(result.Output) is { } current)
            {
                return current == (pane.Id, terminal) && _terminals.ContainsKey(pane) ? TmuxPaneState.Alive : TmuxPaneState.Gone;
            }

            if (result?.Error?.Contains("pane_not_found", StringComparison.Ordinal) == true)
            {
                return TmuxPaneState.Gone;
            }
        }

        return null;
    }

    public async Task<IReadOnlyList<TmuxFailure>> CloseInteractiveAsync(TmuxInteractivePane pane, bool kill, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pane);
        try
        {
            await _lock.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return [];
        }

        try
        {
            if (!_terminals.TryRemove(pane, out var terminal))
            {
                return [];
            }

            _panes.Remove(pane);
            return kill && await CloseTerminal(socketPath, pane.Id, terminal, cancellationToken) is { } failure ? [failure] : [];
        }
        finally
        {
            _lock.Release();
        }
    }
}
