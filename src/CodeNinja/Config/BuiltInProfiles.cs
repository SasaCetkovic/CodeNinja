namespace CodeNinja.Config;

/// <summary>
/// Ships built-in model profiles for GLM-5.3, DeepSeek-V4.1-Flash, Kimi K3, and Qwen3.8 (FR4, CAP-4, AD-4).
/// A profile is a model plus a provider: each model has a vendor (first-party) profile and a Fireworks profile.
/// Model-level tuning (sampling, <c>reasoningEffort</c>, prompt variant, <c>editFormat</c>) is defined once per model in
/// the vendor profile and shared by the Fireworks profile, which sets only the provider-level fields (endpoint, key,
/// model id, extras, context window). Tuning evidence and provider findings: <c>docs/model-profiles.md</c>.
/// Each profile's <c>contextWindow</c> comes from its provider's documentation (sources in <c>docs/model-profiles.md</c>,
/// checked 2026-10-04) and is set here only, never in other code. It is provider-level because Fireworks serves some
/// models with a different window than their vendor. A window a provider gives as "1M" is 1,000,000 tokens, the lower
/// reading.
/// It also ships one ChatGPT subscription profile, <see cref="ChatGptGpt61Sol"/> (FR32): the Responses protocol signed
/// with the ChatGPT sign-in (<c>codeninja login chatgpt</c>) instead of an API key, with the <c>openai</c> prompt
/// variant.
/// Every built-in profile sets <c>loopLimit</c> 3 (NFR22), here only, never in other code; the Fireworks profiles inherit
/// it from their vendor profile.
/// Every built-in profile is optional: its key (or sign-in) is needed only when it is used. The built-in settings choose
/// no <c>defaultProfile</c>, so a start without <c>--profile</c> or <c>defaultProfile</c> can be told apart; such a start
/// uses <see cref="DefaultName"/> when it is usable, else the first usable of <see cref="StartCandidates"/>
/// (<see cref="StartProfileChooser"/>).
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

    public const string ChatGptGpt61Sol = "chatgpt/gpt-6.1-sol";

    /// <summary>The profile a start without a chosen profile uses when it is usable.</summary>
    public const string DefaultName = Glm53;

    /// <summary>
    /// The profiles a start without a chosen profile tries, in order: <see cref="DefaultName"/> first, then each vendor
    /// profile, each Fireworks profile and the ChatGPT profile. Aliases are not candidates.
    /// </summary>
    public static IReadOnlyList<string> StartCandidates { get; } =
    [
        Glm53, DeepSeekV41Flash, KimiK3, Qwen38,
        FireworksGlm53, FireworksDeepSeekV41Flash, FireworksKimiK3, FireworksQwen38,
        ChatGptGpt61Sol
    ];

    /// <summary>The ChatGPT subscription endpoint the Codex CLI uses; the Responses client appends <c>/responses</c>.</summary>
    public const string ChatGptEndpoint = "https://chatgpt.com/backend-api/codex";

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
                },
                // Zhipu GLM-5.3 documentation: "1M".
                ContextWindow: 1_000_000,
                LoopLimit: 3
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
                },
                // DeepSeek pricing page, deepseek-flash: "1M".
                ContextWindow: 1_000_000,
                LoopLimit: 3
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
                },
                // Moonshot GET /v1/models: context_length of kimi-k3.
                ContextWindow: 1_048_576,
                LoopLimit: 3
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
                },
                // Model Studio, Qwen3.8 models: "1M".
                ContextWindow: 1_000_000,
                LoopLimit: 3
            )
        };

        // Fireworks serves all four models and accepts replayed reasoning_content, but rejects preserve_thinking
        // (HTTP 400 "Extra inputs are not permitted"), so its profiles carry the vendor extras without it.
        // Windows: the contextLength of each model in the Fireworks model API.
        profiles[FireworksGlm53] = OnFireworks(profiles[Glm53], "accounts/fireworks/models/glm-5p3", 1_048_576);
        profiles[FireworksDeepSeekV41Flash] = OnFireworks(profiles[DeepSeekV41Flash], "accounts/fireworks/models/deepseek-v4p1-flash", 1_048_576);
        profiles[FireworksKimiK3] = OnFireworks(profiles[KimiK3], "accounts/fireworks/models/kimi-k3", 1_048_576);
        profiles[FireworksQwen38] = OnFireworks(profiles[Qwen38], "accounts/fireworks/models/qwen3p8-2p4t-a95b", 262_144);

        // The ChatGPT subscription profile (no alias). Source: openai/codex main, commit
        // afb436df8b70bb5bc57b86d9a3e829968988cd21, codex-rs/models-manager/models.json, checked 2026-10-04:
        // gpt-6.1-sol has priority 1 (the default model), is available in every ChatGPT plan, and has
        // context_window 272000 and default_reasoning_level "high". Codex sends no temperature or top_p, so the profile
        // has no sampling. Unverified against the live service: see docs/model-profiles.md.
        profiles[ChatGptGpt61Sol] = new Profile(
            ModelId: "gpt-6.1-sol",
            Provider: new ProviderSettings(Endpoint: ChatGptEndpoint, Auth: ProviderSettings.ChatGptAuth),
            Protocol: Profile.ResponsesProtocol,
            ReasoningEffort: "high",
            PromptVariant: "openai",
            EditFormat: EditFormats.SearchReplace,
            ContextWindow: 272_000,
            LoopLimit: 3
        );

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
    /// model id, context window and the vendor extras minus <c>preserve_thinking</c>.
    /// </summary>
    private static Profile OnFireworks(Profile vendor, string modelId, int contextWindow)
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
            Extras = extras,
            ContextWindow = contextWindow
        };
    }

    public static Settings GetDefaultSettings()
    {
        return new Settings(
            // Null, so the merged defaultProfile is set only when a settings file or --profile chose one.
            DefaultProfile: null,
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
