using System.Text.Json;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Session;

internal static class ContextTool
{
    public const string Name = "Context";
    private const int _MaxPage = 4096;
    private const int _MaxResults = 20;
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
            var archive = current();
            var operation = ToolArgs.GetString(args, "operation");
            var limit = ToolArgs.GetInt(args, "limit") ?? (operation == "list" ? _MaxResults : _MaxPage);
            // Return a smaller complete page rather than allowing ordinary tool truncation to cut
            // through JSON or turn a recall into a spill. Escaping can expand the text considerably.
            while (true)
            {
                var page = Run(archive, operation, args, limit);
                if (page.Length <= maxResultChars || page.StartsWith("error:", StringComparison.Ordinal))
                {
                    return Task.FromResult(page);
                }
                if (operation == "archive" || limit <= 1)
                {
                    return Task.FromResult("error: tools.maxResultChars is too small for this Context response");
                }
                limit /= 2;
            }
        });

    private static string Run(ContextArchive archive, string? operation, AIFunctionArguments args, int limit)
    {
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
            var count = Math.Min(archive.Entries.Count - offset, limit);
            var page = new Summary[count];
            for (var i = 0; i < count; i++)
            {
                var item = archive.Entries[^(offset + i + 1)];
                page[i] = new Summary(item.Id, item.Tool, item.Length, item.Text[..SafeEnd(item.Text, 96)], archive.Archived(item.Id), item.Truncated);
            }
            var next = offset + page.Length;
            return JsonSerializer.Serialize(new ListPage(page, next < archive.Entries.Count ? next : null), SessionJsonContext.Default.ListPage);
        }

        if (id == null || archive.Find(id) is not { } entry)
        {
            return "error: unknown result ID; use Context list for this session";
        }

        if (operation == "archive" && !args.ContainsKey("offset") && !args.ContainsKey("limit"))
        {
            return archive.Archived(id) ? $"Already archived {id}." : $"Requested archive of {id} on the next provider request.";
        }

        if (operation != "recall" || offset >= entry.Length || char.IsLowSurrogate(entry.Text[offset]))
        {
            return "error: invalid operation or offset; use nextOffset for recall";
        }

        var end = SafeEnd(entry.Text, offset + Math.Min(limit, entry.Length - offset));
        if (end == offset)
        {
            return "error: increase limit to include a full Unicode character";
        }

        return JsonSerializer.Serialize(new RecallPage(id, entry.Text[offset..end], entry.Truncated, end < entry.Length ? end : null),
            SessionJsonContext.Default.RecallPage);
    }

    private static int SafeEnd(string text, int end) => char.IsHighSurrogate(text[end - 1]) ? end - 1 : end;
}
