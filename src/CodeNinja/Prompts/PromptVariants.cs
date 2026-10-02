using System.Reflection;

namespace CodeNinja.Prompts;

/// <summary>
/// Provides shipped prompt variants for model profiles (glm, deepseek, kimi, qwen).
/// Each variant is short, states strict tool-use rules, and includes an explicit response-language directive.
/// The embedded <c>Prompts/&lt;variant&gt;.md</c> files are the single source of the text; a <c>Prompts/&lt;name&gt;.md</c>
/// file next to the application is the fallback for names without an embedded resource.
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

        throw new ArgumentException($"Unknown prompt variant '{name}'. Expected one of: glm, deepseek, kimi, qwen.", nameof(name));
    }
}
