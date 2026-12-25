using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CodeNinja.Config;

public sealed partial class SettingsEditor
{
    // JsonNode drops comments when serialized. For a commented file, splice just the changed member into the
    // validated source instead. The edited tree still determines the value and which empty parents disappeared.
    private static string? EditCommentedSettings(string text, JsonObject updated, string[] keyPath)
    {
        if (!text.Contains('/'))
        {
            return null;
        }

        var source = Encoding.UTF8.GetBytes(text);
        var reader = new Utf8JsonReader(source, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Allow });
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.Comment)
            {
                return PatchPath(source, updated, keyPath, text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n");
            }
        }

        return null;
    }

    private static string PatchPath(byte[] source, JsonObject updated, string[] keyPath, string newline)
    {
        var offset = 0;
        for (var depth = 0; ; depth++)
        {
            var members = Members(source, offset, out var open);
            var key = keyPath[depth];
            var index = members.FindLastIndex(m => string.Equals(m.Name, key, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
            {
                // The first missing parent (or the leaf itself) contains the entire addition. Insert before any
                // leading comments so they remain attached to their original member.
                var indent = new string(' ', (depth + 1) * 2);
                var value = updated[key]?.ToJsonString(_writeOptions).ReplaceLineEndings(newline + indent) ?? "null";
                var entry = $"{newline}{indent}{JsonText.Quote(key)}: {value}" + (members.Count > 0 ? "," : "");
                return Encoding.UTF8.GetString(source.AsSpan(0, open)) + entry + Encoding.UTF8.GetString(source.AsSpan(open));
            }

            var target = members[index];
            var atLeaf = depth + 1 == keyPath.Length;
            if (atLeaf || !updated.ContainsKey(target.Name))
            {
                return PatchMembers(source, members, updated, atLeaf ? LastMatch(updated, key) : null, index);
            }

            updated = updated[target.Name]!.AsObject();
            offset = target.ValueStart;
        }
    }

    // A set can also normalize the spelling of the leaf and drop earlier case-insensitive duplicates. An unset
    // can remove several members. Keep a comma before each surviving member except the first, never a comment's comma.
    private static string PatchMembers(byte[] source, List<Member> members, JsonObject updated, string? leaf, int index)
    {
        var result = new StringBuilder();
        var cursor = 0;
        var first = true;
        for (var i = 0; i < members.Count; i++)
        {
            var member = members[i];
            var replace = i == index && leaf is not null;
            var keep = replace || (updated.ContainsKey(member.Name) && !string.Equals(member.Name, leaf, StringComparison.OrdinalIgnoreCase));
            if (member.Comma >= 0 && (!keep || first))
            {
                Splice(member.Comma, member.Comma + 1, "");
            }

            if (!keep)
            {
                Splice(member.Start, member.End, "");
                continue;
            }

            first = false;
            if (replace)
            {
                if (leaf != member.Name)
                {
                    Splice(member.Start, member.NameEnd, JsonText.Quote(leaf!));
                }

                Splice(member.ValueStart, member.End, updated[leaf!]?.ToJsonString(_writeOptions) ?? "null");
            }
        }

        return result.Append(Encoding.UTF8.GetString(source.AsSpan(cursor))).ToString();

        void Splice(int start, int end, string replacement)
        {
            result.Append(Encoding.UTF8.GetString(source.AsSpan(cursor, start - cursor))).Append(replacement);
            cursor = end;
        }
    }

    private readonly record struct Member(string Name, int Comma, int Start, int NameEnd, int ValueStart, int End);

    // Record byte offsets only at this object level. Separators occur between tokens, not inside strings or comments.
    private static List<Member> Members(byte[] source, int offset, out int open)
    {
        var reader = new Utf8JsonReader(source.AsSpan(offset), new JsonReaderOptions { CommentHandling = JsonCommentHandling.Allow });
        while (reader.Read() && reader.TokenType == JsonTokenType.Comment)
        {
        }

        open = offset + (int)reader.BytesConsumed;
        var members = new List<Member>();
        var previous = open;
        var comma = -1;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            var start = offset + (int)reader.TokenStartIndex;
            var separator = source.AsSpan(previous, start - previous).IndexOf((byte)',');
            if (separator >= 0)
            {
                comma = previous + separator;
            }

            if (reader.TokenType == JsonTokenType.Comment)
            {
                previous = offset + (int)reader.BytesConsumed;
                continue;
            }

            var name = reader.GetString()!;
            var nameEnd = start + reader.ValueSpan.Length + 2;
            while (reader.Read() && reader.TokenType == JsonTokenType.Comment)
            {
            }

            var valueStart = offset + (int)reader.TokenStartIndex;
            reader.Skip();
            previous = offset + (int)reader.BytesConsumed;
            members.Add(new Member(name, comma, start, nameEnd, valueStart, previous));
            comma = -1;
        }

        return members;
    }
}
