using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace CodeNinja.Prompts;

public static partial class PromptVariants
{
    public const string DefaultName = "default";

    private const string _ResourcePrefix = "CodeNinja.Prompts.";
    private const string _ResourceSuffix = ".md";

    private static readonly Lazy<ShippedPrompts> _shipped = new(LoadShipped);

    public static IReadOnlyList<string> ShippedNames => _shipped.Value.Names;

    public static string Normalize(string? name)
    {
        return string.IsNullOrWhiteSpace(name) ? DefaultName : name.Trim().ToLowerInvariant();
    }

    // Normalization alone doesn't prevent a name from escaping the prompt folder.
    public static bool IsValidName(string name)
    {
        return NamePattern().IsMatch(name) && !name.Contains("..", StringComparison.Ordinal);
    }

    public static bool IsShipped(string? name)
    {
        var normalized = Normalize(name);

        return IsValidName(normalized) && _shipped.Value.Texts.ContainsKey(normalized);
    }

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

    private static string ReadShipped(Assembly assembly, string name)
    {
        using var stream = assembly.GetManifestResourceStream(_ResourcePrefix + name + _ResourceSuffix)!;
        using var reader = new StreamReader(stream, Encoding.UTF8);

        return reader.ReadToEnd();
    }

    // \z, not $: $ would also match before a final line feed.
    [GeneratedRegex(@"^[a-z0-9][a-z0-9._-]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();

    private sealed record ShippedPrompts(string[] Names, FrozenDictionary<string, string> Texts);
}