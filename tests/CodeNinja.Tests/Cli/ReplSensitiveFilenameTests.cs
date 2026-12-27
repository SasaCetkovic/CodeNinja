using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Providers;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// DW-155 (epic-9 retro F1): a sensitive file whose name holds a line break (LF, or U+2028 on Windows) is matched on its
/// whole name, so a model's <c>Grep</c> or <c>Glob</c> call through a session never sends its secret or any fragment of
/// its name to the provider.
/// </summary>
public sealed class ReplSensitiveFilenameTests : IDisposable
{
    private const string Secret = "NEWLINE_SECRET_SENTINEL";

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

    private static string Text(string content) => FakeChatSse.Text(content);

    private static string Call(string name, Dictionary<string, object> arguments) =>
        JsonSerializer.Serialize(new { choices = new[] { new { delta = new { tool_calls = new[]
        {
            new { index = 0, id = "call", type = "function", function = new { name, arguments = JsonSerializer.Serialize(arguments, TestJson.Options) } }
        } } } } }, TestJson.Options);

    /// <summary>The call of one row, and the lines of its result after the withheld notice.</summary>
    private (string Tool, Dictionary<string, object> Args, string[] Kept) Case(string name) => name switch
    {
        "content" => ("Grep", new() { ["pattern"] = "DATABASE_URL", ["output_mode"] = "content" }, [A + ":2:DATABASE_URL=ok"]),
        "files_with_matches" => ("Grep", new() { ["pattern"] = "DATABASE_URL", ["output_mode"] = "files_with_matches" }, [A]),
        "glob" => ("Glob", new() { ["pattern"] = "**/*", ["respectIgnore"] = false }, [A]),
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, null)
    };

    [Theory]
    [InlineData("content")]
    [InlineData("files_with_matches")]
    [InlineData("glob")]
    public async Task ToolCall_OnASensitiveFileNameWithALineBreak_SendsOnlyTheNoticeAndTheKeptHits(string name)
    {
        Directory.CreateDirectory(Project);
        // Win32 rejects literal LF in a filename. U+2028 is a legal line separator there.
        var lineBreak = OperatingSystem.IsWindows() ? '\u2028' : '\n';
        File.WriteAllText(Path.Combine(Project, $".env{lineBreak}notes.txt"), "DATABASE_URL=" + Secret + "\n");
        File.WriteAllText(A, "ctx\nDATABASE_URL=ok\n");
        var (tool, args, kept) = Case(name);
        var settings = new Settings(
            DefaultProfile: "p",
            Profiles: [
                new("p", Model: "m", Endpoint: "https://example.com/v1", ApiKey: "key", PromptVariant: "glm")
            ]);
        var handler = new Handler(Call(tool, args), Text("done"));
        await using (var repl = await TestRepl.CreateAsync(Project, settings, settings.ProfileNamed("p"), new OneShotTerminal(new StringWriter(), new StringWriter()),
            new ReplOptions { SessionClientFactory = (profile, ids) => new ChatCompletionsClient(new HttpClient(handler), profile, sessionCallIds: ids,
                disposeHttpClient: true),
            SessionFolder = Sessions, ProfileName = "p", UserHomeOverride = Home }))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("find DATABASE_URL"));
        }

        Assert.Equal(2, handler.Requests.Count);
        string toolResult = handler.Requests[^1].GetProperty("messages").EnumerateArray()
            .Single(m => m.GetProperty("role").GetString() == "tool").GetProperty("content").GetString()!;
        string[] lines = toolResult.Split('\n');
        Assert.Contains("withheld", lines[0]);
        Assert.Equal(kept, lines[1..]);
        Assert.DoesNotContain(Secret, toolResult);
        Assert.DoesNotContain(".env", toolResult);
        Assert.DoesNotContain("notes.txt", toolResult);

        // ".env" is not checked beyond the tool result: the tool descriptions mention it.
        foreach (var request in handler.Requests)
        {
            Assert.DoesNotContain(Secret, request.GetRawText());
            Assert.DoesNotContain("notes.txt", request.GetRawText());
        }

        // Read the files after disposal releases the exclusive transcript lock.
        var transcripts = Directory.GetFiles(Sessions, "*", SearchOption.AllDirectories);
        Assert.NotEmpty(transcripts);
        var texts = transcripts.Select(LockedFile.Read).ToList();
        Assert.Contains(texts, text => text.Contains("withheld", StringComparison.Ordinal));
        foreach (string text in texts)
        {
            Assert.DoesNotContain(Secret, text);
            Assert.DoesNotContain("notes.txt", text);
        }
    }
}
