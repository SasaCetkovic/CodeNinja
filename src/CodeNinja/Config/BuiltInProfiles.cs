namespace CodeNinja.Config;

/// <summary>
/// Ships built-in model profiles for GLM-5.3, DeepSeek-V4.1-Flash, Kimi K3, and Qwen3.8 (FR4, CAP-4, AD-4).
/// A profile is a model plus a provider: each model has a vendor (first-party) profile and a Fireworks profile.
/// Model-level tuning (sampling, <c>reasoningEffort</c>, prompt variant, <c>editFormat</c>) is defined once per model in
/// the vendor profile and shared by the Fireworks profile, which sets only the provider-level fields (endpoint, key,
/// model id, extras). Tuning evidence and provider findings: <c>docs/model-profiles.md</c>.
/// </summary>
public static class BuiltInProfiles
{
    public const string Glm53 = "GLM-5.3";
    public const string DeepSeekV41Flash = "DeepSeek-V4.1-Flash";
    public const string KimiK3 = "Kimi K3";
    public const string Qwen38 = "Qwen3.8";

    public const string FireworksGlm53 = "fireworks/glm-5.3";
    public const string FireworksDeepSeekV41Flash = "fireworks/deepseek-v4.1-flash";
    public const string FireworksKimiK3 = "fireworks/kimi-k3";
    public const string FireworksQwen38 = "fireworks/qwen3.8";

    public const string FireworksEndpoint = "https://api.fireworks.ai/inference/v1";
    public const string FireworksApiKey = "${FIREWORKS_API_KEY}";

    public static Dictionary<string, Profile> GetBuiltInProfiles()
    {
        var profiles = new Dictionary<string, Profile>(StringComparer.OrdinalIgnoreCase)
        {
            [Glm53] = new Profile(
                ModelId: "glm-5.3",
                Provider: new ProviderSettings(
                    Endpoint: "https://open.bigmodel.cn/api/paas/v4/",
                    ApiKey: "${ZHIPU_API_KEY}"
                ),
                Protocol: "chat-completions",
                Sampling: new SamplingSettings(Temperature: 1.0),
                ReasoningEffort: "high",
                PromptVariant: "glm",
                EditFormat: EditFormats.SearchReplace,
                Extras: new Dictionary<string, object?>
                {
                    ["preserve_thinking"] = true
                }
            ),
            [DeepSeekV41Flash] = new Profile(
                ModelId: "deepseek-flash",
                Provider: new ProviderSettings(
                    Endpoint: "https://api.deepseek.com/v1",
                    ApiKey: "${DEEPSEEK_API_KEY}"
                ),
                Protocol: "chat-completions",
                Sampling: new SamplingSettings(Temperature: 1.0),
                // The model's chat template accepts only low/high/xhigh/max ("medium" is rejected by third-party stacks).
                ReasoningEffort: "high",
                PromptVariant: "deepseek",
                EditFormat: EditFormats.SearchReplace,
                Extras: new Dictionary<string, object?>
                {
                    ["preserve_thinking"] = true
                }
            ),
            [KimiK3] = new Profile(
                ModelId: "kimi-k3",
                Provider: new ProviderSettings(
                    Endpoint: "https://api.moonshot.cn/v1",
                    ApiKey: "${MOONSHOT_API_KEY}"
                ),
                Protocol: "chat-completions",
                // Moonshot rejects any other top_p for kimi-k3 (HTTP 400 "only 0.95 is allowed for this model").
                Sampling: new SamplingSettings(Temperature: 1.0, TopP: 0.95),
                ReasoningEffort: "high",
                PromptVariant: "kimi",
                EditFormat: EditFormats.SearchReplace,
                Extras: new Dictionary<string, object?>
                {
                    ["preserve_thinking"] = true
                }
            ),
            [Qwen38] = new Profile(
                ModelId: "qwen3.8",
                Provider: new ProviderSettings(
                    Endpoint: "https://dashscope.aliyuncs.com/compatible-mode/v1",
                    ApiKey: "${DASHSCOPE_API_KEY}"
                ),
                Protocol: "chat-completions",
                Sampling: new SamplingSettings(Temperature: 1.0, TopP: 0.95, TopK: 20),
                ReasoningEffort: "high",
                PromptVariant: "qwen",
                EditFormat: EditFormats.SearchReplace,
                Extras: new Dictionary<string, object?>
                {
                    ["preserve_thinking"] = true,
                    ["top_k"] = 20
                }
            )
        };

        // Fireworks serves all four models and accepts replayed reasoning_content, but rejects preserve_thinking
        // (HTTP 400 "Extra inputs are not permitted"), so its profiles carry the vendor extras without it.
        profiles[FireworksGlm53] = OnFireworks(profiles[Glm53], "accounts/fireworks/models/glm-5p3");
        profiles[FireworksDeepSeekV41Flash] = OnFireworks(profiles[DeepSeekV41Flash], "accounts/fireworks/models/deepseek-v4p1-flash");
        profiles[FireworksKimiK3] = OnFireworks(profiles[KimiK3], "accounts/fireworks/models/kimi-k3");
        profiles[FireworksQwen38] = OnFireworks(profiles[Qwen38], "accounts/fireworks/models/qwen3p8-2p4t-a95b");

        // Add standard kebab-case aliases
        profiles["glm-5.3"] = profiles[Glm53];
        profiles["deepseek-v4.1-flash"] = profiles[DeepSeekV41Flash];
        profiles["deepseek-flash"] = profiles[DeepSeekV41Flash];
        profiles["kimi-k3"] = profiles[KimiK3];
        profiles["qwen3.8"] = profiles[Qwen38];

        return profiles;
    }

    /// <summary>
    /// The Fireworks profile of a model: the vendor profile's model-level tuning with the Fireworks endpoint, key,
    /// model id and the vendor extras minus <c>preserve_thinking</c>.
    /// </summary>
    private static Profile OnFireworks(Profile vendor, string modelId)
    {
        var extras = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in vendor.Extras ?? [])
        {
            if (!string.Equals(key, "preserve_thinking", StringComparison.OrdinalIgnoreCase))
            {
                extras[key] = value;
            }
        }

        return vendor with
        {
            ModelId = modelId,
            Provider = new ProviderSettings(Endpoint: FireworksEndpoint, ApiKey: FireworksApiKey),
            Extras = extras
        };
    }

    public static Settings GetDefaultSettings()
    {
        return new Settings(
            DefaultProfile: Glm53,
            Profiles: GetBuiltInProfiles(),
            Tools: new ToolSettings(),
            Hooks: new HookSettings(),
            Jev: new JevSettings(),
            Search: new SearchSettings(),
            Claude: new ClaudeSettings(),
            CodeIntel: new CodeIntelSettings()
        );
    }
}
