using CodeNinja.Session;

namespace CodeNinja.Cli;

public partial class Repl
{
    // The source stays locked until the new session is published or discarded.
    private sealed record MovedSession(FileStream Source, StagedCopy Copy) : IDisposable
    {
        public void Dispose()
        {
            Copy.Dispose();
            Source.Dispose();
        }
    }

    // Only the explicit CLI option comes here. Never search other projects or try the other trust partition.
    private MovedSession? StageMovedSession(string? id, string movedFrom, CancellationToken cancellationToken)
    {
        try
        {
            if (!Guid.TryParse(id, out var guid) || !Path.IsPathFullyQualified(movedFrom))
            {
                throw new InvalidDataException("Expected --resume <id> --moved-from <absolute-old-root>.");
            }

            var oldRoot = HistoricalRoot(movedFrom);
            var destination = ProjectTrust.Canonical(_projectRoot);
            if (oldRoot == destination || !Directory.Exists(destination))
            {
                throw new InvalidDataException("Run --moved-from in the new project, not the original directory.");
            }

            var folder = SessionPaths.GetSessionFolderForIdentity(oldRoot) + (_settings.Restricted ? ".restricted" : "");
            var path = SessionStore.PathFor(PhysicalMoveFolder(folder, oldRoot, destination), guid.ToString());
            var target = PhysicalMoveFolder(_sessionFolder, oldRoot, destination);
            if (new FileInfo(path).LinkTarget != null) throw new InvalidDataException("Cannot copy through a session link.");
            if (!File.Exists(path))
            {
                var domain = _settings.Restricted ? "restricted" : "trusted";
                throw new InvalidDataException($"Session not found in {domain} storage for the old project: {guid}");
            }

            // Do not call Open: its tail repair would modify the original.
            var source = SessionStore.OpenExclusive(path, FileAccess.Read);
            try
            {
                var events = new ConversationEvents();
                var loaded = SessionStore.ReadIntactRoot(source, guid.ToString(), events, cancellationToken);
                if (HistoricalRoot(loaded.Header.Cwd) != oldRoot)
                {
                    throw new InvalidDataException("Saved project root does not match --moved-from.");
                }

                return new MovedSession(source, SessionStore.StageConversationCopy(target, _projectRoot, loaded, events, cancellationToken));
            }
            catch
            {
                source.Dispose();
                throw;
            }
        }
        catch (Exception ex) when (AtomicFile.IsFileSystemFailure(ex) || ex is InvalidDataException or ArgumentException or SessionCorruptException)
        {
            _terminal.WriteError($"Cannot copy moved session: {DisplayText.Safe(ex.Message)}");
            return null;
        }
    }

    private string PhysicalMoveFolder(string folder, string oldRoot, string destination)
    {
        if (new DirectoryInfo(folder).LinkTarget != null) throw new InvalidDataException("Cannot copy through a session link.");
        if (!_settings.Restricted) return ProjectTrust.Canonical(folder);

        // Neither checkout may supply or redirect the other one's restricted state.
        ProjectTrust.Canonical(folder, oldRoot);
        return ProjectTrust.Canonical(folder, destination);
    }

    private static string HistoricalRoot(string path)
    {
        // Resolve surviving ancestors (e.g. /tmp on macOS), never a replacement leaf link or its new case.
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        return Path.GetDirectoryName(full) is { } parent
            ? Path.Combine(ProjectTrust.Canonical(parent), Path.GetFileName(full))
            : ProjectTrust.Canonical(full);
    }
}
