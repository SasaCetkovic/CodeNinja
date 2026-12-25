using System.Text;
using System.Text.Json;

namespace CodeNinja.Config;

public static class DefaultProviders
{
    private const string _ResourceName = "CodeNinja.Config.DefaultProviders.json";

    public static Dictionary<string, ProviderDefinition> Load()
    {
        return SettingsLoader.ParseSettingsText(_ResourceName, Text()).Providers ?? new Dictionary<string, ProviderDefinition>(StringComparer.Ordinal);
    }

    public static string Json()
    {
        return JsonSerializer.Serialize(new Settings(Providers: Load()), SettingsJsonContext.Write.Settings) + "\n";
    }

    private static string Text()
    {
        using var stream = typeof(DefaultProviders).Assembly.GetManifestResourceStream(_ResourceName)!;
        using var reader = new StreamReader(stream, Encoding.UTF8);

        return reader.ReadToEnd();
    }
}
