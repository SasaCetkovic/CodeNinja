namespace CodeNinja.Config;

/// <summary>
///     Ships built-in model profiles for GLM-5.3, DeepSeek-V4.1-Flash, Kimi K3, and Qwen3.8.
///     A profile is a model plus a provider: each model has a vendor (first-party) profile and a Fireworks profile.
///     Model-level tuning (sampling, <c>reasoningEffort</c>, prompt variant, <c>editFormat</c>) is defined once per model in
///     the vendor profile and shared by the Fireworks profile, which sets only the provider-level fields (endpoint, key,
///     model id, extras, context window). Tuning evidence and provider findings: <c>docs/model-profiles.md</c>.
///     Each profile's <c>contextWindow</c> comes from its provider's documentation (sources in <c>docs/model-profiles.md</c>,
///     checked 2026-10-04) and is set here only, never in other code. It is provider-level because Fireworks serves some
///     models with a different window than their vendor. A window a provider gives as "1M" is 1,000,000 tokens, the lower
///     reading.
///     It also ships one ChatGPT subscription profile, <see cref="_ChatGptGpt61Sol" />: the Responses protocol signed
///     with the ChatGPT sign-in (<c>codeninja login chatgpt</c>) instead of an API key, with the <c>openai</c> prompt
///     variant.
///     It also ships four Claude profiles (<see cref="_ClaudeOpus55" />, <see cref="_ClaudeFable51" />,
///     <see cref="_ClaudeSonnet55" />, <see cref="_ClaudeHaiku55" />) on the Anthropic Messages protocol with
///     <c>${ANTHROPIC_API_KEY}</c> and no endpoint, so they reach the default Anthropic provider
///     (<c>ANTHROPIC_BASE_URL</c>, else <c>https://api.anthropic.com</c>), with the <c>claude</c> prompt variant and no
///     sampling: the Claude 5 models reject a non-default <c>temperature</c>, <c>top_p</c> or <c>top_k</c>.
///     Every built-in profile sets <c>loopLimit</c> 3, here only, never in other code; the Fireworks profiles inherit
///     it from their vendor profile.
///     Every built-in profile is optional: its key (or sign-in) is needed only when it is used. The built-in settings choose
///     no <c>defaultProfile</c>, so a start without <c>--profile</c> or <c>defaultProfile</c> can be told apart; such a start
///     uses <see cref="DefaultName" /> when it is usable, else the first usable of <see cref="StartCandidates" />
///     (<see cref="StartProfileChooser" />).
/// </summary>
public static class BuiltInProfiles
{
    private const string _Glm53 = "GLM-5.3";
    private const string _DeepSeekV41Flash = "DeepSeek-V4.1-Flash";
    private const string _KimiK3 = "Kimi K3";
    private const string _Qwen38 = "Qwen3.8";

    private const string _FireworksGlm53 = "fireworks/glm-5.3";
    private const string _FireworksDeepSeekV41Flash = "fireworks/deepseek-v4.1-flash";
    private const string _FireworksKimiK3 = "fireworks/kimi-k3";
    private const string _FireworksQwen38 = "fireworks/qwen3.8";

    private const string _ChatGptGpt61Sol = "chatgpt/gpt-6.1-sol";

    private const string _ClaudeOpus55 = "Claude Opus 5.5";
    private const string _ClaudeFable51 = "Claude Fable 5.1";
    private const string _ClaudeSonnet55 = "Claude Sonnet 5.5";
    private const string _ClaudeHaiku55 = "Claude Haiku 5.5";

    /// <summary>The profile a start without a chosen profile uses when it is usable.</summary>
    public const string DefaultName = _Glm53;

    /// <summary>The ChatGPT subscription endpoint the Codex CLI uses; the Responses client appends <c>/responses</c>.</summary>
    private const string _ChatGptEndpoint = "https://chatgpt.com/backend-api/codex";

    private const string _FireworksEndpoint = "https://api.fireworks.ai/inference/v1";
    private const string _FireworksApiKey = "${FIREWORKS_API_KEY}";
    private const string _AnthropicApiKey = "${ANTHROPIC_API_KEY}";

    /// <summary>
    ///     The profiles a start without a chosen profile tries, in order: <see cref="DefaultName" /> first, then each vendor
    ///     profile, each Fireworks profile, the ChatGPT profile and the Claude profiles. Aliases are not candidates.
    /// </summary>
    public static IReadOnlyList<string> StartCandidates { get; } =
    [
        _Glm53, _DeepSeekV41Flash, _KimiK3, _Qwen38,
        _FireworksGlm53, _FireworksDeepSeekV41Flash, _FireworksKimiK3, _FireworksQwen38,
        _ChatGptGpt61Sol,
        _ClaudeOpus55, _ClaudeFable51, _ClaudeSonnet55, _ClaudeHaiku55
    ];

