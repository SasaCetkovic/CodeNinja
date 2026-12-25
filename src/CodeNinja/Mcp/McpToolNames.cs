using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CodeNinja.Mcp;

public readonly record struct McpToolKey(string Server, string Tool);

public static class McpToolNames
{
    public static IReadOnlyDictionary<McpToolKey, string> Create(IEnumerable<McpToolKey> identities)
    {
        var sorted = identities.Distinct().OrderBy(x => x.Server, StringComparer.Ordinal)
            .ThenBy(x => x.Tool, StringComparer.Ordinal).ToArray();

        var bases = sorted.ToDictionary(x => x, x => Sanitize($"mcp__{x.Server}__{x.Tool}"));

        // Truncating to 64 characters alone could give two tools the same name.
        var lengths = sorted.ToDictionary(x => x, x => bases[x].Length > 64 ? 16 : 0);
        var result = new Dictionary<McpToolKey, string>();
        while (true)
        {
            foreach (var identity in sorted)
            {
                result[identity] = WithHash(identity, bases[identity], lengths[identity]);
            }

            var colliding = result.GroupBy(x => x.Value, StringComparer.Ordinal).Where(g => g.Count() > 1)
                .SelectMany(g => g).Select(x => x.Key).ToArray();

            if (colliding.Length == 0)
            {
                return result;
            }

            LengthenHashes(colliding, lengths);
        }
    }

    private static string WithHash(McpToolKey identity, string name, int hashLength)
    {
        if (hashLength <= 0)
        {
            return name;
        }

        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new[] { identity.Server, identity.Tool }, CommonJsonContext.Default.StringArray))));

        return name[..Math.Min(name.Length, 64 - hashLength - 2)] + "__" + hash[..hashLength];
    }

    private static void LengthenHashes(IEnumerable<McpToolKey> colliding, Dictionary<McpToolKey, int> lengths)
    {
        foreach (var identity in colliding)
        {
            var length = lengths[identity];

            if (length >= 60)
            {
                throw new InvalidOperationException("MCP tool identity hash collision");
            }

            lengths[identity] = length == 0 ? 16 : length + 4;
        }
    }

    private static string Sanitize(string value)
    {
        return new string(value.Select(c =>
            c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-' ? c : '_').ToArray());
    }
}