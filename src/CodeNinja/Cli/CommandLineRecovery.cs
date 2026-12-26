using System.CommandLine;
using CodeNinja.Session;

namespace CodeNinja.Cli;

internal sealed partial class CommandLineBuilder
{
    private Command BuildSessionCommand()
    {
        var id = new Argument<string>("id") { Description = "Root session id for this project" };
        var restricted = new Option<bool>("--restricted") { Description = "Use only restricted session storage" };
        var trust = new Option<bool>("--trust-project") { Description = "Access trusted sessions for this operation only" };
        var recover = new Command("recover", "Preview and confirm a new session from the intact prefix of a damaged session")
        {
            id, restricted, trust
        };
        recover.SetAction((args, ct) => RecoverAsync(args.GetRequiredValue(id), args.GetValue(restricted), args.GetValue(trust), ct));
        return new Command("session", "Manage saved sessions") { recover };
    }

    // No REPL, settings, provider, Git, hooks or MCP. Never look in the other trust domain for a missing ID.
    private async Task<int> RecoverAsync(string id, bool restricted, bool trustOnce, CancellationToken cancellationToken)
    {
        try
        {
            if (restricted && trustOnce || !Guid.TryParse(id, out var guid))
            {
                _streams.Error.WriteLine("Usage: codeninja session recover <id> [--restricted | --trust-project]");
                return 2;
            }

            var project = await _projectRoots.ResolveProjectRootAsync(null, cancellationToken);
            var root = ProjectTrust.Canonical(project);
            var trusted = trustOnce || !restricted && ProjectTrust.IsGranted(root);
            if (!trusted)
            {
                ProjectTrust.CheckRestrictedStorage(root);
            }

            var folder = SessionPaths.GetSessionFolder(root) + (trusted ? "" : ".restricted");
            var path = SessionStore.PathFor(folder, guid.ToString());
            if (!File.Exists(path))
            {
                _streams.Error.WriteLine($"Session not found in {(trusted ? "trusted" : "restricted")} storage for this project: {guid}");
                return 2;
            }

            var physical = ProjectTrust.Canonical(folder);
            if (new DirectoryInfo(folder).LinkTarget != null || new FileInfo(path).LinkTarget != null)
            {
                throw new InvalidDataException("Cannot recover through a session link.");
            }

            using var source = SessionStore.OpenExclusive(SessionStore.PathFor(physical, guid.ToString()), FileAccess.Read);
            var preview = SessionStore.PreviewRecovery(source, cancellationToken);
            var header = preview.Prefix.Header;
            if (!header.IsRoot || header.SessionId != guid.ToString() || !Path.IsPathFullyQualified(header.Cwd))
            {
                throw new InvalidDataException("Source identity does not match a root session.");
            }

            void CheckAccess()
            {
                if (ProjectTrust.Canonical(header.Cwd) != root || ProjectTrust.Canonical(project) != root ||
                    ProjectTrust.Canonical(folder) != physical || trusted && !trustOnce && !ProjectTrust.IsGranted(root))
                {
                    throw new InvalidDataException("Project identity, storage or trust changed.");
                }

                if (preview.Prefix.DirectoryHistory?.Any(d => !trusted || !ProjectTrust.IsGrantedIdentity(d)) == true)
                {
                    throw new InvalidDataException("A saved additional directory requires separate trust, even if later removed.");
                }
            }

            CheckAccess();
            ShowRecoveryPreview(preview);
            if (_streams.IsInputRedirected || _streams.IsOutputRedirected)
            {
                _streams.Error.WriteLine("Recovery requires confirmation in a terminal. No session created.");
                return 1;
            }

            _streams.Out.Write("Create a new ask-mode session? Type 'yes' to confirm: ");
            _streams.Out.Flush();
            if ((await _streams.In.ReadLineAsync(cancellationToken))?.Trim() != "yes")
            {
                _streams.Out.WriteLine("Recovery canceled. No session created.");
                return 1;
            }

            CheckAccess();
            var newId = SessionStore.PublishRecovery(physical, project, preview, cancellationToken);
            var flag = !trusted ? "--restricted " : trustOnce ? "--trust-project " : "";
            _streams.Out.WriteLine($"Recovered session {newId}. Resume with: codeninja {flag}--resume {newId}");
            return 0;
        }
        catch (OperationCanceledException)
        {
            return 1;
        }
        catch (SessionCorruptException)
        {
            _streams.Error.WriteLine("Cannot recover: the conversation copy failed validation.");
            return 2;
        }
        catch (Exception ex) when (AtomicFile.IsFileSystemFailure(ex) || ex is InvalidDataException or ArgumentException or SettingsValidationException)
        {
            _streams.Error.WriteLine($"Cannot recover: {DisplayText.Safe(ex.Message)}");
            return 2;
        }
    }

    private void ShowRecoveryPreview(RecoveryPreview preview)
    {
        var units = preview.Prefix.Units;
        var last = units.OfType<AssistantExchangeUnit>().Last();
        var response = last.AssistantMessage.Text;
        var description = string.IsNullOrWhiteSpace(response)
            ? last.FunctionResults.Count > 0 ? "[completed tool round]" : "[no visible text]"
            : ToolActivityRenderer.Fit(response, 120);
        var cause = preview.CorruptLine is int line ? $"Corruption at line {line}" : "Incomplete tail";
        _streams.Out.WriteLine($"{cause}. Keep {units.Count} conversation units from session {preview.Prefix.Header.SessionId}.");
        _streams.Out.WriteLine($"Last complete exchange: {description}");
        if (units[^1] is UserExchangeUnit)
        {
            _streams.Out.WriteLine("Also keeping the trailing user input as history, not as a new request.");
        }

        var omitted = preview.LastLine - preview.FirstOmittedLine + 1;
        _streams.Out.WriteLine($"Omit lines {preview.FirstOmittedLine}-{preview.LastLine} ({omitted} lines, {preview.OmittedBytes} bytes). The original remains unchanged.");
        _streams.Out.WriteLine("No actions will run. Check for effects of omitted commands before continuing.");
    }
}
