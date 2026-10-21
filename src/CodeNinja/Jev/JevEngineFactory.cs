using CodeNinja.Decisions;

namespace CodeNinja.Jev;

/// <summary>
///     Makes the <see cref="JevClient" /> resolved settings call for: when <c>jev.enabled</c> is <c>true</c>, expands
///     <c>jev.apiKey</c> (default <c>${TYPESAFE_API_KEY}</c>) and picks the model. When Jev is not enabled no key is read and
///     there is no engine; with no usable key there is none either, and every decision falls back.
/// </summary>
/// <param name="httpClient">
///     The client every Jev request goes through, which the caller owns; each request bounds itself with the runner's
///     <c>jev.timeout</c>, so it needs no timeout of its own.
/// </param>
/// <param name="time">The clock a <c>Retry-After</c> date is measured on, the same the runner measures the backoff on.</param>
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

    /// <summary><c>jev.preview: true</c> selects <c>jev-preview</c>; otherwise <c>jev.model</c>, or <c>jev-latest</c> when blank.</summary>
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
