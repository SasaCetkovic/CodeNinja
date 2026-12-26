using System.CommandLine;
using CodeNinja.Prompts;

namespace CodeNinja.Cli;

internal sealed class PromptCommand(IStandardStreams streams, ProjectRootResolver projectRoots, SettingsLoader settingsLoader)
{
    private const string _NoEditorMessage = "set $EDITOR or $VISUAL to edit prompts";

    // Seeding errors are warnings because the built-in prompts remain available.
    public static PromptLibrary Open(string projectRoot, TextWriter stderr, bool trusted)
    {
        ArgumentNullException.ThrowIfNull(stderr);
        var library = new PromptLibrary(PromptPaths.UserDirectory(), trusted ? PromptPaths.ProjectDirectory(projectRoot) : null);
        foreach (var warning in library.Seed())
        {
            stderr.WriteLine(DisplayText.Safe(warning));
        }

        return library;
    }

    public static Command Create(CommandScopes scopes)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        var prompt = new Command("prompt", "List, show, edit and reset the system-prompt files");

        var list = new Command("list", "List the prompts, where each one comes from and the state of its user copy");
        list.SetAction((_, cancellationToken) => scopes.RunAsync<PromptCommand>(command =>
            command.RunAsync((library, stdout, stderr) => List(library, stdout, stderr), cancellationToken)));
        prompt.Add(list);

        var showName = NameArgument();
        var show = new Command("show", "Print the effective text of a prompt for this project") { showName };
        show.SetAction((parseResult, cancellationToken) => scopes.RunAsync<PromptCommand>(command => command.RunAsync(
            (library, stdout, stderr) => Show(library, parseResult.GetValue(showName), stdout, command.OpenStandardOutput, stderr),
            cancellationToken)));
        prompt.Add(show);

        var editName = NameArgument();
        var projectOption = new Option<bool>("--project")
        {
            Description = "Edit the project copy in .codeninja/prompts, creating it from the effective text first"
        };

        var edit = new Command("edit", "Open the user copy of a prompt in $EDITOR or $VISUAL, creating it first when missing")
        {
            editName,
            projectOption
        };

        edit.SetAction((parseResult, cancellationToken) => scopes.RunAsync<PromptCommand>(command => command.RunAsync(
            (library, projectRoot, _, stderr) =>
                command.Edit(library, projectRoot, parseResult.GetValue(editName), parseResult.GetValue(projectOption), stderr),
            cancellationToken)));

        prompt.Add(edit);

        var resetName = NameArgument();
        var reset = new Command("reset", "Restore the shipped text of a prompt in its user copy") { resetName };
        reset.SetAction((parseResult, cancellationToken) => scopes.RunAsync<PromptCommand>(command =>
            command.RunAsync((library, _, stderr) => Reset(library, parseResult.GetValue(resetName), stderr), cancellationToken)));
        prompt.Add(reset);

