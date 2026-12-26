using System.CommandLine;
using CodeNinja.Session;
using CodeNinja.Tools;

namespace CodeNinja.Cli;

internal sealed partial class CommandLineBuilder
{
    private Command BuildAcpCommand()
    {
        var options = new RootOptions();
        var command = new Command("acp", "Serve Agent Client Protocol v1 over local standard input/output (not Docker)")
        {
            options.ProfileOption, options.EffortOption, options.ModeOption, options.HarnessOption, options.Restricted, options.TrustProject
        };
        command.SetAction(async (args, token) =>
        {
            var trust = args.GetValue(options.TrustProject);
            var restricted = args.GetValue(options.Restricted);
            var profile = args.GetValue(options.ProfileOption);
            var effort = args.GetValue(options.EffortOption);
            var harness = args.GetValue(options.HarnessOption);
            if (args.Tokens[0].Value != "acp" || trust && restricted ||
                !AgentModes.TryParse(args.GetValue(options.ModeOption) ?? "ask", out var mode) ||
                profile != null && string.IsNullOrWhiteSpace(profile) || effort != null && (string.IsNullOrWhiteSpace(effort) || effort.Contains('|')) ||
                harness != null && (!HarnessSettings.IsPreset(harness) || harness == "minimal"))
            {
                _streams.Error.WriteLine("Use acp first with valid session options. Choose --restricted or --trust-project, not both. ACP is local only; minimal requires Docker.");
                return 2;
            }

            try
            {
                // Pin identity and trust independently of any cwd submitted over the wire. Defer
                // settings and all integrations until a validated new/load for this exact root.
                var project = ProjectTrust.Canonical(await _projectRoots.ResolveProjectRootAsync(null, token));
                var trusted = trust || !restricted && ProjectTrust.IsGranted(project);
                var overrides = new Settings(profile, Effort: effort, Harness: harness == null ? null : new HarnessSettings(harness));
                var settings = new Lazy<Settings>(() => LoadSettings(project, overrides, trusted, TextWriter.Null)
                    with { Tmux = null, Herdr = null });
                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
                using var input = _streams.OpenStandardInput();
                using var output = _streams.OpenStandardOutput();
                var connection = new AcpConnection(input, output, lifetime);
                await using var server = new AcpServer(connection, project, (id, terminal, ct) =>
                {
                    // Never promote a running adapter, or start a new trusted session on a revoked grant.
                    if (trusted && !trust && !ProjectTrust.IsGrantedIdentity(project))
                    {
                        throw new AcpFault(-32006, "Project grant is no longer valid. Restart ACP.");
                    }
                    if (!trusted && settings.IsValueCreated) ProjectTrust.CheckRestrictedStorage(project);
                    return _scopes.RunAsync<SessionCommand, Repl>(handler => handler.OpenAcpAsync(project, settings.Value, mode, profile, id, terminal, ct));
                }, lifetime.Token);
                await connection.RunAsync(server.Receive, token);
                return 0;
            }
            catch (OperationCanceledException)
            {
                return 1;
            }
            catch (Exception)
            {
                _streams.Error.WriteLine("ACP stopped. Check workspace and stdio transport.");
                return 2;
            }
        });
        return command;
    }
}

internal sealed partial class SessionCommand
{
    internal async Task<Repl> OpenAcpAsync(string project, Settings settings, AgentMode mode, string? profileOverride,
        string? id, AcpTerminal terminal, CancellationToken cancellationToken)
    {
        _profileDiagnostics = TextWriter.Null;
        sessionSignIn.Write = terminal.WriteError;
        if (settings.Harness?.Preset == "minimal")
        {
            throw new AcpFault(-32006, "The minimal harness requires trusted Docker isolation. ACP cannot run it locally.");
        }
        HarnessPolicy.Resolve(settings, mode);
        var folder = SessionPaths.GetSessionFolder(project) + (settings.Restricted ? ".restricted" : "");
        var opened = id == null ? null : SessionStore.OpenIntactRoot(folder, id, project, cancellationToken);
        Repl? repl = null;
        try
        {
            if (opened?.Session.DirectoryHistory?.Any(path => settings.Restricted || !ProjectTrust.IsGrantedIdentity(path)) == true)
            {
                throw new AcpFault(-32006, "Saved directory history requires separate operator trust. Review the session in a terminal.");
            }
            // An omitted/empty ACP additionalDirectories list means no extra active roots,
            // not the CLI's default of restoring the saved edit scope. Don't mutate it on load.
            if (opened?.Session.AdditionalDirectories is { Count: > 0 })
            {
                throw new AcpFault(-32006, "Session has active additional directories. Resume in the CLI and remove them before loading in ACP.");
            }
            var name = profileOverride ?? opened?.Session.ProfileName;
            var profileName = ProfileResolver.CanonicalProfileName(settings, name ?? settings.DefaultProfile ?? string.Empty);
            var request = new CliRequest(project, settings, null, name, opened != null, id, Mode: mode);
            var prompts = PromptCommand.Open(project, TextWriter.Null, !settings.Restricted);
            if (!TryGetNewSessionProfile(new SessionStart(request, prompts, profileName), out var chosen, out var missingCredentials))
            {
                throw missingCredentials ? AcpFault.Credentials() : AcpFault.Configuration();
            }

            if (!settings.Restricted && !(await environmentChecker.CheckEnvironmentAsync(cancellationToken)).Success)
            {
                throw new AcpFault(-32007, "Trusted startup requires Git, Bash and ripgrep 15 or later.");
            }
            var options = new ReplOptions
            {
                InitialMode = mode,
                ProfileName = chosen.Name,
                Prompts = prompts,
                ChatGptSignIn = chosen.SignIn,
                DeferRepoMap = opened != null
            };
            repl = await replFactory.CreateAsync(project, settings, chosen.Profile, terminal, options, cancellationToken);
            await repl.StartAcpAsync(opened, terminal, cancellationToken);
            return repl;
        }
        catch
        {
            // Until the switch commits, the placeholder REPL doesn't own the opened store.
            try { if (repl != null) await repl.DisposeAsync(); }
            finally { opened?.Store.Dispose(); }
            throw;
        }
    }
}
