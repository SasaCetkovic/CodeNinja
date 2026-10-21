using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Providers;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Config;

// providers.<name>.protocol is a closed choice at settings load: chat-completions, responses or anthropic in any case.
// An accepted value loads as written and picks its client.
public class ProfileProtocolSettingsTests
{
    private static string WriteTemp(string json)
    {
        string file = Path.GetTempFileName();
        File.WriteAllText(file, json);
        return file;
    }

    private static Profile LoadSub(string protocolField)
    {
        string file = WriteTemp($$"""
            { "providers": { "custom": { "endpoint": "https://p.example.com/v1", "apiKey": "k"{{protocolField}} } },
              "profiles": [ { "name": "sub", "type": "main", "provider": "custom", "model": "m" } ] }
            """);
        try
        {
            var settings = SettingsLoader.LoadAndValidateSettingsFile(file);
            return ProfileResolver.ResolveProfile(settings, "sub");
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
}
