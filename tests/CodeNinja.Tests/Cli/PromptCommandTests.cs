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

    private ProgramHarness.Result Run(params string[] args) => ProgramHarness.Run(args, userRoot: UserRoot);

    private ProgramHarness.Result RunSession(List<string> systemMessages, string[] args, IReadOnlyList<string>? typedLines = null) =>
        ProgramHarness.Run(args, typedLines, _ => new CapturingClient(systemMessages), userRoot: UserRoot,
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
    public void OneShot_FirstStart_SeedsTheShippedPrompts_AndSendsTheShippedDefaultText()
    {
        Assert.False(Directory.Exists(UserPrompts));
        var systemMessages = new List<string>();

        var result = RunSession(systemMessages, ["-p", "hi"]);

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
    public void OneShot_PromptFolderIsARegularFile_WarnsOnce_AndUsesTheBuiltInText()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(UserPrompts)!);
        File.WriteAllText(UserPrompts, "not a folder");
        var systemMessages = new List<string>();

        var result = RunSession(systemMessages, ["-p", "hi"]);

        Assert.Equal(0, result.ExitCode);
        var warning = Assert.Single(result.Stderr.Split('\n'), line => line.StartsWith("warning:", StringComparison.Ordinal));
        Assert.StartsWith($"warning: cannot write prompt folder '{UserPrompts}': ", warning);
        Assert.EndsWith("; using the built-in prompts", warning);
        Assert.StartsWith(PromptVariants.GetVariant("default").Trim() + "\n\n", Assert.Single(systemMessages));
    }

    [Fact]
    public void OneShot_EditedUserCopy_ProjectOverride_AndNewVariant_ReachTheSystemMessage()
    {
        Assert.Equal(0, Run("prompt", "list").ExitCode);
        File.WriteAllText(Path.Combine(UserPrompts, "default.md"), "\nEDITED USER DEFAULT\n");
        var edited = new List<string>();
        Assert.Equal(0, RunSession(edited, ["-p", "hi"]).ExitCode);
        Assert.StartsWith("EDITED USER DEFAULT\n\n", Assert.Single(edited));

        Directory.CreateDirectory(ProjectPrompts);
        File.WriteAllText(Path.Combine(ProjectPrompts, "default.md"), "PROJECT DEFAULT");
        var overridden = new List<string>();
        Assert.Equal(0, RunSession(overridden, ["-p", "hi"]).ExitCode);
        Assert.StartsWith("PROJECT DEFAULT\n\n", Assert.Single(overridden));
        Assert.Equal("project", Source(Run("prompt", "list").Stdout, "default"));

        File.WriteAllText(Path.Combine(UserPrompts, "gpt.md"), "GPT PROMPT");
        WriteSettings(promptVariant: "gpt");
        var added = new List<string>();
        Assert.Equal(0, RunSession(added, ["-p", "hi"]).ExitCode);
        Assert.StartsWith("GPT PROMPT\n\n", Assert.Single(added));
    }

    [Fact]
    public void OneShotResume_AfterTheUserCopyIsEdited_SendsTheEditedText_AndReportsTheVariantChange()
    {
        var first = new List<string>();
        Assert.Equal(0, RunSession(first, ["-p", "hi"]).ExitCode);
        Assert.StartsWith(PromptVariants.GetVariant("default").Trim() + "\n\n", Assert.Single(first));
        File.WriteAllText(Path.Combine(UserPrompts, "default.md"), "EDITED BEFORE RESUME\n");

        var resumed = new List<string>();
        var result = RunSession(resumed, ["--resume", "-p", "again"]);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("prefix changed: variant (first request won't hit the cache)", result.Stderr);
        Assert.StartsWith("EDITED BEFORE RESUME\n\n", Assert.Single(resumed));
    }

    [Fact]
    public void UnknownVariantAtStartup_Exits2_WithOneLabelledLine_BeforeAnyMcpServerStarts()
    {
        string marker = Path.Combine(_root, "mcp-started");
        WriteSettings(promptVariant: "nosuch", marker: marker);
        var systemMessages = new List<string>();

        var oneShot = RunSession(systemMessages, ["-p", "hi"]);
        var interactive = RunSession(systemMessages, [], typedLines: ["hi"]);
        var explicitProfile = RunSession(systemMessages, ["-p", "hi", "--profile", "mock"]);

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
        var outside = RunSession(systemMessages, ["-p", "hi"]);
        Assert.Equal(2, outside.ExitCode);
        Assert.Contains("Unknown prompt variant '../x'", outside.Stderr);

        // Control: with a known variant the same settings do start the MCP server.
        WriteSettings(promptVariant: "glm", marker: marker);
        Assert.Equal(0, RunSession(systemMessages, ["-p", "hi"]).ExitCode);
        Assert.True(File.Exists(marker));
    }

    [Fact]
    public void UnknownVariantAtStartup_WithControlCharacters_PrintsTheLabelledName()
    {
        WriteSettings(promptVariant: "x\u001b]0;t\u0007\u202e");
        var systemMessages = new List<string>();

        var result = RunSession(systemMessages, ["-p", "hi"]);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains($"Unknown prompt variant 'x_]0;t__': no x_]0;t__.md in {ProjectPrompts} or {UserPrompts}, and no shipped " +
            "prompt of that name (shipped: claude, deepseek, default, glm, kimi, openai, qwen)\n", result.Stderr);
        Assert.DoesNotContain('\u001b', result.Stderr);
        Assert.DoesNotContain('\u202e', result.Stderr);
        Assert.Empty(systemMessages);
    }

    [Fact]
    public void List_PromptFolderIsARegularFile_ShowsBuiltInMissingRows_AndWarnsOnStderr()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(UserPrompts)!);
        File.WriteAllText(UserPrompts, "not a folder");

        var result = Run("prompt", "list");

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
    public void List_UnreadableProjectFolder_WarnsOnStderr_AndExits0()
    {
        if (OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(ProjectPrompts);
        File.WriteAllText(Path.Combine(ProjectPrompts, "team.md"), "TEAM");
        File.SetUnixFileMode(ProjectPrompts, UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            if (PermissionsIgnored(ProjectPrompts)) return;

            var result = Run("prompt", "list");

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
    public void UnreadableUserCopy_ShowAndEditProject_Exit1()
    {
        if (OperatingSystem.IsWindows()) return;
        Environment.SetEnvironmentVariable("EDITOR", "true");
        Assert.Equal(0, Run("prompt", "list").ExitCode);
        string glm = Path.Combine(UserPrompts, "glm.md");
        File.SetUnixFileMode(glm, UnixFileMode.None);
        if (PermissionsIgnored(glm)) return;

        var show = Run("prompt", "show", "glm");
        Assert.Equal(1, show.ExitCode);
        Assert.StartsWith($"cannot read prompt '{glm}': ", show.Stderr);
        Assert.Empty(show.RawStdout);

        var edit = Run("prompt", "edit", "glm", "--project");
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
    public void ProjectPromptFolderWithoutExecutePermission_IsAnAccessError_NotASilentFallThrough()
    {
        if (OperatingSystem.IsWindows()) return;
        Environment.SetEnvironmentVariable("EDITOR", "true");
        Assert.Equal(0, Run("prompt", "list").ExitCode);
        Directory.CreateDirectory(ProjectPrompts);
        string glm = Path.Combine(ProjectPrompts, "glm.md");
        File.WriteAllText(glm, "PROJECT GLM");
        File.SetUnixFileMode(ProjectPrompts, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        try
        {
            if (SearchPermissionIgnored(ProjectPrompts)) return;
            string denied = $"cannot read prompt '{glm}': ";

            var show = Run("prompt", "show", "glm");
            Assert.Equal(1, show.ExitCode);
            Assert.StartsWith(denied, show.Stderr);
            Assert.Single(show.Stderr.Split('\n'), line => line.Length > 0);
            Assert.Empty(show.RawStdout);
            Assert.Equal("", show.Stdout);

            // list still lists, and reports each path it cannot inspect once.
            var list = Run("prompt", "list");
            Assert.Equal(0, list.ExitCode);
            string[] warnings = list.Stderr.Split('\n').Where(line => line.Length > 0).ToArray();
            Assert.Equal(Shipped.Select(n => $"warning: cannot read prompt '{Path.Combine(ProjectPrompts, n + ".md")}': "),
                warnings.Select(w => w[..(w.IndexOf("': ", StringComparison.Ordinal) + 3)]).Order(StringComparer.Ordinal));
            Assert.Equal("user", Source(list.Stdout, "glm"));
            Assert.Equal("unedited", UserCopy(list.Stdout, "glm"));

            var editProject = Run("prompt", "edit", "glm", "--project");
            Assert.Equal(1, editProject.ExitCode);
            Assert.StartsWith(denied, editProject.Stderr);

            // The user copy is edited and reset as usual; the override note gives way to the warning.
            var edit = Run("prompt", "edit", "glm");
            Assert.Equal(0, edit.ExitCode);
            Assert.StartsWith("warning: " + denied, edit.Stderr);
            Assert.Single(edit.Stderr.Split('\n'), line => line.Length > 0);

            File.WriteAllText(Path.Combine(UserPrompts, "glm.md"), "EDITED");
            var reset = Run("prompt", "reset", "glm");
            Assert.Equal(0, reset.ExitCode);
            Assert.Equal(ShippedBytes("glm"), File.ReadAllBytes(Path.Combine(UserPrompts, "glm.md")));
            string[] resetLines = reset.Stderr.Split('\n').Where(line => line.Length > 0).ToArray();
            Assert.Equal(2, resetLines.Length);
            Assert.Equal($"reset '{Path.Combine(UserPrompts, "glm.md")}' to the shipped glm prompt", resetLines[0]);
            Assert.StartsWith("warning: " + denied, resetLines[1]);

            // A session does not start on the user copy or the built-in text: exit 2, and no request is sent.
            WriteSettings(promptVariant: "glm");
            var systemMessages = new List<string>();
            var oneShot = RunSession(systemMessages, ["-p", "hi"]);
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
    public void Reset_AManifestThatCannotBeWritten_Exits1_SayingTheCopyWasWritten_AndTheNextStartRecordsIt()
    {
        string manifest = Path.Combine(UserPrompts, PromptLibrary.ManifestFileName);
        string glm = Path.Combine(UserPrompts, "glm.md");
        Directory.CreateDirectory(manifest);
        File.WriteAllText(glm, "MY OWN GLM");

        var reset = Run("prompt", "reset", "glm");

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
        var list = Run("prompt", "list");

        Assert.Equal(0, list.ExitCode);
        Assert.Equal("", list.Stderr);
        Assert.Equal("unedited", UserCopy(list.Stdout, "glm"));
        Assert.Equal(Shipped.ToDictionary(n => n, n => PromptLibrary.Hash(ShippedBytes(n))),
            JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(manifest))!);
    }

    [Fact]
    public void List_Edit_Reset_ShowUneditedThenEditedThenUnedited_AndEveryCommandExits0()
    {
        Environment.SetEnvironmentVariable("VISUAL", Script("append.sh", "printf 'APPENDED LINE\\n' >> \"$1\""));

        var before = Run("prompt", "list");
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

        var edit = Run("prompt", "edit", "glm");
        Assert.Equal(0, edit.ExitCode);
        Assert.EndsWith("APPENDED LINE\n", File.ReadAllText(Path.Combine(UserPrompts, "glm.md")));
        Assert.DoesNotContain("note:", edit.Stderr);

        var edited = Run("prompt", "list");
        Assert.Equal(0, edited.ExitCode);
        Assert.Equal("edited", UserCopy(edited.Stdout, "glm"));
        Assert.Equal("unedited", UserCopy(edited.Stdout, "kimi"));

        var reset = Run("prompt", "reset", "glm");
        Assert.Equal(0, reset.ExitCode);
        Assert.Equal(ShippedBytes("glm"), File.ReadAllBytes(Path.Combine(UserPrompts, "glm.md")));
        Assert.Equal($"reset '{Path.Combine(UserPrompts, "glm.md")}' to the shipped glm prompt\n", reset.Stderr);

        var after = Run("prompt", "list");
        Assert.Equal(0, after.ExitCode);
        Assert.Equal("unedited", UserCopy(after.Stdout, "glm"));
    }

    [Fact]
    public void List_ShowsAddedAndDefaultChangedCopies_AndProjectOnlyPrompts()
    {
        Assert.Equal(0, Run("prompt", "list").ExitCode);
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

        var list = Run("prompt", "list");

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
    public void Show_WritesTheEffectiveBytesUnchanged_WithNoLabelling()
    {
        byte[] userBytes = [.. Encoding.UTF8.Preamble, .. Encoding.UTF8.GetBytes("USER GLM\u001b[31m\nno final newline")];
        Directory.CreateDirectory(UserPrompts);
        File.WriteAllBytes(Path.Combine(UserPrompts, "glm.md"), userBytes);

        var user = Run("prompt", "show", "GLM");
        Assert.Equal(0, user.ExitCode);
        Assert.Equal(userBytes, user.RawStdout);
        Assert.Equal("", user.Stdout);
        Assert.Equal("", user.Stderr);

        var shipped = Run("prompt", "show", "kimi");
        Assert.Equal(ShippedBytes("kimi"), shipped.RawStdout);

        Directory.CreateDirectory(ProjectPrompts);
        File.WriteAllText(Path.Combine(ProjectPrompts, "glm.md"), "PROJECT GLM");
        Assert.Equal("PROJECT GLM"u8.ToArray(), Run("prompt", "show", "glm").RawStdout);
    }

    [Theory]
    [InlineData("nosuch")]
    [InlineData("../x")]
    [InlineData(" ")]
    public void Show_UnknownOrInvalidName_Exits2_AndReadsNoFile(string name)
    {
        Directory.CreateDirectory(UserPrompts);
        File.WriteAllText(Path.Combine(UserPrompts, "..", "x.md"), "OUTSIDE");

        var result = Run("prompt", "show", name);

        Assert.Equal(2, result.ExitCode);
        Assert.Empty(result.RawStdout);
        Assert.StartsWith($"Unknown prompt variant '{name.Trim()}': ", result.Stderr);
    }

    [Fact]
    public void Edit_WithoutAnEditor_Exits2_AndAFailingEditorExits1()
    {
        var none = Run("prompt", "edit", "glm");
        Assert.Equal(2, none.ExitCode);
        Assert.Equal("set $VISUAL or $EDITOR to edit prompts\n", none.Stderr);

        Environment.SetEnvironmentVariable("VISUAL", "  ");
        Environment.SetEnvironmentVariable("EDITOR", Script("fail.sh", "exit 3"));
        var failed = Run("prompt", "edit", "glm");
        Assert.Equal(1, failed.ExitCode);
        Assert.Equal($"editor '{Path.Combine(_root, "fail.sh")}' exited with code 3\n", failed.Stderr);

        Environment.SetEnvironmentVariable("EDITOR", Path.Combine(_root, "no-such-editor"));
        var missing = Run("prompt", "edit", "glm");
        Assert.Equal(1, missing.ExitCode);
        Assert.Contains("exited with code 127", missing.Stderr);
    }

    [Fact]
    public void Edit_AnEditorThatCannotStart_Exits1_WithOneLine()
    {
        string editor = Script("never-runs.sh", "exit 0");
        Environment.SetEnvironmentVariable("VISUAL", editor);
        string originalShell = ExternalEditor.ShellPath;
        ExternalEditor.ShellPath = Path.Combine(_root, "no-such-shell");
        ProgramHarness.Result result;
        try
        {
            result = Run("prompt", "edit", "glm");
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
    public void Edit_PassesThePathAsOneArgument_AndANewNameStartsEmpty()
    {
        string argumentsFile = Path.Combine(_root, "arguments.txt");
        Environment.SetEnvironmentVariable("VISUAL", Script("record.sh", $"printf '%s\\n' \"$#\" \"$@\" > '{argumentsFile}'") + " --wait");

        var result = Run("prompt", "edit", "brand-new");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(["2", "--wait", Path.Combine(UserPrompts, "brand-new.md")], File.ReadAllLines(argumentsFile));
        Assert.Empty(File.ReadAllBytes(Path.Combine(UserPrompts, "brand-new.md")));
        Assert.Equal("added", UserCopy(Run("prompt", "list").Stdout, "brand-new"));
    }

    [Fact]
    public void EditProject_CreatesTheProjectCopyFromTheEffectiveText_AndEditingTheUserCopyNotesTheOverride()
    {
        Environment.SetEnvironmentVariable("EDITOR", "true");
        Assert.Equal(0, Run("prompt", "list").ExitCode);
        File.WriteAllText(Path.Combine(UserPrompts, "glm.md"), "USER GLM\n");

        var project = Run("prompt", "edit", "glm", "--project");

        Assert.Equal(0, project.ExitCode);
        Assert.Equal("USER GLM\n", File.ReadAllText(Path.Combine(ProjectPrompts, "glm.md")));
        Assert.DoesNotContain("note:", project.Stderr);
        Assert.Equal("project", Source(Run("prompt", "list").Stdout, "glm"));

        var user = Run("prompt", "edit", "glm");
        Assert.Equal(0, user.ExitCode);
        Assert.Equal($"note: {Path.Combine(ProjectPrompts, "glm.md")} overrides this prompt in this project\n", user.Stderr);

        var reset = Run("prompt", "reset", "glm");
        Assert.Equal(0, reset.ExitCode);
        Assert.Contains($"note: {Path.Combine(ProjectPrompts, "glm.md")} overrides this prompt in this project", reset.Stderr);
        Assert.Equal("USER GLM\n", File.ReadAllText(Path.Combine(ProjectPrompts, "glm.md")));
    }

    [Fact]
    public void Reset_ANameThatIsNotShipped_Exits2()
    {
        var result = Run("prompt", "reset", "gpt");

        Assert.Equal(2, result.ExitCode);
        Assert.Equal("'gpt' is not a shipped prompt; shipped: claude, deepseek, default, glm, kimi, openai, qwen\n", result.Stderr);
    }

    [Fact]
    public void Reset_AFolderThatCannotBeWritten_Exits1()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(UserPrompts)!);
        File.WriteAllText(UserPrompts, "not a folder");

        var result = Run("prompt", "reset", "glm");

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
    public void UsageErrors_Exit2(params string[] args)
    {
        Environment.SetEnvironmentVariable("EDITOR", "true");

        var result = Run(args);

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
    public void HelpVersionAndProfileListing_DoNotSeed(params string[] args)
    {
        Assert.Equal(0, Run(args).ExitCode);
        Assert.False(Directory.Exists(UserPrompts));
    }
}
