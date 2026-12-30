using System.Text.Json;

namespace CodeNinja.Cli;

internal sealed partial class HerdrPanes(
    ITmuxRunner runner,
    string parent,
    IReadOnlyList<string> viewer,
    int parentPid,
    string socketPath = "") : ViewerPanes(runner, viewer, parentPid), IInteractivePanes
{
    private const string ViewerVariable = "CODENINJA_HERDR_VIEWER";

    public static bool IsViewer => Environment.GetEnvironmentVariable(ViewerVariable) == "1";

    protected override Viewer PrepareViewer(Viewer viewer)
    {
        // A wake or session switch may reopen the same feed before the old viewer polls again.
        // Each launch owns a distinct pair, so the old process can neither stay alive nor send late input.
        var key = Guid.NewGuid().ToString("N");
        string Unique(string path) => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, key + "." + Path.GetFileName(path));

        return viewer with { FeedPath = Unique(viewer.FeedPath), InboxPath = viewer.InboxPath is { } inbox ? Unique(inbox) : null };
    }

    public static HerdrPanes? Create(Func<string, string?> environment, ITmuxRunner? runner)
    {
        if (environment("HERDR_ENV") != "1" || environment("HERDR_PANE_ID") is not { } pane || !ValidId(pane) ||
            !Path.IsPathFullyQualified(environment("HERDR_BIN_PATH") ?? "") || !Path.IsPathFullyQualified(environment("HERDR_SOCKET_PATH") ?? "") ||
            Environment.ProcessPath is not { } process)
        {
            return null;
        }

        var command = TmuxPanes.ViewerCommand(process, Environment.GetCommandLineArgs().FirstOrDefault());

        return new HerdrPanes(runner ?? new TmuxProcessRunner(environment("HERDR_BIN_PATH")!, "herdr"), pane, command, Environment.ProcessId, environment("HERDR_SOCKET_PATH")!);
    }

    protected override async Task<Split?> LaunchAsync(Viewer request, List<TmuxFailure> failures, CancellationToken cancellationToken)
    {
        var target = request.Chat || _panes.Count == 0 ? null : await LargestAsync(cancellationToken);
        var right = !request.Chat && (target is null || target.Width >= 2 * target.Height);
        List<string> split = ["pane", "split", "--no-focus", "--direction", right ? "right" : "down", "--pane", target?.Id ?? parent];
        var command = PrepareCommand(split, ViewerCommand(request));
        if (cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        // Once the split is in flight, finish submitting the viewer even if the child is canceled.
        // Otherwise the user is left with a shell. Each command has its own process timeout.
        using var launch = new CancellationTokenSource(TmuxProcessRunner.Timeout * 2);
        var created = await RunAsync(split, launch.Token);
        if (created is not { Succeeded: true } || NewPane(created.Output) is not { } pane)
        {
            failures.Add(new TmuxFailure("pane split", created is null ? "timed out" : created.Error ?? "no new pane identity in its output"));

            return null;
        }

        // The socket may now point at a restarted server. Never submit input if the terminal changed.
        var (id, _) = pane;
        var check = await RunAsync(["pane", "get", id], launch.Token);
        if (check is not { Succeeded: true } || NewPane(check.Output) != pane)
        {
            failures.Add(new TmuxFailure("pane get", check is null ? "timed out" : check.Error ?? "cannot verify the new terminal"));

            return null;
        }

        var run = await RunAsync(["pane", "run", id, command], launch.Token);
        if (run is not { Succeeded: true })
        {
            failures.Add(new TmuxFailure("pane run", run?.Error ?? "timed out"));

            return null;
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        var width = target?.Width ?? TerminalWidth.Default;
        if (right && target is not null)
        {
            width = Math.Max(1, width / 2);
            if (_panes.Find(p => p.Id == target.Id) is TmuxPane narrowed)
            {
                narrowed.View.SetWidth(width);
            }
        }

        return new Split(id, width);
    }

    // Herdr 0.9.5 queues pane run as terminal input, not argv. Pass every argument as split
    // environment data instead: no path, title, prompt, or terminal control enters that input.
    // The per-split name also makes the command a no-op in a stale or unrelated shell.
    private static string PrepareCommand(List<string> split, IReadOnlyList<string> arguments)
    {
        var prefix = "CN_" + Guid.NewGuid().ToString("N")[..16] + "_";
        split.AddRange(["--env", ViewerVariable + "=1"]);
        var references = new List<string>();
        foreach (var argument in arguments)
        {
            var name = prefix + references.Count;
            split.AddRange(["--env", name + "=" + argument]);
            references.Add("\"$" + name + "\"");
        }

        return $"test -n {references[0]} && exec {string.Join(' ', references)}";
    }

    // The viewer replaces its shell and watches its own feed. Deleting the feed closes
    // exactly that viewer, even if it moved or its old pane id now belongs to someone else.
    protected override Task<bool> StopAsync(string id, List<TmuxFailure> failures, CancellationToken cancellationToken) => Task.FromResult(true);

    private static bool ValidId(string id) => id.Length is > 0 and <= 128 && char.IsAsciiLetterOrDigit(id[0]) &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is ':' or '-' or '_');

    private (string Id, string Terminal)? NewPane(string output) =>
        Identity(output) is { } pane && pane.Id != parent && !Owns(pane.Id) ? pane : null;

    private static (string Id, string Terminal)? Identity(string output)
    {
        try
        {
            using var document = JsonDocument.Parse(output, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var pane = document.RootElement.GetProperty("result").GetProperty("pane");
            var id = pane.GetProperty("pane_id").GetString();
            var terminal = pane.GetProperty("terminal_id").GetString();

            return id is not null && ValidId(id) && !string.IsNullOrWhiteSpace(terminal) ? (id, terminal) : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return null;
        }
    }

    private async Task<TmuxPaneSize?> LargestAsync(CancellationToken cancellationToken)
    {
        if (await RunAsync(["pane", "layout", "--current"], cancellationToken) is not { Succeeded: true } listing)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(listing.Output);
            var layout = document.RootElement.GetProperty("result").GetProperty("layout");
            TmuxPaneSize? largest = null;
            foreach (var pane in layout.GetProperty("panes").EnumerateArray())
            {
                if (pane.GetProperty("pane_id").GetString() is not { } id || !_panes.Any(p => p.Id == id))
                {
                    continue;
                }

                var rect = pane.GetProperty("rect");
                var size = new TmuxPaneSize(id, rect.GetProperty("width").GetUInt16(), rect.GetProperty("height").GetUInt16());
                if (size.Area > (largest?.Area ?? 0))
                {
                    largest = size;
                }
            }

            return largest;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            return null;
        }
    }
}