    private static Dictionary<string, Profile> GetBuiltInProfiles()
    {
        var profiles = new Dictionary<string, Profile>(StringComparer.OrdinalIgnoreCase)
        {
            [_Glm53] = Glm53(),
            [_DeepSeekV41Flash] = DeepSeekV41Flash(),
            [_KimiK3] = KimiK3(),
            [_Qwen38] = Qwen38()
        };

        // Fireworks serves all four models and accepts replayed reasoning_content, but rejects preserve_thinking
        // (HTTP 400 "Extra inputs are not permitted"), so its profiles carry the vendor extras without it.
        // Windows: the contextLength of each model in the Fireworks model API.
        profiles[_FireworksGlm53] = OnFireworks(profiles[_Glm53], "accounts/fireworks/models/glm-5p3", 1_048_576);
        profiles[_FireworksDeepSeekV41Flash] = OnFireworks(profiles[_DeepSeekV41Flash], "accounts/fireworks/models/deepseek-v4p1-flash", 1_048_576);
        profiles[_FireworksKimiK3] = OnFireworks(profiles[_KimiK3], "accounts/fireworks/models/kimi-k3", 1_048_576);
        profiles[_FireworksQwen38] = OnFireworks(profiles[_Qwen38], "accounts/fireworks/models/qwen3p8-2p4t-a95b", 262_144);

        profiles[_ChatGptGpt61Sol] = ChatGptGpt61Sol();

        // The Claude profiles. Source: Anthropic Models API, GET /v1/models, checked 2026-10-08: each model has
        // max_input_tokens 1000000, supports adaptive thinking only, and takes effort low through max. No endpoint, so
        // requests go to ANTHROPIC_BASE_URL when it is set, else https://api.anthropic.com.
        profiles[_ClaudeOpus55] = Claude("claude-opus-5-5");
        profiles[_ClaudeFable51] = Claude("claude-fable-5-1");
        profiles[_ClaudeSonnet55] = Claude("claude-sonnet-5-5");
        profiles[_ClaudeHaiku55] = Claude("claude-haiku-5-5");

        // Add standard kebab-case aliases
        profiles["glm-5.3"] = profiles[_Glm53];
        profiles["deepseek-v4.1-flash"] = profiles[_DeepSeekV41Flash];
        profiles["deepseek-flash"] = profiles[_DeepSeekV41Flash];
        profiles["kimi-k3"] = profiles[_KimiK3];
        profiles["qwen3.8"] = profiles[_Qwen38];

        // Each Claude profile is also reachable by its model id.
        foreach (var name in new[] { _ClaudeOpus55, _ClaudeFable51, _ClaudeSonnet55, _ClaudeHaiku55 })
        {
            profiles[profiles[name].ModelId!] = profiles[name];
        }

        return profiles;
    }

    /// <summary>The vendor profile of GLM-5.3, on Zhipu's endpoint.</summary>
    private static Profile Glm53()
    {
        return new Profile(
            "glm-5.3",
            new ProviderSettings(
                "https://open.bigmodel.cn/api/paas/v4/",
                "${ZHIPU_API_KEY}"
            ),
            "chat-completions",
            new SamplingSettings(1.0),
            "high",
            "glm",
            EditFormats.SearchReplace,
            new Dictionary<string, object?>
            {
                ["preserve_thinking"] = true
            },

            // Zhipu GLM-5.3 documentation: "1M".
            ContextWindow: 1_000_000,
            LoopLimit: 3
        );
    }

    /// <summary>The vendor profile of DeepSeek-V4.1-Flash, on DeepSeek's endpoint.</summary>
    private static Profile DeepSeekV41Flash()
    {
        return new Profile(
            "deepseek-flash",
            new ProviderSettings(
                "https://api.deepseek.com/v1",
                "${DEEPSEEK_API_KEY}"
            ),
            "chat-completions",
            new SamplingSettings(1.0),

            // The model's chat template accepts only low/high/xhigh/max ("medium" is rejected by third-party stacks).
            "high",
            "deepseek",
            EditFormats.SearchReplace,
            new Dictionary<string, object?>
            {
                ["preserve_thinking"] = true
            },

            // DeepSeek pricing page, deepseek-flash: "1M".
            ContextWindow: 1_000_000,
            LoopLimit: 3
        );
    }

