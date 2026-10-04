using System.CommandLine;
using System.ComponentModel;
using System.Diagnostics;
using CodeNinja.Config;
using CodeNinja.Prompts;

namespace CodeNinja.Cli;

/// <summary>
/// <c>codeninja prompt list|show|edit|reset</c> (FR23, FR24): manages the prompt files of <see cref="PromptLibrary"/>.
/// The subcommands load no settings; the project root comes from <see cref="ProjectRootResolver"/>. Each one first opens
/// the real library, which seeds the user copies. Output never enters a model context. Exit codes: 0 on success, 1 when
/// a file cannot be read or written or the editor fails, 2 for usage errors (a missing or unknown subcommand, a missing
/// argument, an invalid or unknown name, no editor). Every stderr line goes through <see cref="DisplayText.Safe"/>.
/// </summary>
internal static class PromptCommand
{
    internal const string NoEditorMessage = "set $VISUAL or $EDITOR to edit prompts";

    /// <summary>
    /// Builds the real prompt library for <paramref name="projectRoot"/> (the XDG user folder and the project's
    /// <c>.codeninja/prompts</c>), seeds it and prints each seeding warning to <paramref name="stderr"/>, labelled.
    /// Seeding never fails: a folder that cannot be written or locked leaves the built-in text in use.
    /// </summary>
    public static PromptLibrary Open(string projectRoot, TextWriter stderr)
    {
        ArgumentNullException.ThrowIfNull(stderr);
        var library = new PromptLibrary(PromptPaths.UserDirectory(), PromptPaths.ProjectDirectory(projectRoot));
        foreach (string warning in library.Seed())
        {
            stderr.WriteLine(DisplayText.Safe(warning));
        }
        return library;
    }

    /// <param name="openStandardOutput">Opens the raw standard output that <c>show</c> writes the prompt bytes to.</param>
    public static Command Create(Func<Stream> openStandardOutput)
    {
        ArgumentNullException.ThrowIfNull(openStandardOutput);
        var prompt = new Command("prompt", "List, show, edit and reset the system-prompt files");

        var list = new Command("list", "List the prompts, where each one comes from and the state of its user copy");
        list.SetAction(_ => Run((library, stdout, stderr) => List(library, stdout, stderr)));
        prompt.Add(list);

        var showName = NameArgument();
        var show = new Command("show", "Print the effective text of a prompt for this project") { showName };
        show.SetAction(parseResult => Run((library, _, stderr) => Show(library, parseResult.GetValue(showName), openStandardOutput, stderr)));
        prompt.Add(show);

        var editName = NameArgument();
        var projectOption = new Option<bool>("--project")
        {
            Description = "Edit the project copy in .codeninja/prompts, creating it from the effective text first"
        };
        var edit = new Command("edit", "Open the user copy of a prompt in $VISUAL or $EDITOR, creating it first when missing")
        {
            editName,
            projectOption
        };
        edit.SetAction(parseResult => Run((library, _, stderr) =>
            Edit(library, parseResult.GetValue(editName), parseResult.GetValue(projectOption), stderr)));
        prompt.Add(edit);

        var resetName = NameArgument();
        var reset = new Command("reset", "Restore the shipped text of a prompt in its user copy") { resetName };
        reset.SetAction(parseResult => Run((library, _, stderr) => Reset(library, parseResult.GetValue(resetName), stderr)));
        prompt.Add(reset);

        return prompt;
    }

    private static Argument<string> NameArgument() => new("name") { Description = "The prompt name, such as glm" };

    private static int Run(Func<PromptLibrary, TextWriter, TextWriter, int> subcommand)
    {
        TextWriter stdout = Console.Out;
        TextWriter stderr = Console.Error;
        string projectRoot = new ProjectRootResolver().ResolveProjectRoot();
        return subcommand(Open(projectRoot, stderr), stdout, stderr);
    }

    /// <summary>
    /// A <c>prompt &lt;name&gt;</c> argument, trimmed and lowercased (invariant culture). Unlike a blank
    /// <c>promptVariant</c>, a blank argument does not mean the default prompt: it stays blank, which is invalid.
    /// </summary>
    private static string NormalizeArgument(string? name) => name?.Trim().ToLowerInvariant() ?? string.Empty;

    // The valid-name check keeps a blank argument invalid; PromptVariants.IsShipped alone would read it as glm.
    private static bool IsShipped(string name) => PromptVariants.IsValidName(name) && PromptVariants.IsShipped(name);

    private static int List(PromptLibrary library, TextWriter stdout, TextWriter stderr)
    {
        var listing = library.List();
        foreach (string warning in listing.Warnings)
        {
            stderr.WriteLine(DisplayText.Safe(warning));
        }

        var rows = listing.Entries.Select(e => (e.Name, Source: SourceLabel(e.Source), UserCopy: UserCopyLabel(e.UserCopy))).ToList();
        int nameWidth = rows.Select(r => r.Name.Length).Append("NAME".Length).Max();
        int sourceWidth = rows.Select(r => r.Source.Length).Append("SOURCE".Length).Max();
        stdout.WriteLine($"{"NAME".PadRight(nameWidth)}  {"SOURCE".PadRight(sourceWidth)}  USER COPY");
        foreach (var (name, source, userCopy) in rows)
        {
            // Listed names are valid prompt names, which are printable ASCII.
            stdout.WriteLine($"{name.PadRight(nameWidth)}  {source.PadRight(sourceWidth)}  {userCopy}");
        }
        return 0;
    }

