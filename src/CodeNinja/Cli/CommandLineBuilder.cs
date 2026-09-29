using System.CommandLine;
using CodeNinja.Config;

namespace CodeNinja.Cli;

/// <summary>
/// What the root command was invoked with: the resolved project root and settings, the explicit
/// <c>--profile</c> (name and resolved profile) and <c>--resume [&lt;id&gt;]</c>.
/// </summary>
public sealed record CliRequest(
    string ProjectRoot,
    Settings Settings,
    Profile? Profile,
    string? ProfileName,
    bool Resume,
    string? ResumeId);

public static class CommandLineBuilder
{
    /// <param name="onExecute">Runs the session and returns the process exit code.</param>
    public static RootCommand BuildRootCommand(Func<CliRequest, int> onExecute)
    {
        var rootCommand = new RootCommand("CodeNinja CLI coding agent for .NET 10");

        var profileOption = new Option<string?>("--profile")
        {
            Description = "Model profile to use"
        };
        rootCommand.Add(profileOption);

        var listProfilesOption = new Option<bool>("--list-profiles")
        {
            Description = "List available model profiles"
        };
        rootCommand.Add(listProfilesOption);

        var resumeOption = new Option<string?>("--resume")
        {
            Description = "Resume a saved session (the latest one for this project when no id is given)",
            Arity = ArgumentArity.ZeroOrOne
        };
        rootCommand.Add(resumeOption);

        // Subcommand: profiles
        var profilesCommand = new Command("profiles", "List and manage model profiles");
        var listSubCommand = new Command("list", "List available model profiles");

        void ExecuteListProfiles()
        {
            var resolver = new ProjectRootResolver();
            string projectRoot = resolver.ResolveProjectRoot();
            var settings = SettingsLoader.Load(projectRoot);
            PrintProfiles(settings);
        }

        profilesCommand.SetAction(parseResult =>
        {
            try
            {
                ExecuteListProfiles();
                return 0;
            }
            catch (SettingsValidationException ex)
            {
                Console.Error.WriteLine(ex.Message);
                return 2;
            }
            catch (UnsetEnvironmentVariableException ex)
            {
                Console.Error.WriteLine(ex.Message);
                return 2;
            }
        });

        listSubCommand.SetAction(parseResult =>
        {
            try
            {
                ExecuteListProfiles();
                return 0;
            }
            catch (SettingsValidationException ex)
            {
                Console.Error.WriteLine(ex.Message);
                return 2;
            }
            catch (UnsetEnvironmentVariableException ex)
            {
                Console.Error.WriteLine(ex.Message);
                return 2;
            }
        });

        profilesCommand.Add(listSubCommand);
        rootCommand.Add(profilesCommand);

        rootCommand.SetAction(parseResult =>
        {
            try
            {
                bool listProfiles = parseResult.GetValue(listProfilesOption);
                if (listProfiles)
                {
                    ExecuteListProfiles();
                    return 0;
                }

                var resolver = new ProjectRootResolver();
                string projectRoot = resolver.ResolveProjectRoot();

                string? profileName = parseResult.GetValue(profileOption);
                Settings? cliOverrides = null;
                if (!string.IsNullOrEmpty(profileName))
                {
                    cliOverrides = new Settings(DefaultProfile: profileName);
                }

                var settings = SettingsLoader.Load(projectRoot, cliOverrides);

                Profile? resolvedProfile = null;
                if (!string.IsNullOrEmpty(profileName))
                {
                    resolvedProfile = ProfileResolver.ResolveProfile(settings, profileName);
                }

                bool resume = parseResult.GetResult(resumeOption) != null;
                string? resumeId = resume ? parseResult.GetValue(resumeOption) : null;

                return onExecute(new CliRequest(
                    projectRoot,
                    settings,
                    resolvedProfile,
                    string.IsNullOrEmpty(profileName) ? null : profileName,
                    resume,
                    string.IsNullOrWhiteSpace(resumeId) ? null : resumeId));
            }
            catch (SettingsValidationException ex)
            {
                Console.Error.WriteLine(ex.Message);
                return 2;
            }
            catch (UnsetEnvironmentVariableException ex)
            {
                Console.Error.WriteLine(ex.Message);
                return 2;
            }
        });

        return rootCommand;
    }

    public static void PrintProfiles(Settings settings)
    {
        Console.WriteLine("Available model profiles:");
        if (settings.Profiles == null || settings.Profiles.Count == 0)
        {
            Console.WriteLine("  (No profiles configured)");
            return;
        }

        // Group by model id or name to avoid duplicate alias lines in summary
        var seenModelIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, profile) in settings.Profiles)
        {
            string key = profile.ModelId ?? name;
            if (!seenModelIds.Add(key))
            {
                continue;
            }

            Console.WriteLine($"  - {name}:");
            Console.WriteLine($"      Model ID: {profile.ModelId}");
            Console.WriteLine($"      Provider Endpoint: {profile.Provider?.Endpoint}");
            Console.WriteLine($"      Provider ApiKey: {profile.Provider?.ApiKey ?? profile.ApiKey}");
            Console.WriteLine($"      Protocol: {profile.Protocol}");
            if (profile.Sampling != null)
            {
                Console.WriteLine($"      Sampling: Temperature={profile.Sampling.Temperature}, TopP={profile.Sampling.TopP}, TopK={profile.Sampling.TopK}");
            }
            Console.WriteLine($"      Reasoning Effort: {profile.ReasoningEffort}");
            Console.WriteLine($"      Prompt Variant: {profile.PromptVariant}");
            Console.WriteLine($"      Edit Format: {profile.EditFormat}");
            if (profile.Extras != null && profile.Extras.Count > 0)
            {
                string extrasStr = string.Join(", ", profile.Extras.Select(kvp => $"{kvp.Key}={kvp.Value}"));
                Console.WriteLine($"      Extras: {extrasStr}");
            }
        }
    }
}
