using System.CommandLine;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CodeNinja.Cli;

internal static class HerdrAppCommand
{
    internal static Command Create(IStandardStreams streams, ProjectRootResolver projectRoots)
    {
        var integration = new Command("integration", "Manage CodeNinja integrations");
        foreach (var verb in new[] { "install", "update", "uninstall" })
        {
            var action = new Command(verb);
            var app = new Command("herdr-app", "CodeNinja launcher, icon and optional panel for Herdr App");
            app.SetAction(_ => Run(streams, verb));
            action.Add(app);
            integration.Add(action);
        }

        var folder = new Argument<string>("absolute-folder");
        var history = new Command("herdr-app", "List recent saved sessions as JSON for a trusted project") { folder };
        history.SetAction((args, ct) => ListSessionsAsync(streams, projectRoots, args.GetRequiredValue(folder), ct));
        integration.Add(new Command("sessions", "List saved sessions") { history });
        return integration;
    }

    private static async Task<int> ListSessionsAsync(IStandardStreams streams, ProjectRootResolver projectRoots, string folder, CancellationToken cancellationToken)
    {
        if (!Path.IsPathFullyQualified(folder) || !Directory.Exists(folder))
        {
            streams.Error.WriteLine("Expected an absolute path to an existing folder.");
            return 2;
        }

        try
        {
            var project = ProjectTrust.Canonical(await projectRoots.ResolveProjectRootAsync(folder, cancellationToken));
            var trusted = ProjectTrust.IsGrantedIdentity(project);
            var files = trusted ? HerdrAppSessions.Recent(SessionPaths.GetSessionFolderForIdentity(project)) : [];
            var result = new JsonObject
            {
                ["version"] = 1,
                ["project"] = project,
                ["trusted"] = trusted,
                ["sessions"] = HerdrAppSessions.ToJson(files)
            };
            streams.Out.WriteLine(JsonSerializer.Serialize(result, CommonJsonContext.Default.JsonObject));
            return 0;
        }
        catch (Exception ex) when (AtomicFile.IsFileSystemFailure(ex) || ex is ArgumentException)
        {
            streams.Error.WriteLine($"Cannot list Herdr App sessions: {DisplayText.Safe(ex.Message)}");
            return 2;
        }
    }

    // Herdr App uses XDG or ~/.config on all platforms, including Windows. Never resolve a relative home against a project.
    internal static string AppHome()
    {
        var app = Environment.GetEnvironmentVariable("HERDR_APP_HOME");
        if (app is not null && Path.IsPathFullyQualified(app))
        {
            return Path.TrimEndingDirectorySeparator(app);
        }

        var config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (config is null || !Path.IsPathFullyQualified(config))
        {
            config = Path.Combine(UserProfile.GetHome(), ".config");
        }

        if (!Path.IsPathFullyQualified(config)) throw new IOException("Cannot locate the Herdr App home. Set HERDR_APP_HOME to an absolute path.");

        return Path.Combine(config, "herdr-app");
    }

    private static int Run(IStandardStreams streams, string verb)
    {
        try
        {
            var home = AppHome();
            HerdrAppInstallation.Apply(home, uninstall: verb == "uninstall");
            streams.Out.WriteLine($"Herdr App {verb} complete: {DisplayText.Safe(home)}");
            if (verb != "uninstall")
            {
                streams.Out.WriteLine("Start CodeNinja from the + menu. Set herdr.panes to true for automatic chat, questions and sidebar helpers.");
            }

            return 0;
        }
        catch (Exception ex) when (AtomicFile.IsFileSystemFailure(ex) || ex is JsonException or InvalidOperationException or ArgumentException)
        {
            streams.Error.WriteLine($"Herdr App {verb} failed: {DisplayText.Safe(ex.Message)}");
            return 1;
        }
    }
}