    internal static string SourceLabel(PromptSource source) => source switch
    {
        PromptSource.Project => "project",
        PromptSource.User => "user",
        _ => "built-in"
    };

    internal static string UserCopyLabel(UserCopyState state) => state switch
    {
        UserCopyState.Missing => "missing",
        UserCopyState.Unedited => "unedited",
        UserCopyState.Edited => "edited",
        UserCopyState.EditedDefaultChanged => "edited, shipped default changed since the edit",
        _ => "added"
    };

    /// <summary>Writes the effective text's bytes to standard output unchanged, like <c>cat</c>.</summary>
    private static int Show(PromptLibrary library, string? argument, Func<Stream> openStandardOutput, TextWriter stderr)
    {
        string name = NormalizeArgument(argument);
        ResolvedPrompt resolved;
        try
        {
            // An invalid name (a blank one included) is unknown and reads no file.
            resolved = PromptVariants.IsValidName(name)
                ? library.Resolve(name)
                : throw new UnknownPromptException(name, library.ProjectDirectory, library.UserDirectory);
        }
        catch (UnknownPromptException ex)
        {
            stderr.WriteLine(DisplayText.Safe(ex.Message));
            return 2;
        }
        catch (PromptException ex)
        {
            stderr.WriteLine(DisplayText.Safe(ex.Message));
            return 1;
        }

        Console.Out.Flush();
        using var stdout = openStandardOutput();
        stdout.Write(resolved.Bytes);
        stdout.Flush();
        return 0;
    }

    private static int Edit(PromptLibrary library, string? argument, bool project, TextWriter stderr)
    {
        string name = NormalizeArgument(argument);
        if (!PromptVariants.IsValidName(name))
        {
            stderr.WriteLine(DisplayText.Safe(
                $"invalid prompt name '{name}': use lowercase letters, digits, '.', '_' and '-', starting with a letter or digit, without '..'"));
            return 2;
        }

        string? editor = new[] { "VISUAL", "EDITOR" }
            .Select(Environment.GetEnvironmentVariable)
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
        if (editor is null)
        {
            stderr.WriteLine(NoEditorMessage);
            return 2;
        }

        string path;
        try
        {
            path = project ? library.EnsureProjectCopy(name) : library.EnsureUserCopy(name);
        }
        catch (PromptException ex)
        {
            stderr.WriteLine(DisplayText.Safe(ex.Message));
            return 1;
        }

        int exitCode;
        try
        {
            exitCode = RunEditor(editor, path);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            stderr.WriteLine(DisplayText.Safe($"cannot start editor '{editor}': {ex.Message}"));
            return 1;
        }

        if (exitCode != 0)
        {
            stderr.WriteLine(DisplayText.Safe($"editor '{editor}' exited with code {exitCode}"));
            return 1;
        }

        if (!project)
        {
            WriteOverrideNote(library, name, stderr);
        }
        return 0;
    }

    /// <summary>
    /// Runs <c>/bin/sh -c '&lt;editor&gt; "$@"' codeninja &lt;path&gt;</c> with inherited standard streams and waits for it,
    /// so an editor value with arguments (for example <c>code --wait</c>) works and the path is never re-split.
    /// </summary>
    private static int RunEditor(string editor, string path)
    {
        Console.Out.Flush();
        Console.Error.Flush();
        var startInfo = new ProcessStartInfo("/bin/sh") { UseShellExecute = false };
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add(editor + " \"$@\"");
        startInfo.ArgumentList.Add("codeninja");
        startInfo.ArgumentList.Add(path);
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("no process was started");
        process.WaitForExit();
        return process.ExitCode;
    }

    private static int Reset(PromptLibrary library, string? argument, TextWriter stderr)
    {
        string name = NormalizeArgument(argument);
        if (!IsShipped(name))
        {
            stderr.WriteLine(DisplayText.Safe($"'{name}' is not a shipped prompt; shipped: {string.Join(", ", PromptVariants.ShippedNames)}"));
            return 2;
        }

        string path;
        try
        {
            path = library.Reset(name);
        }
        catch (PromptException ex)
        {
            stderr.WriteLine(DisplayText.Safe(ex.Message));
            return 1;
        }

        stderr.WriteLine(DisplayText.Safe($"reset '{path}' to the shipped {name} prompt"));
        WriteOverrideNote(library, name, stderr);
        return 0;
    }

    /// <summary>
    /// Tells the user that their user copy is not in effect in this project, because a project copy overrides it. A
    /// project copy that may not be inspected is a <c>warning:</c> instead; the exit code is unchanged.
    /// </summary>
    private static void WriteOverrideNote(PromptLibrary library, string name, TextWriter stderr)
    {
        bool overridden;
        try
        {
            overridden = library.HasProjectCopy(name);
        }
        catch (PromptException ex)
        {
            stderr.WriteLine(DisplayText.Safe("warning: " + ex.Message));
            return;
        }

        if (overridden)
        {
            stderr.WriteLine(DisplayText.Safe($"note: {library.ProjectPath(name)} overrides this prompt in this project"));
        }
    }
}
