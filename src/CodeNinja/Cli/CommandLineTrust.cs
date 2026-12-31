using System.CommandLine;

namespace CodeNinja.Cli;

internal sealed partial class CommandLineBuilder
{
    private Command BuildTrustCommand()
    {
        var trust = new Command("trust", "Inspect or change saved trust for this project or one exact directory");
        trust.SetAction((_, ct) => ManageTrustAsync(null, null, ct));
        foreach (var (name, description, grant) in new (string, string, bool?)[]
                 {
                     ("status", "Show the canonical project and its saved decision", null),
                     ("grant", "Trust this directory's instructions, configuration and programs", true),
                     ("revoke", "Forget trust before the next start", false)
                 })
        {
            var path = new Argument<string?>("directory") { Arity = ArgumentArity.ZeroOrOne };
            var command = new Command(name, description) { path };
            command.SetAction((result, ct) => ManageTrustAsync(result.GetValue(path), grant, ct));
            trust.Add(command);
        }

        return trust;
    }

    private async Task<int> ManageTrustAsync(string? directory, bool? grant, CancellationToken cancellationToken)
    {
        try
        {
            var root = ProjectTrust.Canonical(directory ?? await _projectRoots.ResolveProjectRootAsync(null, cancellationToken));
            if (grant is bool save)
            {
                ProjectTrust.Set(root, save);
            }

            var decision = ProjectTrust.IsGranted(root) ? "trusted" : "restricted (no saved trust)";
            _streams.Out.WriteLine($"Project: {DisplayText.OneLine(root)}\nTrust: {decision}");
            return 0;
        }
        catch (Exception ex) when (AtomicFile.IsFileSystemFailure(ex) || ex is ArgumentException)
        {
            _streams.Error.WriteLine($"Cannot manage project trust: {DisplayText.OneLine(ex.Message)}");
            return 2;
        }
    }

    private async Task<(bool Trusted, bool Once)> ResolveTrustAsync(string root, bool interactive, CancellationToken cancellationToken)
    {
        if (ProjectTrust.IsGranted(root))
        {
            return (true, false);
        }

        // The trust question goes to stderr. Don't consume an answer if the question isn't visible.
        if (!interactive || _streams.IsInputRedirected || _streams.IsOutputRedirected || _streams.IsErrorRedirected)
        {
            return (false, false);
        }

        var canonical = ProjectTrust.Canonical(root);
        _streams.Error.WriteLine($"Unknown project: {DisplayText.OneLine(canonical)}");
        _streams.Error.WriteLine("Trust enables project instructions, settings and programs with your permissions. It is not isolation.");
        _streams.Error.Write("Type 'trust' to save trust, 'once' to trust this run, or Enter to start restricted: ");
        var answer = (await _streams.In.ReadLineAsync(cancellationToken))?.Trim();
        if (answer is not ("trust" or "once"))
        {
            return (false, false);
        }

        try
        {
            if (ProjectTrust.Canonical(root) != canonical)
            {
                throw new IOException("The project path changed while awaiting your answer.");
            }

            if (answer == "trust")
            {
                ProjectTrust.Set(canonical, true);
            }

            return (true, answer == "once");
        }
        catch (Exception ex) when (AtomicFile.IsFileSystemFailure(ex))
        {
            throw new SettingsValidationException(canonical, "trust", $"Cannot grant project trust: {ex.Message}");
        }
    }
}
