using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Providers;
using CodeNinja.Skills;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// A <c>sub</c> profile never runs a root session from the REPL: <c>/profile</c> onto one prints one error line and keeps
/// the session on its profile, and the <c>/profile</c> suggestions and the available-profiles list offer only <c>main</c>
/// profiles. No request leaves the process: the provider is a scripted HTTP handler.
/// </summary>
public sealed class ReplSubProfileTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-repl-sub-profile-").FullName;
    private readonly StringWriter _stdout = new();
    private readonly StringWriter _stderr = new();

    private string Project => Path.Combine(_root, "project");
    private string Sessions => Path.Combine(_root, "sessions");

    public ReplSubProfileTests() => Directory.CreateDirectory(Project);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static Settings CreateSettings() => new(
        DefaultProfile: "p",
        Profiles: [
            new("p", Provider: "acme", Model: "main-model", Endpoint: "https://p.example.com", ApiKey: "k", PromptVariant: "glm"),
            new("s", Type: "sub", Provider: "acme", Model: "sub-model", Endpoint: "https://s.example.com", ApiKey: "k", PromptVariant: "glm"),
            new("q", Provider: "acme", Model: "other-model", Endpoint: "https://q.example.com", ApiKey: "k", PromptVariant: "glm")
        ],
        Tools: new ToolSettings(MaxIterations: 5),
        // Hermetic: an empty key keeps Jev offline even when TYPESAFE_API_KEY is set.
        Jev: new JevSettings(ApiKey: ""));

    private static string Content(string text) =>
        JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = text } } } }, TestJson.Options);

    private async Task<(int ExitCode, ReplDiffTests.ScriptedHandler Handler)> RunAsync(string input)
    {
        var settings = CreateSettings();
        var handler = new ReplDiffTests.ScriptedHandler([Content("answer")]);
        await using var repl = await TestRepl.CreateAsync(Project, settings, settings.ProfileNamed("p"),
            new ConsoleTerminal(new StringReader(input), _stdout, _stderr, width: 200),
            new ReplOptions { ClientFactory = p => new ChatCompletionsClient(new HttpClient(handler), p), SessionFolder = Sessions,
                ProfileName = "p", UserHomeOverride = Path.Combine(_root, "home"), XdgConfigHomeOverride = Path.Combine(_root, "config") });
        return (await repl.RunAsync(), handler);
    }

    private static string[] Lines(StringWriter writer) => writer.ToString().Split('\n').Select(l => l.TrimEnd('\r')).ToArray();

    [Fact]
    public async Task ProfileCommand_OntoASubProfile_PrintsTheRefusal_AndTheSessionStaysOnItsProfile()
    {
        var (exitCode, handler) = await RunAsync("/profile S\n/profile\nhi\n/exit\n");

        Assert.Equal(0, exitCode);
        Assert.Single(Lines(_stderr), l => l.EndsWith("profile 's' has type 'sub' and only runs sub-agents", StringComparison.Ordinal));
        Assert.DoesNotContain("Switched to profile", _stdout.ToString());
        Assert.Contains("Current profile: p (main-model)", _stdout.ToString());
        using var request = JsonDocument.Parse(Assert.Single(handler.Bodies));
        Assert.Equal("main-model", request.RootElement.GetProperty("model").GetString());
    }

    [Fact]
    public async Task AvailableProfiles_AfterAnUnknownName_ListOnlyMainProfiles()
    {
        var (exitCode, _) = await RunAsync("/profile nosuch\n/exit\n");

        Assert.Equal(0, exitCode);
        string[] stdout = Lines(_stdout);
        int start = Array.FindIndex(stdout, l => l.EndsWith("Available profiles:", StringComparison.Ordinal));
        Assert.True(start >= 0, _stdout.ToString());
        Assert.Equal(["  - p", "  - q"], stdout[(start + 1)..].TakeWhile(l => l.StartsWith("  - ", StringComparison.Ordinal)));
    }

    [Fact]
    public void ProfileSuggestions_OfferOnlyMainProfiles()
    {
        var source = new ReplSuggestions(Project, CreateSettings(), () => SkillCatalog.Empty, _ => true, Sessions, () => null,
            new SensitiveFiles(Project), _ => Task.FromResult(new List<string>()));
        source.BeginPrompt();

        var list = source.Suggest("/profile ", "/profile ".Length);

        Assert.Equal(["p", "q"], list!.Items.Select(i => i.Item));
        Assert.Equal("main-model", list.Items[0].Description);
    }
}
