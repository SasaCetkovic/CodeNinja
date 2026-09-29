namespace CodeNinja.Config;

/// <summary>
/// Ships built-in model profiles for GLM-5.3, DeepSeek-V4.1-Flash, Kimi K3, and Qwen3.8 (FR4, CAP-4, AD-4).
/// </summary>
public static class BuiltInProfiles
{
    public const string Glm53 = "GLM-5.3";
    public const string DeepSeekV41Flash = "DeepSeek-V4.1-Flash";
    public const string KimiK3 = "Kimi K3";
    public const string Qwen38 = "Qwen3.8";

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
                ReasoningEffort: "medium",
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
                Sampling: new SamplingSettings(Temperature: 1.0, TopP: 1.0),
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

        // Add standard kebab-case aliases
        profiles["glm-5.3"] = profiles[Glm53];
        profiles["deepseek-v4.1-flash"] = profiles[DeepSeekV41Flash];
        profiles["deepseek-flash"] = profiles[DeepSeekV41Flash];
        profiles["kimi-k3"] = profiles[KimiK3];
        profiles["qwen3.8"] = profiles[Qwen38];

        return profiles;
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
