using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodeNinja.Config;

/// <summary>
///     The shipped profiles: the embedded <c>DefaultProfiles.json</c>, a settings file that holds only a <c>profiles</c>
///     array. They are data, not code: <see cref="UserSettingsFile.Seed" /> writes them into a new user settings file, and
///     <c>codeninja profiles defaults</c> prints them. No settings layer reads them otherwise, so a user file without
///     <c>profiles</c> has none. The vendor profiles (GLM-5.3, DeepSeek-V4.1-Flash, Kimi K3, Qwen3.8) come first, in the
///     order a start without a chosen profile tries them, then the Fireworks profiles of the same models, the ChatGPT
///     subscription profile and the Claude profiles, all <c>main</c>; last come the <c>sub</c> harness profiles
///     <c>claude</c>, <c>agy</c>, <c>codex</c> and <c>opencode</c>, each on the provider of its name with the CLI's own
///     model. Tuning evidence, provider findings and the sources of each <c>contextWindow</c>: <c>docs/model-profiles.md</c>.
/// </summary>
public static class DefaultProfiles
{
    private const string _ResourceName = "CodeNinja.Config.DefaultProfiles.json";

    /// <summary>How the shipped profiles are written: camelCase JSON, 2-space indent, unset keys left out.</summary>
    internal static readonly JsonSerializerOptions WriteOptions = new()
    {
        TypeInfoResolver = SettingsJsonContext.Resolver,
        WriteIndented = true,
        IndentSize = 2,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>The shipped profiles, read through the settings validator, in file order.</summary>
    /// <exception cref="SettingsValidationException">The embedded file is not valid settings (a build defect).</exception>
    public static IReadOnlyList<Profile> Load()
    {
        return SettingsLoader.ParseSettingsText(_ResourceName, Text()).Profiles ?? [];
    }

    /// <summary>
    ///     What <c>codeninja profiles defaults</c> prints: <c>{"profiles":[…]}</c> as <see cref="UserSettingsFile.Seed" />
    ///     writes the array, with a trailing newline.
    /// </summary>
    public static string Json()
    {
        return JsonSerializer.Serialize(new Settings(Profiles: [.. Load()]), WriteOptions.GetTypeInfo<Settings>()) + "\n";
    }

    /// <summary>The embedded file's text.</summary>
    private static string Text()
    {
        using var stream = typeof(DefaultProfiles).Assembly.GetManifestResourceStream(_ResourceName)!;
        using var reader = new StreamReader(stream, Encoding.UTF8);

        return reader.ReadToEnd();
    }
}
