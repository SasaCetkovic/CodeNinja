using System.Text.Json;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Session;

internal static class ContextTool
{
    public const string Name = "Context";
    private const int _MaxPage = 4096;
    private const int _MaxResults = 20;
    private const string _TooSmall = "error: tools.maxResultChars is too small for this Context response";
    private const string _Schema = """
        {"type":"object","properties":{
          "operation":{"type":"string","enum":["list","archive","recall"]},
          "id":{"type":"string","description":"Result ID from list, required for archive or recall. Never a path."},
          "offset":{"type":"integer","minimum":0,"description":"Start at 0 or use nextOffset from the previous page."},
          "limit":{"type":"integer","minimum":1,"maximum":4096,"description":"Up to 20 entries for list, 4096 characters for recall."}
        },"required":["operation"],"additionalProperties":false}
        """;

    internal sealed record Summary(string Id, string Tool, int Chars, string Preview, bool Archived, bool Truncated);
    internal sealed record ListPage(Summary[] Results, int? NextOffset);
    internal sealed record RecallPage(string Id, string Text, bool Truncated, int? NextOffset);

    public static ToolFunction Create(Func<ContextArchive> current, int maxResultChars = ToolSettings.DefaultMaxResultChars) => new(Name,
        "List older large tool results, archive one to replace its output in future requests, or recall a page of the stored text without reopening files. " +
        "Use list to check accepted changes. Truncated results cannot recover omitted bytes.", _Schema, ToolAccess.Read,
        (args, token) =>
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(Run(current(), args, maxResultChars));
        });

    // Fit the serialized page: escaping can expand the text considerably, and ordinary tool
    // truncation could cut through JSON or turn a recall into a spill.
    private static string Run(ContextArchive archive, AIFunctionArguments args, int maxResultChars)
    {
        var operation = ToolArgs.GetString(args, "operation");
        var limit = ToolArgs.GetInt(args, "limit") ?? (operation == "list" ? _MaxResults : _MaxPage);
        var id = ToolArgs.GetString(args, "id");
        var offset = ToolArgs.GetInt(args, "offset") ?? 0;
        if (offset < 0 || limit is < 1 or > _MaxPage)
        {
            return "error: invalid page bounds";
        }

        if (operation == "list" && id == null)
        {
            if (limit > _MaxResults || offset > archive.Entries.Count)
            {
                return "error: invalid list page (max 20 entries)";
            }
            return List(archive, offset, limit, maxResultChars);
        }

        if (id == null || archive.Find(id) is not { } entry)
        {
            return "error: unknown result ID; use Context list for this session";
        }

        if (operation == "archive" && !args.ContainsKey("offset") && !args.ContainsKey("limit"))
        {
            var reply = archive.Archived(id) ? $"Already archived {id}." : $"Requested archive of {id} on the next provider request.";
            return reply.Length <= maxResultChars ? reply : _TooSmall;
        }

        if (operation != "recall" || offset >= entry.Length || char.IsLowSurrogate(entry.Text[offset]))
        {
            return "error: invalid operation or offset; use nextOffset for recall";
        }

        var minimum = char.IsHighSurrogate(entry.Text[offset]) ? 2 : 1;
        if (limit < minimum)
        {
            return "error: increase limit to include a full Unicode character";
        }

        var length = Math.Min(limit, entry.Length - offset);
        while (true)
        {
            var end = SafeEnd(entry.Text, offset + length);
            var page = JsonSerializer.Serialize(new RecallPage(id, entry.Text[offset..end], entry.Truncated, end < entry.Length ? end : null),
                SessionJsonContext.Default.RecallPage);
            if (page.Length <= maxResultChars) return page;
            if (length == minimum) return _TooSmall;
            // Halving 3 directly to 1 could skip the only page that fits a leading surrogate pair.
            length = Math.Max(minimum, length / 2);
        }
    }

    private static string List(ContextArchive archive, int offset, int limit, int maxResultChars)
    {
        var entries = archive.Entries;
        var count = Math.Min(entries.Count - offset, limit);
        var preview = 96;
        while (true)
        {
            var results = new Summary[count];
            for (var i = 0; i < count; i++)
            {
                var item = entries[^(offset + i + 1)];
                results[i] = new Summary(item.Id, item.Tool, item.Length, item.Text[..SafeEnd(item.Text, preview)], archive.Archived(item.Id), item.Truncated);
            }
            var next = offset + count;
            var page = JsonSerializer.Serialize(new ListPage(results, next < entries.Count ? next : null), SessionJsonContext.Default.ListPage);
            if (page.Length <= maxResultChars) return page;
            // Keep the ID discoverable even if a single escaped preview would overflow the cap.
            if (count > 1) count /= 2;
            else if (count == 1 && preview > 0) preview /= 2;
            else return _TooSmall;
        }
    }

    private static int SafeEnd(string text, int end) => end > 0 && char.IsHighSurrogate(text[end - 1]) ? end - 1 : end;
}
