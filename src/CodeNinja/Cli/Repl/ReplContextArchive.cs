using CodeNinja.Session;
using Microsoft.Extensions.AI;

namespace CodeNinja.Cli;

public partial class Repl
{
    private bool ArchiveEnabled => _settings.Context?.Archive == true && !_settings.Restricted && _harness.ToolNames is null;

    private IEnumerable<ChatMessage> ActiveHistory => Session.Archive?.Project(Session.Transcript) ?? Session.Transcript;

    // Fork checks and handoff notes may consume an accepted projection, never promote a pending change.
    private IChatClient WithRootHistory(IChatClient inner) => WithModelMeter(Session.Archive is { } archive
        ? new ArchiveChatClient(inner, archive, _terminal.WriteError, readOnly: true)
        : inner);

    private void ShowContextArchive()
    {
        if (Session.Archive is { } archive)
        {
            var archived = archive.Entries.Where(e => archive.Archived(e.Id)).Sum(e => (long)e.Length);
            var active = archive.Entries.Sum(e => (long)e.Length) - archived;
            _terminal.WriteLine($"Eligible tool output: {active} active chars, {archived} archived chars. /context reset restores full history.");
        }
    }

    private void ResetContextArchive()
    {
        if (Session.Archive == null)
        {
            _terminal.WriteLine("Context archive is off. Enable context.archive in a trusted standard session and restart.");
        }
        else if (Session.Archive.Reset())
        {
            _promptTokens.Reset();
            RefreshStatusEstimate();
            _terminal.WriteLine("Context archive reset; full history restored.");
        }
    }
}
