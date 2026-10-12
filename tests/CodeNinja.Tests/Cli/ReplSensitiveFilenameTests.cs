using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Providers;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// DW-155 (epic-9 retro F1): a sensitive file whose name holds a line break (<c>.env\nnotes.txt</c>) is matched on its
/// whole name, so a model's <c>Grep</c> or <c>Glob</c> call through a session never sends its secret or any fragment of
/// its name to the provider.
/// </summary>
public sealed class ReplSensitiveFilenameTests : IDisposable
{
    private const string Secret = "NEWLINE_SECRET_SENTINEL";
    private const string Notice1 = "[1 match in sensitive files withheld]";

    private readonly string _root = Directory.CreateTempSubdirectory("cn-sensitive-name-").FullName;
    private string Project => Path.Combine(_root, "project");
    private string Home => Path.Combine(_root, "home");
    private string Sessions => Path.Combine(_root, "sessions");
    private string A => Path.Combine(Project, "a.txt");

    public void Dispose() => Directory.Delete(_root, true);

    private sealed class Handler(params string[] rounds) : HttpMessageHandler
    {
        private readonly Queue<string> _rounds = new(rounds);
        public List<JsonElement> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)).RootElement.Clone());
            string response = _rounds.Count > 0 ? _rounds.Dequeue() : Text("done");
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent("data: " + response + "\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
            };
        }
    }

    private static string Text(string content) => JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content } } } });

    private static string Call(string name, Dictionary<string, object> arguments) =>
        JsonSerializer.Serialize(new { choices = new[] { new { delta = new { tool_calls = new[]
        {
            new { index = 0, id = "call", type = "function", function = new { name, arguments = JsonSerializer.Serialize(arguments) } }
        } } } } });

    private static Dictionary<string, object> Grep(string mode, bool listed, params (string Key, object Value)[] extra)
    {
        var args = new Dictionary<string, object> { ["pattern"] = "DATABASE_URL", ["output_mode"] = mode };
        if (listed)
        {
            args["glob"] = "**/*";
            args["respectIgnore"] = true;
        }

        foreach (var (key, value) in extra) args[key] = value;
        return args;
    }

    /// <summary>One Grep or Glob call per matrix row (Content, Count/files, Glob, Listed batches).</summary>
    public static TheoryData<string> Cases() =>
    [
        "content", "content -C 1", "content -C 1 -n false", "content -C 1 head_limit 1", "content multiline",
        "count", "files_with_matches", "glob", "glob respectIgnore",
        "listed content", "listed content -C 1", "listed count", "listed files_with_matches"
    ];

    private (string Tool, Dictionary<string, object> Args, string Expected) Case(string name) => name switch
    {
        "content" => ("Grep", Grep("content", false), Lines(Notice1, A + ":2:DATABASE_URL=ok")),
        "content -C 1" => ("Grep", Grep("content", false, ("-C", 1)), Lines(Notice1, A + "-1-ctx", A + ":2:DATABASE_URL=ok")),
        "content -C 1 -n false" => ("Grep", Grep("content", false, ("-C", 1), ("-n", false)), Lines(Notice1, A + "-ctx", A + ":DATABASE_URL=ok")),
        // head_limit counts kept lines only; the notice line comes first and is not counted.
        "content -C 1 head_limit 1" => ("Grep", Grep("content", false, ("-C", 1), ("head_limit", 1)), Lines(Notice1, A + "-1-ctx")),
        // A match spanning two lines prints each matching line.
        "content multiline" => ("Grep", Grep("content", false, ("pattern", "(ctx\n)?DATABASE_URL"), ("multiline", true)),
            Lines(Notice1, A + ":1:ctx", A + ":2:DATABASE_URL=ok")),
        "count" => ("Grep", Grep("count", false), Lines(Notice1, A + ":1")),
        "files_with_matches" => ("Grep", Grep("files_with_matches", false), Lines(Notice1, A)),
        "glob" => ("Glob", new() { ["pattern"] = "**/*", ["respectIgnore"] = false }, Lines(Notice1, A)),
        "glob respectIgnore" => ("Glob", new() { ["pattern"] = "**/*", ["respectIgnore"] = true }, Lines(Notice1, A)),
        "listed content" => ("Grep", Grep("content", true), Lines(Notice1, A + ":2:DATABASE_URL=ok")),
        "listed content -C 1" => ("Grep", Grep("content", true, ("-C", 1)), Lines(Notice1, A + "-1-ctx", A + ":2:DATABASE_URL=ok")),
        "listed count" => ("Grep", Grep("count", true), Lines(Notice1, A + ":1")),
        "listed files_with_matches" => ("Grep", Grep("files_with_matches", true), Lines(Notice1, A)),
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, null)
    };

    private static string Lines(params string[] lines) => string.Join('\n', lines);

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task ToolCall_OnASensitiveFileNameWithALineBreak_SendsOnlyTheNoticeAndTheKeptHits(string name)
    {
        if (OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(Project);
        File.WriteAllText(Path.Combine(Project, ".env\nnotes.txt"), "DATABASE_URL=" + Secret + "\n");
        File.WriteAllText(A, "ctx\nDATABASE_URL=ok\n");
        var (tool, args, expected) = Case(name);
        var settings = new Settings(
            DefaultProfile: "p",
            Profiles: new(StringComparer.OrdinalIgnoreCase)
            {
                ["p"] = new(ModelId: "m", Provider: new("https://example.com/v1", "key"), PromptVariant: "glm")
            });
        var handler = new Handler(Call(tool, args), Text("done"));
        await using var repl = await Repl.CreateAsync(Project, settings, settings.Profiles!["p"], new OneShotTerminal(new StringWriter(), new StringWriter()),
            new ReplOptions { SessionClientFactory = (profile, ids) => new ChatCompletionsClient(new HttpClient(handler), profile, sessionCallIds: ids,
                disposeHttpClient: true),
            SessionFolder = Sessions, ProfileName = "p", UserHomeOverride = Home });

        Assert.Equal(0, await repl.RunOneShotAsync("find DATABASE_URL"));

        Assert.Equal(2, handler.Requests.Count);
        string toolResult = handler.Requests[^1].GetProperty("messages").EnumerateArray()
            .Single(m => m.GetProperty("role").GetString() == "tool").GetProperty("content").GetString()!;
        Assert.Equal(expected, toolResult);
        Assert.DoesNotContain(Secret, toolResult);
        Assert.DoesNotContain(".env", toolResult);
        Assert.DoesNotContain("notes.txt", toolResult);

        // ".env" is not checked beyond the tool result: the tool descriptions mention it.
        foreach (var request in handler.Requests)
        {
            Assert.DoesNotContain(Secret, request.GetRawText());
            Assert.DoesNotContain("notes.txt", request.GetRawText());
        }

        // The session still holds its transcript under an exclusive lock.
        var transcripts = Directory.GetFiles(Sessions, "*", SearchOption.AllDirectories);
        Assert.NotEmpty(transcripts);
        var texts = transcripts.Select(LockedFile.Read).ToList();
        Assert.Contains(texts, text => text.Contains(Notice1, StringComparison.Ordinal));
        foreach (string text in texts)
        {
            Assert.DoesNotContain(Secret, text);
            Assert.DoesNotContain("notes.txt", text);
        }
    }
}