        return prompt;
    }

    private static Argument<string> NameArgument()
    {
        return new Argument<string>("name") { Description = "The prompt name, such as glm" };
    }

    private Stream OpenStandardOutput()
    {
        return streams.OpenStandardOutput();
    }

    private Task<int> RunAsync(Func<PromptLibrary, TextWriter, TextWriter, int> subcommand, CancellationToken cancellationToken)
    {
        return RunAsync((library, _, stdout, stderr) => subcommand(library, stdout, stderr), cancellationToken);
    }

    private async Task<int> RunAsync(Func<PromptLibrary, string, TextWriter, TextWriter, int> subcommand, CancellationToken cancellationToken)
    {
        var stdout = streams.Out;
        var stderr = streams.Error;
        var projectRoot = await projectRoots.ResolveProjectRootAsync(null, cancellationToken);

        var trusted = ProjectTrust.IsGranted(projectRoot);
        if (!trusted)
        {
            try
            {
                ProjectTrust.CheckRestrictedStorage(projectRoot);
            }
            catch (SettingsValidationException ex)
            {
                stderr.WriteLine(ex.Message);
                return 2;
            }
        }

        return subcommand(Open(projectRoot, stderr, trusted), projectRoot, stdout, stderr);
    }

    private static string NormalizeArgument(string? name)
    {
        return name?.Trim().ToLowerInvariant() ?? string.Empty;
    }

    // The valid-name check keeps a blank argument invalid; PromptVariants.IsShipped alone would read it as default.
    private static bool IsShipped(string name)
    {
        return PromptVariants.IsValidName(name) && PromptVariants.IsShipped(name);
    }

    private static int List(PromptLibrary library, TextWriter stdout, TextWriter stderr)
    {
        var listing = library.List();
        foreach (var warning in listing.Warnings)
        {
            stderr.WriteLine(DisplayText.Safe(warning));
        }

        var rows = listing.Entries.Select(e => (e.Name, Source: SourceLabel(e.Source), UserCopy: UserCopyLabel(e.UserCopy))).ToList();
        var nameWidth = rows.Select(r => r.Name.Length).Append("NAME".Length).Max();
        var sourceWidth = rows.Select(r => r.Source.Length).Append("SOURCE".Length).Max();
        stdout.WriteLine($"{"NAME".PadRight(nameWidth)}  {"SOURCE".PadRight(sourceWidth)}  USER COPY");

        foreach (var (name, source, userCopy) in rows)
        {
            // Listed names are valid prompt names, which are printable ASCII.
            stdout.WriteLine($"{name.PadRight(nameWidth)}  {source.PadRight(sourceWidth)}  {userCopy}");
        }

        return 0;
    }

    private static string SourceLabel(PromptSource source)
    {
        return source switch
        {
            PromptSource.Project => "project",
            PromptSource.User => "user",
            _ => "built-in"
        };
    }

    private static string UserCopyLabel(UserCopyState state)
    {
        return state switch
        {
            UserCopyState.Missing => "missing",
            UserCopyState.Unedited => "unedited",
            UserCopyState.Edited => "edited",
            UserCopyState.EditedDefaultChanged => "edited, shipped default changed since the edit",
            _ => "added"
        };
    }

    private static int Show(
        PromptLibrary library,
        string? argument,
        TextWriter text,
        Func<Stream> openStandardOutput,
        TextWriter stderr)
    {
        var name = NormalizeArgument(argument);
        ResolvedPrompt resolved = null!;

        var failed = Attempt(
            () => resolved = PromptVariants.IsValidName(name)
                ? library.Resolve(name)
                : throw new UnknownPromptException(name, library.ProjectDirectory, library.UserDirectory),
            stderr,
            unknownCode: 2);

        if (failed != 0)
        {
            return failed;
        }

        text.Flush();
        using var stdout = openStandardOutput();
        stdout.Write(resolved.Bytes);
        stdout.Flush();

        return 0;
    }

    private int Edit(PromptLibrary library, string projectRoot, string? argument, bool project, TextWriter stderr)
    {
        var name = NormalizeArgument(argument);
        if (!PromptVariants.IsValidName(name))
        {
            stderr.WriteLine(DisplayText.Safe(
                $"invalid prompt name '{name}': use lowercase letters, digits, '.', '_' and '-', starting with a letter or digit, without '..'"));

            return 2;
        }

        if (library.ProjectDirectory is null)
        {
            stderr.WriteLine("prompt edit starts an external editor and requires saved project trust (trust grant).");
            return 2;
        }

        // Only edit needs settings, to resolve editor.variable. Validation errors are already safe to print.
        string? variable = null;
        var invalid = CommandFailures.Run(
            () =>
            {
                UserSettingsFile.Seed(stderr);
                variable = settingsLoader.Load(projectRoot, stderr: stderr).Editor?.Variable;

                return 0;
            },
            ex => ex is SettingsValidationException ? new ExitFailure(2, ex.Message) : null,
            stderr.WriteLine);

        if (invalid != 0)
        {
            return invalid;
        }

        var editor = ExternalEditor.Resolve(variable);
        if (editor is null)
        {
            stderr.WriteLine(_NoEditorMessage);

            return 2;
        }

        var path = string.Empty;
        var failed = Attempt(() => path = project ? library.EnsureProjectCopy(name) : library.EnsureUserCopy(name), stderr);

        if (failed != 0)
        {
            return failed;
        }

        if (ExternalEditor.Edit(editor, path, stderr.WriteLine) != EditorOutcome.Saved)
        {
            return 1;
        }

        if (!project)
        {
            WriteOverrideNote(library, name, stderr);
        }

        return 0;
    }

    private static int Reset(PromptLibrary library, string? argument, TextWriter stderr)
    {
        var name = NormalizeArgument(argument);
        if (!IsShipped(name))
        {
            stderr.WriteLine(DisplayText.Safe($"'{name}' is not a shipped prompt; shipped: {string.Join(", ", PromptVariants.ShippedNames)}"));

            return 2;
        }

        var path = string.Empty;
        var failed = Attempt(() => path = library.Reset(name), stderr);

        if (failed != 0)
        {
            return failed;
        }

        stderr.WriteLine(DisplayText.Safe($"reset '{path}' to the shipped {name} prompt"));
        WriteOverrideNote(library, name, stderr);

        return 0;
    }

    // A failed override check shouldn't change the exit code: the user copy was already saved.
    private static void WriteOverrideNote(PromptLibrary library, string name, TextWriter stderr)
    {
        var overridden = false;

        if (Attempt(() => overridden = library.HasProjectCopy(name), stderr, warning: true) != 0)
        {
            return;
        }

        if (overridden)
        {
            stderr.WriteLine(DisplayText.Safe($"note: {library.ProjectPath(name)} overrides this prompt in this project"));
        }
    }

    private static int Attempt(Action step, TextWriter stderr, int unknownCode = 1, bool warning = false)
    {
        return CommandFailures.Run(
            () =>
            {
                step();

                return 0;
            },
            ex => ex switch
            {
                UnknownPromptException => new ExitFailure(unknownCode, DisplayText.Safe((warning ? "warning: " : "") + ex.Message)),
                PromptException => new ExitFailure(1, DisplayText.Safe((warning ? "warning: " : "") + ex.Message)),
                _ => null
            },
            stderr.WriteLine);
    }
}
