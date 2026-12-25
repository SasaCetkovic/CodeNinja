using System.Text;
using System.Text.Json;

namespace CodeNinja.Config;

// File order determines which profile is tried first when none is selected.
// See docs/model-profiles.md for the tuning evidence and context window sources.
public static class DefaultProfiles
{
    private const string _ResourceName = "CodeNinja.Config.DefaultProfiles.json";

    public static IReadOnlyList<Profile> Load()
    {
        return SettingsLoader.ParseSettingsText(_ResourceName, Text()).Profiles ?? [];
    }

    public static string Json()
    {
        return JsonSerializer.Serialize(new Settings(Profiles: [.. Load()]), SettingsJsonContext.Write.Settings) + "\n";
    }

    private static string Text()
    {
        using var stream = typeof(DefaultProfiles).Assembly.GetManifestResourceStream(_ResourceName)!;
        using var reader = new StreamReader(stream, Encoding.UTF8);

        return reader.ReadToEnd();
    }
}
