namespace CodeNinja.Config;

/// <summary>
///     The providers a profile's <c>provider</c> names: the built-in API providers, whose defaults (protocol, endpoint, key
///     reference, sign-in) fill what a profile leaves unset, and the harness CLIs that run a sub-agent non-interactively.
///     Provider names match exactly. Any other name is a custom provider, which needs an <c>endpoint</c>. The harness names
///     are spelled here, since Config may not reference Agents.
/// </summary>
public static class KnownProviders
{
    public const string Zhipu = "zhipu";
    public const string DeepSeek = "deepseek";
    public const string Moonshot = "moonshot";
    public const string DashScope = "dashscope";
    public const string Fireworks = "fireworks";
    public const string Anthropic = "anthropic";

    /// <summary>The ChatGPT subscription: the Responses protocol signed with the ChatGPT sign-in (<c>codeninja login chatgpt</c>).</summary>
    public const string ChatGpt = "chatgpt";

    public const string Claude = "claude";
    public const string Agy = "agy";
    public const string Codex = "codex";
    public const string Opencode = "opencode";

    /// <summary>The built-in API providers, in table order.</summary>
    public static IReadOnlyList<ApiProvider> Api { get; } =
    [
        new(Zhipu, Profile.ChatCompletionsProtocol, "https://open.bigmodel.cn/api/paas/v4/", "${ZHIPU_API_KEY}"),
        new(DeepSeek, Profile.ChatCompletionsProtocol, "https://api.deepseek.com/v1", "${DEEPSEEK_API_KEY}"),
        new(Moonshot, Profile.ChatCompletionsProtocol, "https://api.moonshot.cn/v1", "${MOONSHOT_API_KEY}"),
        new(DashScope, Profile.ChatCompletionsProtocol, "https://dashscope.aliyuncs.com/compatible-mode/v1", "${DASHSCOPE_API_KEY}"),
        new(Fireworks, Profile.ChatCompletionsProtocol, "https://api.fireworks.ai/inference/v1", "${FIREWORKS_API_KEY}"),

        // No endpoint: the Anthropic client posts to ANTHROPIC_BASE_URL when it is set, else https://api.anthropic.com.
        new(Anthropic, Profile.AnthropicProtocol, null, "${ANTHROPIC_API_KEY}"),

        // The endpoint the Codex CLI uses; the Responses client appends /responses. No key: the sign-in replaces it.
        new(ChatGpt, Profile.ResponsesProtocol, "https://chatgpt.com/backend-api/codex", null)
    ];

    /// <summary>
    ///     The harness providers: agent CLIs that run a <c>sub</c> profile's child non-interactively, with their own tools,
    ///     models and sign-in.
    /// </summary>
    public static IReadOnlyList<string> Harnesses { get; } = [Claude, Agy, Codex, Opencode];

    /// <summary>The built-in API provider named <paramref name="name" />, matched exactly; null for any other name.</summary>
    public static ApiProvider? FindApi(string? name)
    {
        return Api.FirstOrDefault(provider => provider.Name == name);
    }

    /// <summary>Whether <paramref name="name" /> names a harness CLI, matched exactly.</summary>
    public static bool IsHarness(string? name)
    {
        return name is not null && Harnesses.Contains(name, StringComparer.Ordinal);
    }

    /// <summary>Whether <paramref name="name" /> names a built-in API provider or a harness, matched exactly.</summary>
    public static bool IsKnown(string? name)
    {
        return FindApi(name) is not null || IsHarness(name);
    }

    /// <summary>
    ///     One built-in API provider's defaults: its protocol, its endpoint (null for the client's own default) and its key
    ///     reference (null when it signs in instead).
    /// </summary>
    public sealed record ApiProvider(string Name, string Protocol, string? Endpoint, string? ApiKey)
    {
        /// <summary>Whether its requests are signed with the ChatGPT sign-in rather than a key.</summary>
        public bool UsesChatGptSignIn => Name == ChatGpt;
    }
}
