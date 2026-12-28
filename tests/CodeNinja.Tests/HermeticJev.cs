using System.Runtime.CompilerServices;

namespace CodeNinja.Tests;

internal static class HermeticJev
{
    // Remove inherited credentials before discovery or any fixture can capture them. Do this
    // once, not at each harness invocation: profile-selection tests set their own synthetic keys.
    [ModuleInitializer]
    internal static void RemoveProviderKeys()
    {
        string[] names =
        [
            "TYPESAFE_API_KEY", "ZHIPU_API_KEY", "DEEPSEEK_API_KEY", "MOONSHOT_API_KEY",
            "OPENAI_API_KEY", "OPENROUTER_API_KEY", "MISTRAL_API_KEY", "FIREWORKS_API_KEY",
            "ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "ANTHROPIC_BASE_URL",
            "CODEX_API_KEY", "CLAUDE_CODE_OAUTH_TOKEN", "TAVILY_API_KEY", "NVIDIA_API_KEY", "TOGETHER_API_KEY"
        ];
        foreach (var name in names) Environment.SetEnvironmentVariable(name, null);
    }
}
