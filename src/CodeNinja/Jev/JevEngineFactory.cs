using CodeNinja.Decisions;

namespace CodeNinja.Jev;

// The runner enforces jev.timeout and must use the same clock for backoff as the client uses for Retry-After.
public sealed class JevEngineFactory(HttpClient httpClient, TimeProvider time) : IDecisionEngineFactory
{
    private const string _PreviewModel = "jev-preview";
    private const string _LatestModel = "jev-latest";
    private const string _DefaultApiKey = "${TYPESAFE_API_KEY}";

    public IDecisionEngine? Create(Settings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var jev = settings.Jev ?? new JevSettings();
        var apiKey = jev.Enabled == true ? ResolveApiKey(jev) : null;

        return string.IsNullOrWhiteSpace(apiKey) ? null : new JevClient(httpClient, apiKey, ResolveModel(jev), time: time);
    }

    private static string ResolveModel(JevSettings? settings)
    {
        if (settings?.Preview == true)
        {
            return _PreviewModel;
        }

        return string.IsNullOrWhiteSpace(settings?.Model) ? _LatestModel : settings.Model.Trim();
    }

    private static string? ResolveApiKey(JevSettings settings)
    {
        try
        {
            return ProfileResolver.ExpandEnv(settings.ApiKey ?? _DefaultApiKey);
        }
        catch (UnsetEnvironmentVariableException)
        {
            return null;
        }
    }
}
