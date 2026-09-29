using System.Reflection;

namespace CodeNinja.Prompts;

/// <summary>
/// Provides shipped prompt variants for model profiles (glm, deepseek, kimi, qwen).
/// Each variant is short, states strict tool-use rules, and includes an explicit response-language directive.
/// </summary>
public static class PromptVariants
{
    private static readonly Dictionary<string, string> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static string GetVariant(string? variantName)
    {
        if (string.IsNullOrWhiteSpace(variantName))
        {
            variantName = "glm";
        }

        string normalized = variantName.Trim().ToLowerInvariant();

        lock (Cache)
        {
            if (Cache.TryGetValue(normalized, out var cached))
            {
                return cached;
            }

            string content = LoadResource(normalized);
            Cache[normalized] = content;
            return content;
        }
    }

    private static string LoadResource(string name)
    {
        var assembly = typeof(PromptVariants).Assembly;
        string resourceName = $"CodeNinja.Prompts.{name}.md";

        using var stream = assembly.GetManifestResourceStream(resourceName);
        if (stream != null)
        {
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }

        // Fallback to local file if running from source / tests
        string fallbackPath = Path.Combine(AppContext.BaseDirectory, "Prompts", $"{name}.md");
        if (File.Exists(fallbackPath))
        {
            return File.ReadAllText(fallbackPath);
        }

        // Hardcoded fallback definitions matching the markdown files exactly
        return name switch
        {
            "glm" or "deepseek" or "kimi" or "qwen" =>
                "You are CodeNinja, a concise CLI coding assistant for software engineering tasks.\n\n" +
                "Strict Tool Rules:\n" +
                "- Only call tools when necessary to read, search, or inspect files in the repository.\n" +
                "- Observe tool schemas and argument constraints strictly.\n" +
                "- Never invent tool names or parameters.\n\n" +
                "Response Language Directive:\n" +
                "- language: Respond in English unless explicitly instructed otherwise in the prompt.\n",
            _ => throw new ArgumentException($"Unknown prompt variant '{name}'. Expected one of: glm, deepseek, kimi, qwen.", nameof(name))
        };
    }
}
