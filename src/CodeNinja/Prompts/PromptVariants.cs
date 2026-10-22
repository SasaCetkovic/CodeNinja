using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace CodeNinja.Prompts;

/// <summary>
///     The shipped tier of the prompt variants (claude, deepseek, default, glm, kimi, openai, qwen): the embedded
///     <c>CodeNinja.Prompts.&lt;name&gt;.md</c> resources, and nothing else. Each variant is short, states strict tool-use
///     rules and the same response-style rules (terse, no time or token budget), and includes an explicit
///     response-language directive.
///     <see cref="PromptLibrary" /> layers the user and project copies over this tier.
///     Also owns the prompt-name rule every tier shares.
/// </summary>
public static partial class PromptVariants
{
    /// <summary>The variant a null or blank <c>promptVariant</c> means.</summary>
    public const string DefaultName = "default";

    private const string _ResourcePrefix = "CodeNinja.Prompts.";
    private const string _ResourceSuffix = ".md";

    // The shipped names in ordinal order and their texts, read once, on first use.
    private static readonly Lazy<ShippedPrompts> _shipped = new(LoadShipped);

    /// <summary>The shipped prompt names, in ordinal order.</summary>
    public static IReadOnlyList<string> ShippedNames => _shipped.Value.Names;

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
        return NamePattern().IsMatch(name) && !name.Contains("..", StringComparison.Ordinal);
    }

    /// <summary>Whether <paramref name="name" />, once normalized, is a shipped prompt.</summary>
    public static bool IsShipped(string? name)
    {
        var normalized = Normalize(name);

        return IsValidName(normalized) && _shipped.Value.Texts.ContainsKey(normalized);
    }

    /// <summary>The shipped text for a normalized name, when it is valid and shipped.</summary>
    internal static bool TryGetShipped(string normalized, [NotNullWhen(true)] out string? text)
    {
        text = null;

        return IsValidName(normalized) && _shipped.Value.Texts.TryGetValue(normalized, out text);
    }

    private static ShippedPrompts LoadShipped()
    {
        var assembly = typeof(PromptVariants).Assembly;
        var names = assembly.GetManifestResourceNames()
            .Where(r => r.StartsWith(_ResourcePrefix, StringComparison.Ordinal) && r.EndsWith(_ResourceSuffix, StringComparison.Ordinal))
            .Select(r => r[_ResourcePrefix.Length..^_ResourceSuffix.Length])
            .Where(IsValidName)
            .Order(StringComparer.Ordinal)
            .ToArray();

        var texts = names.ToFrozenDictionary(name => name, name => ReadShipped(assembly, name), StringComparer.Ordinal);

        return new ShippedPrompts(names, texts);
    }

    /// <summary>The text of the embedded resource of a shipped name.</summary>
    private static string ReadShipped(Assembly assembly, string name)
    {
        using var stream = assembly.GetManifestResourceStream(_ResourcePrefix + name + _ResourceSuffix)!;
        using var reader = new StreamReader(stream, Encoding.UTF8);

        return reader.ReadToEnd();
    }

    // \z, not $: $ would also match before a final line feed.
    [GeneratedRegex(@"^[a-z0-9][a-z0-9._-]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();

    /// <summary>The shipped names in ordinal order, and the text of each.</summary>
    private sealed record ShippedPrompts(string[] Names, FrozenDictionary<string, string> Texts);
}