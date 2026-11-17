using System.Text;
using System.Text.Json;

namespace CodeNinja.Config;

/// <summary>
///     The shipped provider definitions: the embedded <c>DefaultProviders.json</c>, a settings file that holds only a
///     <c>providers</c> map (<c>zhipu</c>, <c>deepseek</c>, <c>moonshot</c>, <c>dashscope</c>, <c>fireworks</c>,
///     <c>anthropic</c> and <c>chatgpt</c>). They are the defaults layer of <c>providers</c> (<see cref="DefaultSettings" />),
///     so every settings file resolves the shipped profiles through them; unlike the shipped profiles, they are never
///     seeded into the user settings file. <c>codeninja providers defaults</c> prints them.
/// </summary>
public static class DefaultProviders
{
    private const string _ResourceName = "CodeNinja.Config.DefaultProviders.json";

    /// <summary>The shipped definitions, read through the settings validator, by name (matched exactly).</summary>
    /// <exception cref="SettingsValidationException">The embedded file is not valid settings (a build defect).</exception>
    public static Dictionary<string, ProviderDefinition> Load()
    {
        return SettingsLoader.ParseSettingsText(_ResourceName, Text()).Providers ?? new Dictionary<string, ProviderDefinition>(StringComparer.Ordinal);
    }

    /// <summary>What <c>codeninja providers defaults</c> prints: <c>{"providers":{…}}</c>, 2-space indented, with a trailing newline.</summary>
    public static string Json()
    {
        return JsonSerializer.Serialize(new Settings(Providers: Load()), DefaultProfiles.WriteOptions.GetTypeInfo<Settings>()) + "\n";
    }

    /// <summary>The embedded file's text.</summary>
    private static string Text()
    {
        using var stream = typeof(DefaultProviders).Assembly.GetManifestResourceStream(_ResourceName)!;
        using var reader = new StreamReader(stream, Encoding.UTF8);

        return reader.ReadToEnd();
    }
}
