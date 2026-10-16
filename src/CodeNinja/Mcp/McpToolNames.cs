using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CodeNinja.Mcp;

/// <summary>An MCP tool's identity: the server that offers it and the tool's own name.</summary>
public readonly record struct McpToolKey(string Server, string Tool);

public static class McpToolNames
{
    public static IReadOnlyDictionary<McpToolKey, string> Create(IEnumerable<McpToolKey> identities)
    {
        var sorted = identities.Distinct().OrderBy(x => x.Server, StringComparer.Ordinal)
            .ThenBy(x => x.Tool, StringComparer.Ordinal).ToArray();

        var bases = sorted.ToDictionary(x => x, x => Sanitize($"mcp__{x.Server}__{x.Tool}"));
        var lengths = sorted.ToDictionary(x => x, _ => 0);
        var result = new Dictionary<McpToolKey, string>();
        while (true)
        {
            foreach (var identity in sorted)
            {
                var name = bases[identity];
                var length = lengths[identity];
                if (name.Length > 64 && length == 0)
                {
                    lengths[identity] = length = 16;
                }

                if (length > 0)
                {
                    var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
                        JsonSerializer.Serialize(new[] { identity.Server, identity.Tool }))));

                    name = name[..Math.Min(name.Length, 64 - length - 2)] + "__" + hash[..length];
                }

                result[identity] = name;
            }

            var collisions = result.GroupBy(x => x.Value, StringComparer.Ordinal).Where(g => g.Count() > 1).ToArray();

            if (collisions.Length == 0)
            {
                return result;
            }

            foreach (var collision in collisions)
            {
                foreach (var entry in collision)
                {
                    var length = lengths[entry.Key];

                    if (length >= 60)
                    {
                        throw new InvalidOperationException("MCP tool identity hash collision");
                    }

                    lengths[entry.Key] = length == 0 ? 16 : length + 4;
                }
            }
        }
    }

    private static string Sanitize(string value)
    {
        return new string(value.Select(c =>
            c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-' ? c : '_').ToArray());
    }
}