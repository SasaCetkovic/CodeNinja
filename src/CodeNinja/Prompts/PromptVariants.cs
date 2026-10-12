using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.RegularExpressions;

namespace CodeNinja.Prompts;

/// <summary>
///     The shipped tier of the prompt variants (claude, deepseek, default, glm, kimi, openai, qwen): the embedded
///     <c>CodeNinja.Prompts.&lt;name&gt;.md</c> resources, and nothing else. Each variant is short, states strict tool-use
///     rules and the same terse response-style rule, and includes an explicit response-language directive.
///     <see cref="PromptLibrary" /> layers the user and project copies over this tier.
///     Also owns the prompt-name rule every tier shares.
/// </summary>
public static class PromptVariants
{
    /// <summary>The variant a null or blank <c>promptVariant</c> means.</summary>
    public const string DefaultName = "default";

    private const string ResourcePrefix = "CodeNinja.Prompts.";
    private const string ResourceSuffix = ".md";

    // \z, not $: $ would also match before a final line feed.
    private static readonly Regex NamePattern = new(@"^[a-z0-9][a-z0-9._-]*\z", RegexOptions.CultureInvariant);

    private static readonly Dictionary<string, string> Cache = new(StringComparer.Ordinal);

    private static readonly Lazy<IReadOnlyList<string>> Shipped = new(() => typeof(PromptVariants).Assembly
        .GetManifestResourceNames()
        .Where(r => r.StartsWith(ResourcePrefix, StringComparison.Ordinal) && r.EndsWith(ResourceSuffix, StringComparison.Ordinal))
        .Select(r => r[ResourcePrefix.Length..^ResourceSuffix.Length])
        .Where(IsValidName)
        .Order(StringComparer.Ordinal)
        .ToArray());

    /// <summary>The shipped prompt names, in ordinal order.</summary>
    public static IReadOnlyList<string> ShippedNames => Shipped.Value;

    /// <summary>
    ///     A prompt name as every tier uses it: null or blank means <see cref="DefaultName" />, anything else is trimmed and
    ///     lowercased (invariant culture). The result is not necessarily valid; see <see cref="IsValidName" />.
    /// </summary>
    public static string Normalize(string? name)
    {
        return string.IsNullOrWhiteSpace(name) ? DefaultName : name.Trim().ToLowerInvariant();
    }

    /// <summary>
    ///     Whether a normalized name is valid: it matches <c>^[a-z0-9][a-z0-9._-]*$</c> and contains no <c>..</c>, so
    ///     <c>&lt;name&gt;.md</c> is always a plain file name inside its folder.
    /// </summary>
    public static bool IsValidName(string name)
    {
        return NamePattern.IsMatch(name) && !name.Contains("..", StringComparison.Ordinal);
    }

    /// <summary>Whether <paramref name="name" />, once normalized, is a shipped prompt.</summary>
    public static bool IsShipped(string? name)
    {
        var normalized = Normalize(name);

        return IsValidName(normalized) && ShippedNames.Contains(normalized, StringComparer.Ordinal);
    }

    /// <summary>
    ///     The shipped text of a variant (null or blank means <see cref="DefaultName" />).
    /// </summary>
    /// <exception cref="UnknownPromptException">The name is invalid or not shipped.</exception>
    public static string GetVariant(string? variantName)
    {
        var normalized = Normalize(variantName);

        return TryGetShipped(normalized, out var text)
            ? text
            : throw new UnknownPromptException(normalized, null, null);
    }

    /// <summary>The shipped text for a normalized name, when it is valid and shipped.</summary>
    internal static bool TryGetShipped(string normalized, [NotNullWhen(true)] out string? text)
    {
        text = null;

        if (!IsValidName(normalized) || !ShippedNames.Contains(normalized, StringComparer.Ordinal)) return false;

        lock (Cache)
        {
            if (!Cache.TryGetValue(normalized, out text))
            {
                using var stream = typeof(PromptVariants).Assembly.GetManifestResourceStream(ResourcePrefix + normalized + ResourceSuffix)!;
                using var reader = new StreamReader(stream, Encoding.UTF8);
                text = reader.ReadToEnd();
                Cache[normalized] = text;
            }
        }

        return true;
    }
}