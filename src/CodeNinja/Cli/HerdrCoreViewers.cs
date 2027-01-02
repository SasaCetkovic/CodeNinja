using System.Text.Json;
using System.Text.Json.Nodes;
using CodeNinja.Session;

namespace CodeNinja.Cli;

// The App lists live children of a terminal as helpers. Run only the read-only viewer in
// Core, not the agent itself. No window commands, splits, interactive shell or inbox.
internal sealed class HerdrCoreViewers(string hc, string parent, IReadOnlyList<string> command) : ChildViewerPanes(command, Environment.ProcessId)
{
    // A wake can reopen the same child before the old viewer notices its feed is gone.
    protected override Viewer PrepareViewer(Viewer viewer) => viewer with
    {
        FeedPath = Path.Combine(Path.GetDirectoryName(viewer.FeedPath)!, $"{Guid.NewGuid():N}.pane")
    };

    protected override async Task<Split?> LaunchAsync(Viewer viewer, List<TmuxFailure> failures, CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TmuxProcessRunner.Timeout);
            timeout.Token.ThrowIfCancellationRequested();
            // Names must be lowercase, space-free and unique across concurrent sessions and wakes.
            if (!Repl.ValidCoreId(parent) || !viewer.Title.StartsWith(SessionChat.AgentPrefix, StringComparison.Ordinal) ||
                viewer.Title.Length <= SessionChat.AgentPrefix.Length || viewer.Title.AsSpan(SessionChat.AgentPrefix.Length).ContainsAnyExceptInRange('0', '9'))
                throw new ArgumentException();
            var name = viewer.Title + "-" + Path.GetFileName(viewer.FeedPath)[..6];
            var labels = new JsonObject();
            if (viewer.AgentGroup is { } group) labels["codeninja.agent"] = $"{group}:{viewer.Title}";
            using var core = new HcConnection(hc);
            var result = await core.CallAsync("terminal.run", new JsonObject
            {
                ["parent"] = parent,
                ["name"] = name,
                ["labels"] = labels,
                ["no_notify"] = true,
                ["rm"] = true,
                ["keep"] = false,
                ["die_with_parent"] = true,
                ["env"] = new JsonObject { ["CODENINJA_HERDR_VIEWER"] = "1" },
                ["argv"] = new JsonArray([.. ViewerCommand(viewer).Select(argument => (JsonNode?)argument)])
            }, timeout.Token) ?? throw new IOException();
            timeout.Token.ThrowIfCancellationRequested();
            var address = result.GetProperty("address").GetString();
            if (address is null || !Repl.ValidCoreId(address) || address == parent || _panes.Any(p => p.Id == address) ||
                result.GetProperty("name").GetString() != name || result.GetProperty("parent").GetString() != parent ||
                result.GetProperty("state").GetString() != "live" || result.GetProperty("keep").GetBoolean() || result.GetProperty("notify").GetBoolean() ||
                !result.GetProperty("rm").GetBoolean() || !result.GetProperty("die_with_parent").GetBoolean()) throw new JsonException();
            return new Split(address, TerminalWidth.Default, ReportStatus: true);
        }
        catch (Exception ex) when (HerdrCorePanes.ExpectedFailure(ex))
        {
            if (!cancellationToken.IsCancellationRequested) failures.Add(new TmuxFailure("terminal.run", "cannot start a Herdr Core child viewer"));
            return null;
        }
    }

    // tmux-pane watches its unique feed and the parent PID. Unlink on close or a lost launch
    // reply, never kill by address: the Core may have changed since terminal.run.
    protected override Task<bool> StopAsync(string id, List<TmuxFailure> failures, CancellationToken cancellationToken) => Task.FromResult(true);
}
