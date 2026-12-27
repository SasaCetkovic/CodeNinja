using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodeNinja.Config;
using CodeNinja.Prompts;
using CodeNinja.Tests.Mcp;
using CodeNinja.Utilities;
using Microsoft.Extensions.AI;
using Xunit;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// <c>codeninja prompt list|show|edit|reset</c> and startup seeding, through <see cref="Program.Main"/> (FR23, FR24):
/// the seeded copies, which copy reaches the system message, an unknown variant at startup, and the editor.
/// Every run isolates <c>HOME</c> and <c>XDG_CONFIG_HOME</c> to one temporary user root that outlives the run, so the
/// developer's own prompt folder is never read or written. <c>VISUAL</c> and <c>EDITOR</c> point at temporary scripts.
/// </summary>
[Collection("SequentialCli")]
public sealed class PromptCommandTests : IDisposable
{
    private static readonly string[] Shipped = ["claude", "deepseek", "default", "descriptive", "glm", "kimi", "openai", "qwen"];

    private readonly string _root = Directory.CreateTempSubdirectory("cn-prompt-cmd-").FullName;
    private readonly string? _originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");
    private readonly string? _originalVisual = Environment.GetEnvironmentVariable("VISUAL");
    private readonly string? _originalEditor = Environment.GetEnvironmentVariable("EDITOR");

    private string Project => Path.Combine(_root, "project");
    // The space checks that paths reach the editor, and every other consumer, as one argument.
    private string UserRoot => Path.Combine(_root, "user root");
    private string StateHome => Path.Combine(_root, "state");
    private string UserPrompts => Path.Combine(UserRoot, "config", "codeninja", "prompts");
    private string ProjectPrompts => Path.Combine(Project, ".codeninja", "prompts");
    private string UserSettings => Path.Combine(UserRoot, "config", "codeninja", "settings.json");

