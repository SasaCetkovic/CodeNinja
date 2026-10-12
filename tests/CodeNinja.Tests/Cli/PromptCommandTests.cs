using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Prompts;
using Microsoft.Extensions.AI;
using Xunit;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// <c>codeninja prompt list|show|edit|reset</c> and startup seeding, through <see cref="Program.Main"/> (FR23, FR24).
/// Every run isolates <c>HOME</c> and <c>XDG_CONFIG_HOME</c> to one temporary user root that outlives the run, so the
/// developer's own prompt folder is never read or written. <c>VISUAL</c> and <c>EDITOR</c> point at temporary scripts.
/// </summary>
[Collection("SequentialCli")]
public sealed class PromptCommandTests : IDisposable
{
    private static readonly string[] Shipped = ["claude", "deepseek", "default", "glm", "kimi", "openai", "qwen"];

    private readonly string _root = Directory.CreateTempSubdirectory("cn-prompt-cmd-").FullName;
    private readonly string? _originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");
    private readonly string? _originalStateHome = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
    private readonly string? _originalVisual = Environment.GetEnvironmentVariable("VISUAL");
    private readonly string? _originalEditor = Environment.GetEnvironmentVariable("EDITOR");

    private string Project => Path.Combine(_root, "project");
    // The space checks that paths reach the editor, and every other consumer, as one argument.
    private string UserRoot => Path.Combine(_root, "user root");
    private string StateHome => Path.Combine(_root, "state");
    private string UserPrompts => Path.Combine(UserRoot, "config", "codeninja", "prompts");
    private string ProjectPrompts => Path.Combine(Project, ".codeninja", "prompts");

