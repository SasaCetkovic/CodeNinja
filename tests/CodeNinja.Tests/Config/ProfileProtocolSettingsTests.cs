using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Providers;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Config;

// profiles.<name>.protocol is a closed choice at settings load: chat-completions, responses or anthropic in any case,
// or a blank value, which means chat-completions. Every other value, padded ones included, is a settings error.
public class ProfileProtocolSettingsTests
{
    private const string AcceptedValues = "protocol must be 'chat-completions', 'responses' or 'anthropic'";

    private static string WriteTemp(string json)
    {
        string file = Path.GetTempFileName();
        File.WriteAllText(file, json);
        return file;
    }

    private static Profile LoadSub(string protocolField)
    {
        string file = WriteTemp($$"""
            { "profiles": { "sub": { "modelId": "m", "provider": { "endpoint": "https://p.example.com/v1", "apiKey": "k" }{{protocolField}} } } }
            """);
        try
        {
            return SettingsLoader.LoadAndValidateSettingsFile(file).Profiles!["sub"];
        }
        finally
        {
            File.Delete(file);
        }
    }

    // The client Repl.CreateDefaultClient picks for profile; nothing is sent.
    private static Type ClientTypeOf(Profile profile)
    {
        using IChatClient client = Repl.CreateDefaultClient(profile, new HashSet<string>(StringComparer.Ordinal));
        return client.GetType();
    }

    [Theory]
    [InlineData("chat-completions", typeof(ChatCompletionsClient))]
    [InlineData("Chat-Completions", typeof(ChatCompletionsClient))]
    [InlineData("CHAT-COMPLETIONS", typeof(ChatCompletionsClient))]
    [InlineData("responses", typeof(ResponsesClient))]
    [InlineData("Responses", typeof(ResponsesClient))]
    [InlineData("RESPONSES", typeof(ResponsesClient))]
    [InlineData("anthropic", typeof(AnthropicMessagesClient))]
    [InlineData("Anthropic", typeof(AnthropicMessagesClient))]
    [InlineData("ANTHROPIC", typeof(AnthropicMessagesClient))]
    public void AcceptedProtocol_Loads_AsWritten_AndPicksItsClient(string protocol, Type expectedClient)
    {
        var profile = LoadSub($$""", "protocol": "{{protocol}}" """);

        Assert.Equal(protocol, profile.Protocol);
        Assert.Equal(expectedClient, ClientTypeOf(profile));
    }

    [Theory]
    [InlineData("")]
    [InlineData(""", "protocol": "" """)]
    [InlineData(""", "protocol": "  " """)]
    [InlineData(""", "protocol": "\t" """)]
    public void MissingOrBlankProtocol_Loads_AndRunsOnChatCompletions(string protocolField)
    {
        var profile = LoadSub(protocolField);

        Assert.Equal(typeof(ChatCompletionsClient), ClientTypeOf(profile));
    }

    [Fact]
    public void MissingProtocol_IsChatCompletions()
    {
        Assert.Equal(Profile.ChatCompletionsProtocol, LoadSub("").Protocol);
    }

    [Fact]
    public void Protocols_AreChatCompletionsResponsesAndAnthropic()
    {
        Assert.Equal(new[] { "chat-completions", "responses", "anthropic" }, Profile.Protocols);
    }

    [Theory]
    // Unknown values, aliases of the three included.
    [InlineData("anthropic-messages")]
    [InlineData("openai")]
    [InlineData("chat")]
    [InlineData("messages")]
    [InlineData("chat_completions")]
    // Padded values: nothing is trimmed.
    [InlineData("responses ")]
    [InlineData(" anthropic")]
    [InlineData("  chat-completions  ")]
    public void UnknownOrPaddedProtocol_ThrowsNamingFileKeyAndTheAcceptedValues(string protocol)
    {
        string file = WriteTemp($$"""{ "profiles": { "sub": { "modelId": "m", "protocol": "{{protocol}}" } } }""");
        try
        {
            var ex = Assert.Throws<SettingsValidationException>(() => SettingsLoader.LoadAndValidateSettingsFile(file));
            Assert.Equal("profiles.sub.protocol", ex.Key);
            Assert.Equal(file, ex.FilePath);
            Assert.Contains(file, ex.Message);
            Assert.Equal($"'{protocol}' is not supported; {AcceptedValues}", ex.Reason);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Theory]
    [InlineData("1")]
    [InlineData("true")]
    [InlineData("null")]
    [InlineData("""["responses"]""")]
    [InlineData("""{ "name": "responses" }""")]
    public void NonStringProtocol_ThrowsNamingKey(string value)
    {
        string file = WriteTemp($$"""{ "profiles": { "sub": { "modelId": "m", "protocol": {{value}} } } }""");
        try
        {
            var ex = Assert.Throws<SettingsValidationException>(() => SettingsLoader.LoadAndValidateSettingsFile(file));
            Assert.Equal("profiles.sub.protocol", ex.Key);
        }
        finally
        {
            File.Delete(file);
        }
    }

    // A control or format character in the value is labelled in the message, like every settings text.
    [Fact]
    public void UnknownProtocol_WithAFormatCharacter_IsLabelledInTheMessage()
    {
        // File text: \u202e is a JSON escape for RLO.
        string file = WriteTemp("""{ "profiles": { "sub": { "protocol": "chat\u202e" } } }""");
        try
        {
            var ex = Assert.Throws<SettingsValidationException>(() => SettingsLoader.LoadAndValidateSettingsFile(file));
            Assert.Equal($"'chat_' is not supported; {AcceptedValues}", ex.Reason);
            Assert.DoesNotContain("\u202e", ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(file);
        }
    }

    // The user, project and local files are each validated, and the error names the file that holds the value.
    [Theory]
    [InlineData("user")]
    [InlineData("project")]
    [InlineData("local")]
    public void UnknownProtocol_InAnyLayer_NamesThatFile(string layer)
    {
        var root = Directory.CreateTempSubdirectory("cn-protocol-settings-").FullName;
        var project = Path.Combine(root, "project");
        var xdg = Path.Combine(root, "xdg");
        var home = Path.Combine(root, "home");
        Directory.CreateDirectory(Path.Combine(project, ".codeninja"));
        Directory.CreateDirectory(Path.Combine(xdg, "codeninja"));
        Directory.CreateDirectory(home);
        var files = new Dictionary<string, string>
        {
            ["user"] = Path.Combine(xdg, "codeninja", "settings.json"),
            ["project"] = Path.Combine(project, ".codeninja", "settings.json"),
            ["local"] = Path.Combine(project, ".codeninja", "settings.local.json")
        };
        try
        {
            foreach (var (name, path) in files)
            {
                string protocol = name == layer ? "anthropic-messages" : "responses";
                File.WriteAllText(path, $$"""{ "profiles": { "{{name}}": { "modelId": "m", "protocol": "{{protocol}}" } } }""");
            }

            var ex = Assert.Throws<SettingsValidationException>(() => SettingsLoader.Load(project, null, xdg, userHomeOverride: home));

            Assert.Equal(files[layer], ex.FilePath);
            Assert.Equal($"profiles.{layer}.protocol", ex.Key);
            Assert.Equal($"'anthropic-messages' is not supported; {AcceptedValues}", ex.Reason);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