    public PromptCommandTests()
    {
        Directory.CreateDirectory(Path.Combine(Project, ".codeninja"));
        WriteSettings(promptVariant: null);
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", Project);
        Environment.SetEnvironmentVariable("VISUAL", null);
        Environment.SetEnvironmentVariable("EDITOR", null);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _originalProjectRoot);
        Environment.SetEnvironmentVariable("VISUAL", _originalVisual);
        Environment.SetEnvironmentVariable("EDITOR", _originalEditor);
        Directory.Delete(_root, recursive: true);
    }

    private void WriteSettings(string? promptVariant, string? marker = null)
    {
        var profile = new Dictionary<string, object>
        {
            ["name"] = "mock",
            ["type"] = "main",
            ["provider"] = "mock",
            ["model"] = "mock-model"
        };
        if (promptVariant != null) profile["promptVariant"] = promptVariant;
        var settings = new Dictionary<string, object>
        {
            ["defaultProfile"] = "mock",
            ["providers"] = new { mock = new { endpoint = "https://mock.example.com", apiKey = "mock-key" } },
            ["profiles"] = new[] { profile }
        };
        if (marker != null)
        {
            // A stdio MCP server whose start leaves a marker file behind.
            settings["mcp"] = new
            {
                connectTimeout = 5,
                servers = new { marker = new { type = "stdio", command = McpMarker.Command, args = McpMarker.Args(marker) } }
            };
        }
        File.WriteAllText(Path.Combine(Project, ".codeninja", "settings.json"), JsonSerializer.Serialize(settings, TestJson.Options));
    }

    private async Task<ProgramHarness.Result> RunAsync(params string[] args) => await ProgramHarness.RunAsync(args, userRoot: UserRoot);

    private async Task<ProgramHarness.Result> RunSessionAsync(List<string> systemMessages, string[] args, IReadOnlyList<string>? typedLines = null) =>
        await ProgramHarness.RunAsync(args, typedLines, _ => new CapturingClient(systemMessages), userRoot: UserRoot,
            stateHome: StateHome);

    private string Script(string name, string body) => EditorShell.Script(_root, name, body);

    /// <summary>The shipped text of a prompt, as the user copy is seeded with it.</summary>
    private static byte[] ShippedBytes(string name) => PromptLibrary.BuiltIn.Resolve(name).Bytes;

    private static string[] Row(string listing, string name)
    {
        string row = listing.Split('\n').Single(line => line.StartsWith(name + " ", StringComparison.Ordinal));
        return Regex.Split(row, " {2,}");
    }

    /// <summary>The <c>SOURCE</c> column of one <c>prompt list</c> row.</summary>
    private static string Source(string listing, string name) => Row(listing, name)[1];

    /// <summary>The <c>USER COPY</c> column of one <c>prompt list</c> row.</summary>
    private static string UserCopy(string listing, string name) => Row(listing, name)[2];

    /// <summary>Records the system message of every request and answers <c>ok</c>.</summary>
    private sealed class CapturingClient(List<string> systemMessages) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            lock (systemMessages) systemMessages.Add(messages.First(m => m.Role == ChatRole.System).Text);
            await Task.Yield();
            yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("ok")] };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    [Fact]
    public async Task OneShot_FirstStart_SeedsTheShippedPrompts_AndSendsTheShippedDefaultText()
    {
        Assert.False(Directory.Exists(UserPrompts));
        var systemMessages = new List<string>();

        var result = await RunSessionAsync(systemMessages, ["-p", "hi"]);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("ok\n", result.Stdout);
        foreach (string name in Shipped)
        {
            Assert.Equal(ShippedBytes(name), File.ReadAllBytes(Path.Combine(UserPrompts, name + ".md")));
        }
        // The manifest records every seeded copy.
        var manifest = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(UserPrompts, ".written.json")), TestJson.Options)!;
        Assert.Equal(Shipped, manifest.Keys.Order(StringComparer.Ordinal));
        // Only the active shell tool's name changes in the request, never in the seeded file.
        string expected = Encoding.UTF8.GetString(ShippedBytes("default")).Trim();
        if (OperatingSystem.IsWindows()) expected = expected.Replace("`Bash`", "`PowerShell`", StringComparison.Ordinal);
        Assert.StartsWith(expected + "\n\n", Assert.Single(systemMessages));
        Assert.DoesNotContain("warning:", result.Stderr);
    }

    [Fact]
    public async Task OneShot_EditedUserCopy_ProjectOverride_AndNewVariant_ReachTheSystemMessage()
    {
        Assert.Equal(0, (await RunAsync("prompt", "list")).ExitCode);
        File.WriteAllText(Path.Combine(UserPrompts, "default.md"), "\nEDITED USER DEFAULT\n");
        var edited = new List<string>();
        Assert.Equal(0, (await RunSessionAsync(edited, ["-p", "hi"])).ExitCode);
        Assert.StartsWith("EDITED USER DEFAULT\n\n", Assert.Single(edited));

        Directory.CreateDirectory(ProjectPrompts);
        File.WriteAllText(Path.Combine(ProjectPrompts, "default.md"), "PROJECT DEFAULT");
        var overridden = new List<string>();
        Assert.Equal(0, (await RunSessionAsync(overridden, ["-p", "hi"])).ExitCode);
        Assert.StartsWith("PROJECT DEFAULT\n\n", Assert.Single(overridden));
        Assert.Equal("project", Source((await RunAsync("prompt", "list")).Stdout, "default"));

        File.WriteAllText(Path.Combine(UserPrompts, "gpt.md"), "GPT PROMPT");
        WriteSettings(promptVariant: "gpt");
        var added = new List<string>();
        Assert.Equal(0, (await RunSessionAsync(added, ["-p", "hi"])).ExitCode);
        Assert.StartsWith("GPT PROMPT\n\n", Assert.Single(added));
    }

    [Fact]
    public async Task UnknownVariantAtStartup_Exits2_WithOneLabelledLine_BeforeAnyMcpServerStarts()
    {
        string marker = Path.Combine(_root, "mcp-started");
        WriteSettings(promptVariant: "nosuch", marker: marker);
        var systemMessages = new List<string>();

        var oneShot = await RunSessionAsync(systemMessages, ["-p", "hi"]);
        var interactive = await RunSessionAsync(systemMessages, [], typedLines: ["hi"]);
        var explicitProfile = await RunSessionAsync(systemMessages, ["-p", "hi", "--profile", "mock"]);

        foreach (var result in new[] { oneShot, interactive, explicitProfile })
        {
            Assert.Equal(2, result.ExitCode);
            Assert.Single(result.Stderr.Split('\n'), l => l.Contains("'nosuch'", StringComparison.Ordinal));
            Assert.DoesNotContain("Unhandled exception", result.Stderr);
            Assert.DoesNotContain("   at ", result.Stderr);
        }
        Assert.Empty(systemMessages);
        Assert.False(File.Exists(marker));

        // A path-like variant is unknown too, and reads no file outside the prompt folders.
        File.WriteAllText(Path.Combine(UserPrompts, "..", "x.md"), "OUTSIDE");
        WriteSettings(promptVariant: "../x");
        var outside = await RunSessionAsync(systemMessages, ["-p", "hi"]);
        Assert.Equal(2, outside.ExitCode);
        Assert.Contains("'../x'", outside.Stderr);
        Assert.Empty(systemMessages);

        // Control: with a known variant the same settings do start the MCP server.
        WriteSettings(promptVariant: "glm", marker: marker);
        Assert.Equal(0, (await RunSessionAsync(systemMessages, ["-p", "hi"])).ExitCode);
        Assert.True(File.Exists(marker));
    }

    [Fact]
    public async Task List_Edit_Reset_ShowUneditedThenEditedThenUnedited_AndEveryCommandExits0()
    {
        using var shell = new EditorShell();
        Environment.SetEnvironmentVariable("VISUAL", Script("append.sh", "printf 'APPENDED LINE\\n' >> \"$1\""));
        string glm = Path.Combine(UserPrompts, "glm.md");

        var before = await RunAsync("prompt", "list");
        Assert.Equal(0, before.ExitCode);
        Assert.All(Shipped, name =>
        {
            Assert.Equal("user", Source(before.Stdout, name));
            Assert.Equal("unedited", UserCopy(before.Stdout, name));
        });

        var edit = await RunAsync("prompt", "edit", "glm");
        Assert.Equal(0, edit.ExitCode);
        Assert.EndsWith("APPENDED LINE\n", File.ReadAllText(glm));
        Assert.DoesNotContain("note:", edit.Stderr);

        var edited = await RunAsync("prompt", "list");
        Assert.Equal(0, edited.ExitCode);
        Assert.Equal("edited", UserCopy(edited.Stdout, "glm"));
        Assert.Equal("unedited", UserCopy(edited.Stdout, "kimi"));

        var reset = await RunAsync("prompt", "reset", "glm");
        Assert.Equal(0, reset.ExitCode);
        Assert.Equal(ShippedBytes("glm"), File.ReadAllBytes(glm));

        var after = await RunAsync("prompt", "list");
        Assert.Equal(0, after.ExitCode);
        Assert.Equal("unedited", UserCopy(after.Stdout, "glm"));
    }

    [Fact]
    public async Task Show_WritesTheEffectiveBytesUnchanged_WithNoLabelling()
    {
        byte[] userBytes = [.. Encoding.UTF8.Preamble, .. Encoding.UTF8.GetBytes("USER GLM\u001b[31m\nno final newline")];
        Directory.CreateDirectory(UserPrompts);
        File.WriteAllBytes(Path.Combine(UserPrompts, "glm.md"), userBytes);

        var user = await RunAsync("prompt", "show", "GLM");
        Assert.Equal(0, user.ExitCode);
        Assert.Equal(userBytes, user.RawStdout);
        Assert.Equal("", user.Stdout);
        Assert.Equal("", user.Stderr);

        foreach (var name in new[] { "kimi", "descriptive" })
        {
            var shipped = await RunAsync("prompt", "show", name);
            Assert.Equal(ShippedBytes(name), shipped.RawStdout);
        }

        Directory.CreateDirectory(ProjectPrompts);
        File.WriteAllText(Path.Combine(ProjectPrompts, "glm.md"), "PROJECT GLM");
        Assert.Equal("PROJECT GLM"u8.ToArray(), (await RunAsync("prompt", "show", "glm")).RawStdout);

        // Only edit loads settings: list, show and reset write no user settings file.
        Assert.Equal(0, (await RunAsync("prompt", "list")).ExitCode);
        Assert.Equal(0, (await RunAsync("prompt", "reset", "kimi")).ExitCode);
        Assert.False(File.Exists(UserSettings));
    }

    [Fact]
    public async Task Edit_EditorFailure_Exits1_AndLeavesTheSeededBytesAlone()
    {
        string editor = Script("fail.sh", "exit 7");
        Environment.SetEnvironmentVariable("EDITOR", editor);

        var result = await RunAsync("prompt", "edit", "glm");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains(EditorShell.Failure(editor), result.Stderr);
        Assert.Equal(ShippedBytes("glm"), File.ReadAllBytes(Path.Combine(UserPrompts, "glm.md")));
    }

    // $EDITOR, then $VISUAL, runs with the prompt's path as one argument after its own words; --project first copies
    // the effective text into the project folder; with neither variable set, edit exits 2 naming $EDITOR first.
    [Fact]
    public async Task Edit_RunsTheEditorOnThePath_ProjectCopiesTheEffectiveText_AndNoEditorExits2()
    {
        var none = await RunAsync("prompt", "edit", "glm");
        Assert.Equal(2, none.ExitCode);
        Assert.Contains("set $EDITOR or $VISUAL to edit prompts", none.Stderr);

        using var shell = new EditorShell();
        string argumentsFile = Path.Combine(_root, "arguments.txt");
        Environment.SetEnvironmentVariable("EDITOR", Script("record.sh", $"printf '%s\\n' \"$#\" \"$@\" > {ShellQuote.Quote(argumentsFile)}") + " --wait");
        Environment.SetEnvironmentVariable("VISUAL", "false");
        var editor = await RunAsync("prompt", "edit", "brand-new");
        Assert.Equal(0, editor.ExitCode);
        Assert.Equal(["2", "--wait", Path.Combine(UserPrompts, "brand-new.md")], File.ReadAllLines(argumentsFile));
        Assert.Empty(File.ReadAllBytes(Path.Combine(UserPrompts, "brand-new.md")));

        // With $EDITOR unset, $VISUAL runs.
        Environment.SetEnvironmentVariable("EDITOR", null);
        Environment.SetEnvironmentVariable("VISUAL", "true");
        File.WriteAllText(Path.Combine(UserPrompts, "glm.md"), "USER GLM\n");
        var project = await RunAsync("prompt", "edit", "glm", "--project");
        Assert.Equal(0, project.ExitCode);
        Assert.Equal("USER GLM\n", File.ReadAllText(Path.Combine(ProjectPrompts, "glm.md")));
        Assert.Equal("project", Source((await RunAsync("prompt", "list")).Stdout, "glm"));
    }

    // edit loads settings: it seeds a missing user settings file (editor.variable EDITOR), an unset editor.variable opens
    // $EDITOR, editor.variable "VISUAL" in the user or the project file opens $VISUAL over $EDITOR, and an invalid
    // settings file exits 2 with the settings error before any editor runs.
    [Fact]
    public async Task Edit_SeedsTheUserSettingsFile_FollowsEditorVariable_AndAnInvalidSettingsFileExits2()
    {
        using var shell = new EditorShell();
        string argumentsFile = Path.Combine(_root, "arguments.txt");
        Environment.SetEnvironmentVariable("EDITOR", "false");
        Environment.SetEnvironmentVariable("VISUAL", Script("record.sh", $"printf '%s\\n' \"$@\" > {ShellQuote.Quote(argumentsFile)}"));

        var seeded = await RunAsync("prompt", "edit", "glm");
        Assert.Equal(1, seeded.ExitCode);
        Assert.Contains("editor 'false' exited with code 1", seeded.Stderr);
        Assert.False(File.Exists(argumentsFile));
        Assert.Equal("EDITOR", SettingsLoader.LoadAndValidateSettingsFile(UserSettings).Editor!.Variable);

        File.WriteAllText(UserSettings, "{}");
        var unset = await RunAsync("prompt", "edit", "glm");
        Assert.Equal(1, unset.ExitCode);
        Assert.Contains("editor 'false' exited with code 1", unset.Stderr);
        Assert.False(File.Exists(argumentsFile));

        File.WriteAllText(UserSettings, """{ "editor": { "variable": "VISUAL" } }""");
        var visual = await RunAsync("prompt", "edit", "glm");
        Assert.True(visual.ExitCode == 0, visual.Stderr);
        Assert.Equal([Path.Combine(UserPrompts, "glm.md")], File.ReadAllLines(argumentsFile));
        File.Delete(argumentsFile);

        File.WriteAllText(UserSettings, "{}");
        File.WriteAllText(Path.Combine(Project, ".codeninja", "settings.json"), """{ "editor": { "variable": "VISUAL" } }""");
        var project = await RunAsync("prompt", "edit", "glm");
        Assert.True(project.ExitCode == 0, project.Stderr);
        Assert.Equal([Path.Combine(UserPrompts, "glm.md")], File.ReadAllLines(argumentsFile));
        File.Delete(argumentsFile);

        File.WriteAllText(UserSettings, """{ "editor": { "variable": "visual" } }""");
        var invalid = await RunAsync("prompt", "edit", "glm");
        Assert.Equal(2, invalid.ExitCode);
        Assert.Equal(
            $"Error in settings file '{UserSettings}': Expected 'EDITOR' or 'VISUAL' for key 'editor.variable' (key 'editor.variable')\n",
            invalid.Stderr);
        Assert.False(File.Exists(argumentsFile));
    }
}