    public PromptCommandTests()
    {
        Directory.CreateDirectory(Path.Combine(Project, ".codeninja"));
        WriteSettings(promptVariant: null);
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", Project);
        Environment.SetEnvironmentVariable("XDG_STATE_HOME", StateHome);
        Environment.SetEnvironmentVariable("VISUAL", null);
        Environment.SetEnvironmentVariable("EDITOR", null);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _originalProjectRoot);
        Environment.SetEnvironmentVariable("XDG_STATE_HOME", _originalStateHome);
        Environment.SetEnvironmentVariable("VISUAL", _originalVisual);
        Environment.SetEnvironmentVariable("EDITOR", _originalEditor);
        Directory.Delete(_root, recursive: true);
    }

    private void WriteSettings(string? promptVariant, string? marker = null)
    {
        var profile = new Dictionary<string, object>
        {
            ["modelId"] = "mock-model",
            ["provider"] = new { endpoint = "https://mock.example.com", apiKey = "mock-key" }
        };
        if (promptVariant != null) profile["promptVariant"] = promptVariant;
        var settings = new Dictionary<string, object>
        {
            ["defaultProfile"] = "mock",
            ["profiles"] = new Dictionary<string, object> { ["mock"] = profile }
        };
        if (marker != null)
        {
            // A stdio MCP server whose start leaves a marker file behind.
            settings["mcp"] = new
            {
                connectTimeout = 5,
                servers = new { marker = new { type = "stdio", command = "/bin/sh", args = new[] { "-c", $"touch '{marker}'" } } }
            };
        }
        File.WriteAllText(Path.Combine(Project, ".codeninja", "settings.json"), JsonSerializer.Serialize(settings));
    }

    private async Task<ProgramHarness.Result> RunAsync(params string[] args) => await ProgramHarness.RunAsync(args, userRoot: UserRoot);

    private async Task<ProgramHarness.Result> RunSessionAsync(List<string> systemMessages, string[] args, IReadOnlyList<string>? typedLines = null) =>
        await ProgramHarness.RunAsync(args, typedLines, _ => new CapturingClient(systemMessages), userRoot: UserRoot,
            stateHome: StateHome);

    private string Script(string name, string body)
    {
        string path = Path.Combine(_root, name);
        File.WriteAllText(path, "#!/bin/sh\n" + body + "\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return path;
    }

    /// <summary>Whether this process can still read a path after its permissions were removed (it runs as root).</summary>
    private static bool PermissionsIgnored(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.EnumerateFileSystemEntries(path).ToList();
            else File.ReadAllBytes(path);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static byte[] ShippedBytes(string name) => new UTF8Encoding(false).GetBytes(PromptVariants.GetVariant(name));

    /// <summary>The <c>USER COPY</c> column of one <c>prompt list</c> row.</summary>
    private static string UserCopy(string listing, string name)
    {
        string row = listing.Split('\n').Single(line => line.StartsWith(name + " ", StringComparison.Ordinal));
        return Regex.Split(row, " {2,}")[2];
    }

    private static string Source(string listing, string name)
    {
        string row = listing.Split('\n').Single(line => line.StartsWith(name + " ", StringComparison.Ordinal));
        return Regex.Split(row, " {2,}")[1];
    }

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
        var manifest = JsonSerializer.Deserialize<Dictionary<string, string>>(
            File.ReadAllText(Path.Combine(UserPrompts, PromptLibrary.ManifestFileName)))!;
        Assert.Equal(Shipped.ToDictionary(n => n, n => PromptLibrary.Hash(ShippedBytes(n))), manifest);
        Assert.StartsWith(PromptVariants.GetVariant("default").Trim() + "\n\n", Assert.Single(systemMessages));
        Assert.DoesNotContain("warning:", result.Stderr);
    }

    [Fact]
    public async Task OneShot_PromptFolderIsARegularFile_WarnsOnce_AndUsesTheBuiltInText()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(UserPrompts)!);
        File.WriteAllText(UserPrompts, "not a folder");
        var systemMessages = new List<string>();

        var result = await RunSessionAsync(systemMessages, ["-p", "hi"]);

        Assert.Equal(0, result.ExitCode);
        var warning = Assert.Single(result.Stderr.Split('\n'), line => line.StartsWith("warning:", StringComparison.Ordinal));
        Assert.StartsWith($"warning: cannot write prompt folder '{UserPrompts}': ", warning);
        Assert.EndsWith("; using the built-in prompts", warning);
        Assert.StartsWith(PromptVariants.GetVariant("default").Trim() + "\n\n", Assert.Single(systemMessages));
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
    public async Task OneShotResume_AfterTheUserCopyIsEdited_SendsTheEditedText_AndReportsTheVariantChange()
    {
        var first = new List<string>();
        Assert.Equal(0, (await RunSessionAsync(first, ["-p", "hi"])).ExitCode);
        Assert.StartsWith(PromptVariants.GetVariant("default").Trim() + "\n\n", Assert.Single(first));
        File.WriteAllText(Path.Combine(UserPrompts, "default.md"), "EDITED BEFORE RESUME\n");

        var resumed = new List<string>();
        var result = await RunSessionAsync(resumed, ["--resume", "-p", "again"]);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("prefix changed: variant (first request won't hit the cache)", result.Stderr);
        Assert.StartsWith("EDITED BEFORE RESUME\n\n", Assert.Single(resumed));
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
            var line = Assert.Single(result.Stderr.Split('\n'), l => l.Contains("Unknown prompt variant", StringComparison.Ordinal));
            Assert.Equal($"Unknown prompt variant 'nosuch': no nosuch.md in {ProjectPrompts} or {UserPrompts}, and no shipped " +
                "prompt of that name (shipped: claude, deepseek, default, glm, kimi, openai, qwen)", line);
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
        Assert.Contains("Unknown prompt variant '../x'", outside.Stderr);

        // Control: with a known variant the same settings do start the MCP server.
        WriteSettings(promptVariant: "glm", marker: marker);
        Assert.Equal(0, (await RunSessionAsync(systemMessages, ["-p", "hi"])).ExitCode);
        Assert.True(File.Exists(marker));
    }

    [Fact]
    public async Task UnknownVariantAtStartup_WithControlCharacters_PrintsTheLabelledName()
    {
        WriteSettings(promptVariant: "x\u001b]0;t\u0007\u202e");
        var systemMessages = new List<string>();

        var result = await RunSessionAsync(systemMessages, ["-p", "hi"]);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains($"Unknown prompt variant 'x_]0;t__': no x_]0;t__.md in {ProjectPrompts} or {UserPrompts}, and no shipped " +
            "prompt of that name (shipped: claude, deepseek, default, glm, kimi, openai, qwen)\n", result.Stderr);
        Assert.DoesNotContain('\u001b', result.Stderr);
        Assert.DoesNotContain('\u202e', result.Stderr);
        Assert.Empty(systemMessages);
    }

    [Fact]
    public async Task List_PromptFolderIsARegularFile_ShowsBuiltInMissingRows_AndWarnsOnStderr()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(UserPrompts)!);
        File.WriteAllText(UserPrompts, "not a folder");

        var result = await RunAsync("prompt", "list");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(
            "NAME      SOURCE    USER COPY\n" +
            "claude    built-in  missing\n" +
            "deepseek  built-in  missing\n" +
            "default   built-in  missing\n" +
            "glm       built-in  missing\n" +
            "kimi      built-in  missing\n" +
            "openai    built-in  missing\n" +
            "qwen      built-in  missing\n",
            result.Stdout);
        Assert.StartsWith($"warning: cannot write prompt folder '{UserPrompts}': ", result.Stderr);
    }

    [Fact]
    public async Task List_UnreadableProjectFolder_WarnsOnStderr_AndExits0()
    {
        if (OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(ProjectPrompts);
        File.WriteAllText(Path.Combine(ProjectPrompts, "team.md"), "TEAM");
        File.SetUnixFileMode(ProjectPrompts, UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            if (PermissionsIgnored(ProjectPrompts)) return;

            var result = await RunAsync("prompt", "list");

            Assert.Equal(0, result.ExitCode);
            Assert.Contains($"warning: cannot read prompt folder '{ProjectPrompts}': ", result.Stderr);
            Assert.DoesNotContain("team", result.Stdout);
            Assert.Equal("unedited", UserCopy(result.Stdout, "glm"));
        }
        finally
        {
            File.SetUnixFileMode(ProjectPrompts, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public async Task UnreadableUserCopy_ShowAndEditProject_Exit1()
    {
        if (OperatingSystem.IsWindows()) return;
        Environment.SetEnvironmentVariable("EDITOR", "true");
        Assert.Equal(0, (await RunAsync("prompt", "list")).ExitCode);
        string glm = Path.Combine(UserPrompts, "glm.md");
        File.SetUnixFileMode(glm, UnixFileMode.None);
        if (PermissionsIgnored(glm)) return;

        var show = await RunAsync("prompt", "show", "glm");
        Assert.Equal(1, show.ExitCode);
        Assert.StartsWith($"cannot read prompt '{glm}': ", show.Stderr);
        Assert.Empty(show.RawStdout);

        var edit = await RunAsync("prompt", "edit", "glm", "--project");
        Assert.Equal(1, edit.ExitCode);
        Assert.StartsWith($"cannot read prompt '{glm}': ", edit.Stderr);
        Assert.False(File.Exists(Path.Combine(ProjectPrompts, "glm.md")));
    }

    /// <summary>Whether this process can still look into a folder without execute permission (it runs as root).</summary>
    private static bool SearchPermissionIgnored(string directory)
    {
        try
        {
            File.GetAttributes(Path.Combine(directory, "probe"));
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (IOException)
        {
            return true;
        }
    }

    [Fact]
    public async Task ProjectPromptFolderWithoutExecutePermission_IsAnAccessError_NotASilentFallThrough()
    {
        if (OperatingSystem.IsWindows()) return;
        Environment.SetEnvironmentVariable("EDITOR", "true");
        Assert.Equal(0, (await RunAsync("prompt", "list")).ExitCode);
        Directory.CreateDirectory(ProjectPrompts);
        string glm = Path.Combine(ProjectPrompts, "glm.md");
        File.WriteAllText(glm, "PROJECT GLM");
        File.SetUnixFileMode(ProjectPrompts, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        try
        {
            if (SearchPermissionIgnored(ProjectPrompts)) return;
            string denied = $"cannot read prompt '{glm}': ";

            var show = await RunAsync("prompt", "show", "glm");
            Assert.Equal(1, show.ExitCode);
            Assert.StartsWith(denied, show.Stderr);
            Assert.Single(show.Stderr.Split('\n'), line => line.Length > 0);
            Assert.Empty(show.RawStdout);
            Assert.Equal("", show.Stdout);

            // list still lists, and reports each path it cannot inspect once.
            var list = await RunAsync("prompt", "list");
            Assert.Equal(0, list.ExitCode);
            string[] warnings = list.Stderr.Split('\n').Where(line => line.Length > 0).ToArray();
            Assert.Equal(Shipped.Select(n => $"warning: cannot read prompt '{Path.Combine(ProjectPrompts, n + ".md")}': "),
                warnings.Select(w => w[..(w.IndexOf("': ", StringComparison.Ordinal) + 3)]).Order(StringComparer.Ordinal));
            Assert.Equal("user", Source(list.Stdout, "glm"));
            Assert.Equal("unedited", UserCopy(list.Stdout, "glm"));

            var editProject = await RunAsync("prompt", "edit", "glm", "--project");
            Assert.Equal(1, editProject.ExitCode);
            Assert.StartsWith(denied, editProject.Stderr);

            // The user copy is edited and reset as usual; the override note gives way to the warning.
            var edit = await RunAsync("prompt", "edit", "glm");
            Assert.Equal(0, edit.ExitCode);
            Assert.StartsWith("warning: " + denied, edit.Stderr);
            Assert.Single(edit.Stderr.Split('\n'), line => line.Length > 0);

            File.WriteAllText(Path.Combine(UserPrompts, "glm.md"), "EDITED");
            var reset = await RunAsync("prompt", "reset", "glm");
            Assert.Equal(0, reset.ExitCode);
            Assert.Equal(ShippedBytes("glm"), File.ReadAllBytes(Path.Combine(UserPrompts, "glm.md")));
            string[] resetLines = reset.Stderr.Split('\n').Where(line => line.Length > 0).ToArray();
            Assert.Equal(2, resetLines.Length);
            Assert.Equal($"reset '{Path.Combine(UserPrompts, "glm.md")}' to the shipped glm prompt", resetLines[0]);
            Assert.StartsWith("warning: " + denied, resetLines[1]);

            // A session does not start on the user copy or the built-in text: exit 2, and no request is sent.
            WriteSettings(promptVariant: "glm");
            var systemMessages = new List<string>();
            var oneShot = await RunSessionAsync(systemMessages, ["-p", "hi"]);
            Assert.Equal(2, oneShot.ExitCode);
            Assert.StartsWith(denied, Assert.Single(oneShot.Stderr.Split('\n'), line => line.Contains("cannot read prompt", StringComparison.Ordinal)));
            Assert.Equal("", oneShot.Stdout);
            Assert.Empty(systemMessages);

            foreach (var result in new[] { show, list, editProject, edit, reset, oneShot })
            {
                Assert.DoesNotContain("Unhandled exception", result.Stderr);
                Assert.DoesNotContain("   at ", result.Stderr);
                Assert.DoesNotContain("note:", result.Stderr);
            }
        }
        finally
        {
            File.SetUnixFileMode(ProjectPrompts, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        Assert.Equal("PROJECT GLM", File.ReadAllText(glm));
    }

    [Fact]
    public async Task Reset_AManifestThatCannotBeWritten_Exits1_SayingTheCopyWasWritten_AndTheNextStartRecordsIt()
    {
        string manifest = Path.Combine(UserPrompts, PromptLibrary.ManifestFileName);
        string glm = Path.Combine(UserPrompts, "glm.md");
        Directory.CreateDirectory(manifest);
        File.WriteAllText(glm, "MY OWN GLM");

        var reset = await RunAsync("prompt", "reset", "glm");

        Assert.Equal(1, reset.ExitCode);
        string[] lines = reset.Stderr.Split('\n').Where(line => line.Length > 0).ToArray();
        Assert.Equal(2, lines.Length);
        // Seeding wrote the six missing copies, and reset wrote this one; neither could record it.
        Assert.StartsWith($"warning: cannot write prompt manifest '{manifest}': ", lines[0]);
        Assert.EndsWith("; the prompt files were written and are recorded at the next start", lines[0]);
        Assert.StartsWith($"cannot write prompt manifest '{manifest}': ", lines[1]);
        Assert.EndsWith($"; '{glm}' was written and is recorded at the next start", lines[1]);
        Assert.DoesNotContain("Unhandled exception", reset.Stderr);
        Assert.Equal(ShippedBytes("glm"), File.ReadAllBytes(glm));

        Directory.Delete(manifest);
        var list = await RunAsync("prompt", "list");

        Assert.Equal(0, list.ExitCode);
        Assert.Equal("", list.Stderr);
        Assert.Equal("unedited", UserCopy(list.Stdout, "glm"));
        Assert.Equal(Shipped.ToDictionary(n => n, n => PromptLibrary.Hash(ShippedBytes(n))),
            JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(manifest))!);
    }

    [Fact]
    public async Task List_Edit_Reset_ShowUneditedThenEditedThenUnedited_AndEveryCommandExits0()
    {
        Environment.SetEnvironmentVariable("VISUAL", Script("append.sh", "printf 'APPENDED LINE\\n' >> \"$1\""));

        var before = await RunAsync("prompt", "list");
        Assert.Equal(0, before.ExitCode);
        Assert.Equal(
            "NAME      SOURCE  USER COPY\n" +
            "claude    user    unedited\n" +
            "deepseek  user    unedited\n" +
            "default   user    unedited\n" +
            "glm       user    unedited\n" +
            "kimi      user    unedited\n" +
            "openai    user    unedited\n" +
            "qwen      user    unedited\n",
            before.Stdout);

        var edit = await RunAsync("prompt", "edit", "glm");
        Assert.Equal(0, edit.ExitCode);
        Assert.EndsWith("APPENDED LINE\n", File.ReadAllText(Path.Combine(UserPrompts, "glm.md")));
        Assert.DoesNotContain("note:", edit.Stderr);

        var edited = await RunAsync("prompt", "list");
        Assert.Equal(0, edited.ExitCode);
        Assert.Equal("edited", UserCopy(edited.Stdout, "glm"));
        Assert.Equal("unedited", UserCopy(edited.Stdout, "kimi"));

        var reset = await RunAsync("prompt", "reset", "glm");
        Assert.Equal(0, reset.ExitCode);
        Assert.Equal(ShippedBytes("glm"), File.ReadAllBytes(Path.Combine(UserPrompts, "glm.md")));
        Assert.Equal($"reset '{Path.Combine(UserPrompts, "glm.md")}' to the shipped glm prompt\n", reset.Stderr);

        var after = await RunAsync("prompt", "list");
        Assert.Equal(0, after.ExitCode);
        Assert.Equal("unedited", UserCopy(after.Stdout, "glm"));
    }

    [Fact]
    public async Task List_ShowsAddedAndDefaultChangedCopies_AndProjectOnlyPrompts()
    {
        Assert.Equal(0, (await RunAsync("prompt", "list")).ExitCode);
        File.WriteAllText(Path.Combine(UserPrompts, "gpt.md"), "GPT");
        File.WriteAllText(Path.Combine(UserPrompts, "kimi.md"), "MY KIMI");
        string manifestPath = Path.Combine(UserPrompts, PromptLibrary.ManifestFileName);
        var manifest = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(manifestPath))!;
        manifest["kimi"] = PromptLibrary.Hash(Encoding.UTF8.GetBytes("AN OLDER SHIPPED KIMI"));
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest));
        Directory.CreateDirectory(ProjectPrompts);
        File.WriteAllText(Path.Combine(ProjectPrompts, "team.md"), "TEAM");
        File.Delete(Path.Combine(UserPrompts, "qwen.md"));
        File.WriteAllText(Path.Combine(UserPrompts, "qwen.md.bak"), "NOT A PROMPT");

        var list = await RunAsync("prompt", "list");

        Assert.Equal(0, list.ExitCode);
        Assert.Equal(
            "NAME      SOURCE   USER COPY\n" +
            "claude    user     unedited\n" +
            "deepseek  user     unedited\n" +
            "default   user     unedited\n" +
            "glm       user     unedited\n" +
            "gpt       user     added\n" +
            "kimi      user     edited, shipped default changed since the edit\n" +
            "openai    user     unedited\n" +
            "qwen      user     unedited\n" +
            "team      project  missing\n",
            list.Stdout);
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

        var shipped = await RunAsync("prompt", "show", "kimi");
        Assert.Equal(ShippedBytes("kimi"), shipped.RawStdout);

        Directory.CreateDirectory(ProjectPrompts);
        File.WriteAllText(Path.Combine(ProjectPrompts, "glm.md"), "PROJECT GLM");
        Assert.Equal("PROJECT GLM"u8.ToArray(), (await RunAsync("prompt", "show", "glm")).RawStdout);
    }

    [Theory]
    [InlineData("nosuch")]
    [InlineData("../x")]
    [InlineData(" ")]
    public async Task Show_UnknownOrInvalidName_Exits2_AndReadsNoFile(string name)
    {
        Directory.CreateDirectory(UserPrompts);
        File.WriteAllText(Path.Combine(UserPrompts, "..", "x.md"), "OUTSIDE");

        var result = await RunAsync("prompt", "show", name);

        Assert.Equal(2, result.ExitCode);
        Assert.Empty(result.RawStdout);
        Assert.StartsWith($"Unknown prompt variant '{name.Trim()}': ", result.Stderr);
    }

    [Fact]
    public async Task Edit_WithoutAnEditor_Exits2_AndAFailingEditorExits1()
    {
        var none = await RunAsync("prompt", "edit", "glm");
        Assert.Equal(2, none.ExitCode);
        Assert.Equal("set $VISUAL or $EDITOR to edit prompts\n", none.Stderr);

        Environment.SetEnvironmentVariable("VISUAL", "  ");
        Environment.SetEnvironmentVariable("EDITOR", Script("fail.sh", "exit 3"));
        var failed = await RunAsync("prompt", "edit", "glm");
        Assert.Equal(1, failed.ExitCode);
        Assert.Equal($"editor '{Path.Combine(_root, "fail.sh")}' exited with code 3\n", failed.Stderr);

        Environment.SetEnvironmentVariable("EDITOR", Path.Combine(_root, "no-such-editor"));
        var missing = await RunAsync("prompt", "edit", "glm");
        Assert.Equal(1, missing.ExitCode);
        Assert.Contains("exited with code 127", missing.Stderr);
    }

    [Fact]
    public async Task Edit_AnEditorThatCannotStart_Exits1_WithOneLine()
    {
        string editor = Script("never-runs.sh", "exit 0");
        Environment.SetEnvironmentVariable("VISUAL", editor);
        string originalShell = ExternalEditor.ShellPath;
        ExternalEditor.ShellPath = Path.Combine(_root, "no-such-shell");
        ProgramHarness.Result result;
        try
        {
            result = await RunAsync("prompt", "edit", "glm");
        }
        finally
        {
            ExternalEditor.ShellPath = originalShell;
        }

        Assert.Equal(1, result.ExitCode);
        Assert.StartsWith($"cannot start editor '{editor}': ", result.Stderr);
        Assert.Single(result.Stderr.TrimEnd('\n').Split('\n'));
    }

    [Fact]
    public async Task Edit_PassesThePathAsOneArgument_AndANewNameStartsEmpty()
    {
        string argumentsFile = Path.Combine(_root, "arguments.txt");
        Environment.SetEnvironmentVariable("VISUAL", Script("record.sh", $"printf '%s\\n' \"$#\" \"$@\" > '{argumentsFile}'") + " --wait");

        var result = await RunAsync("prompt", "edit", "brand-new");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(["2", "--wait", Path.Combine(UserPrompts, "brand-new.md")], File.ReadAllLines(argumentsFile));
        Assert.Empty(File.ReadAllBytes(Path.Combine(UserPrompts, "brand-new.md")));
        Assert.Equal("added", UserCopy((await RunAsync("prompt", "list")).Stdout, "brand-new"));
    }

    [Fact]
    public async Task EditProject_CreatesTheProjectCopyFromTheEffectiveText_AndEditingTheUserCopyNotesTheOverride()
    {
        Environment.SetEnvironmentVariable("EDITOR", "true");
        Assert.Equal(0, (await RunAsync("prompt", "list")).ExitCode);
        File.WriteAllText(Path.Combine(UserPrompts, "glm.md"), "USER GLM\n");

        var project = await RunAsync("prompt", "edit", "glm", "--project");

        Assert.Equal(0, project.ExitCode);
        Assert.Equal("USER GLM\n", File.ReadAllText(Path.Combine(ProjectPrompts, "glm.md")));
        Assert.DoesNotContain("note:", project.Stderr);
        Assert.Equal("project", Source((await RunAsync("prompt", "list")).Stdout, "glm"));

        var user = await RunAsync("prompt", "edit", "glm");
        Assert.Equal(0, user.ExitCode);
        Assert.Equal($"note: {Path.Combine(ProjectPrompts, "glm.md")} overrides this prompt in this project\n", user.Stderr);

        var reset = await RunAsync("prompt", "reset", "glm");
        Assert.Equal(0, reset.ExitCode);
        Assert.Contains($"note: {Path.Combine(ProjectPrompts, "glm.md")} overrides this prompt in this project", reset.Stderr);
        Assert.Equal("USER GLM\n", File.ReadAllText(Path.Combine(ProjectPrompts, "glm.md")));
    }

    [Fact]
    public async Task Reset_ANameThatIsNotShipped_Exits2()
    {
        var result = await RunAsync("prompt", "reset", "gpt");

        Assert.Equal(2, result.ExitCode);
        Assert.Equal("'gpt' is not a shipped prompt; shipped: claude, deepseek, default, glm, kimi, openai, qwen\n", result.Stderr);
    }

    [Fact]
    public async Task Reset_AFolderThatCannotBeWritten_Exits1()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(UserPrompts)!);
        File.WriteAllText(UserPrompts, "not a folder");

        var result = await RunAsync("prompt", "reset", "glm");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains($"cannot write prompt folder '{UserPrompts}'", result.Stderr.Split('\n').Last(l => l.Length > 0));
    }

    [Theory]
    [InlineData("prompt")]
    [InlineData("prompt", "nosuch")]
    [InlineData("prompt", "show")]
    [InlineData("prompt", "edit")]
    [InlineData("prompt", "reset")]
    [InlineData("prompt", "show", "a", "b")]
    [InlineData("prompt", "edit", "../x")]
    [InlineData("prompt", "edit", "a/b")]
    [InlineData("prompt", "reset", "../x")]
    public async Task UsageErrors_Exit2(params string[] args)
    {
        Environment.SetEnvironmentVariable("EDITOR", "true");

        var result = await RunAsync(args);

        Assert.Equal(2, result.ExitCode);
        Assert.NotEqual("", result.Stderr);
        Assert.False(File.Exists(Path.Combine(UserRoot, "config", "codeninja", "x.md")));
        Assert.False(Directory.Exists(Path.Combine(UserPrompts, "a")));
    }

    [Theory]
    [InlineData("prompt", "--help")]
    [InlineData("prompt", "list", "--help")]
    [InlineData("--version")]
    [InlineData("profiles")]
    [InlineData("--list-profiles")]
    public async Task HelpVersionAndProfileListing_DoNotSeed(params string[] args)
    {
        Assert.Equal(0, (await RunAsync(args)).ExitCode);
        Assert.False(Directory.Exists(UserPrompts));
    }
}