    /// <summary>The vendor profile of Kimi K3, on Moonshot's endpoint.</summary>
    private static Profile KimiK3()
    {
        return new Profile(
            "kimi-k3",
            new ProviderSettings(
                "https://api.moonshot.cn/v1",
                "${MOONSHOT_API_KEY}"
            ),
            "chat-completions",

            // Moonshot rejects any other top_p for kimi-k3 (HTTP 400 "only 0.95 is allowed for this model").
            new SamplingSettings(1.0, 0.95),
            "high",
            "kimi",
            EditFormats.SearchReplace,
            new Dictionary<string, object?>
            {
                ["preserve_thinking"] = true
            },

            // Moonshot GET /v1/models: context_length of kimi-k3.
            ContextWindow: 1_048_576,
            LoopLimit: 3
        );
    }

    /// <summary>The vendor profile of Qwen3.8, on Alibaba Model Studio's endpoint.</summary>
    private static Profile Qwen38()
    {
        return new Profile(
            "qwen3.8",
            new ProviderSettings(
                "https://dashscope.aliyuncs.com/compatible-mode/v1",
                "${DASHSCOPE_API_KEY}"
            ),
            "chat-completions",
            new SamplingSettings(1.0, 0.95, 20),
            "high",
            "qwen",
            EditFormats.SearchReplace,
            new Dictionary<string, object?>
            {
                ["preserve_thinking"] = true,
                ["top_k"] = 20
            },

            // Model Studio, Qwen3.8 models: "1M".
            ContextWindow: 1_000_000,
            LoopLimit: 3
        );
    }

    /// <summary>
    ///     The ChatGPT subscription profile (no alias). Source: openai/codex main, commit
    ///     afb436df8b70bb5bc57b86d9a3e829968988cd21, codex-rs/models-manager/models.json, checked 2026-10-04:
    ///     gpt-6.1-sol has priority 1 (the default model), is available in every ChatGPT plan, and has
    ///     context_window 272000 and default_reasoning_level "high". Codex sends no temperature or top_p, so the profile
    ///     has no sampling. Unverified against the live service: see docs/model-profiles.md.
    /// </summary>
    private static Profile ChatGptGpt61Sol()
    {
        return new Profile(
            "gpt-6.1-sol",
            new ProviderSettings(_ChatGptEndpoint, Auth: ProviderSettings.ChatGptAuth),
            Profile.ResponsesProtocol,
            ReasoningEffort: "high",
            PromptVariant: "openai",
            EditFormat: EditFormats.SearchReplace,
            ContextWindow: 272_000,
            LoopLimit: 3
        );
    }

    /// <summary>
    ///     The Fireworks profile of a model: the vendor profile's model-level tuning with the Fireworks endpoint, key,
    ///     model id, context window and the vendor extras minus <c>preserve_thinking</c>.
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
            Provider = new ProviderSettings(_FireworksEndpoint, _FireworksApiKey),
            Extras = extras,
            ContextWindow = contextWindow
        };
    }

    /// <summary>
    ///     A Claude profile: the Anthropic Messages protocol with <see cref="_AnthropicApiKey" /> and no endpoint, no sampling
    ///     and no extras (the models reject non-default sampling), <c>reasoningEffort</c> high and the <c>claude</c> prompt.
    /// </summary>
    private static Profile Claude(string modelId)
    {
        return new Profile(
            modelId,
            new ProviderSettings(ApiKey: _AnthropicApiKey),
            Profile.AnthropicProtocol,
            ReasoningEffort: "high",
            PromptVariant: "claude",
            EditFormat: EditFormats.SearchReplace,

            // Anthropic GET /v1/models: max_input_tokens.
            ContextWindow: 1_000_000,
            LoopLimit: 3
        );
    }

    public static Settings GetDefaultSettings()
    {
        // The defaultProfile is null, so the merged defaultProfile is set only when a settings file or --profile chose one.
        return new Settings(
            null,
            GetBuiltInProfiles(),
            Tools: new ToolSettings(ToolSettings.DefaultMaxResultChars, ToolSettings.DefaultMaxIterations, ToolSettings.DefaultTimeoutSeconds),
            Hooks: new HookSettings(),
            Jev: new JevSettings(),
            Search: new SearchSettings(),
            Claude: new ClaudeSettings(),
            CodeIntel: new CodeIntelSettings()
        );
    }
}
