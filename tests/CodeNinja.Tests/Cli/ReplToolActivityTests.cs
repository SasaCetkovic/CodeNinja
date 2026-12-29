using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Providers;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// FR21 through the REPL: tool lines, outcomes and diffs on the terminal, never in the transcript (NFR18).
/// </summary>
public sealed class ReplToolActivityTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-activity-repl-").FullName;
    private readonly StringWriter _stdout = new();
    private readonly StringWriter _stderr = new();

    private string Project => Path.Combine(_root, "project");
    private string Sessions => Path.Combine(_root, "sessions");

    public ReplToolActivityTests()
    {
        Directory.CreateDirectory(Project);
        Directory.CreateDirectory(Path.Combine(_root, "home"));
        Directory.CreateDirectory(Path.Combine(_root, "config"));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private sealed class ScriptedHandler(params string[][] responses) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            int index;
            string body = await request.Content!.ReadAsStringAsync(cancellationToken);
            lock (Bodies)
            {
                Bodies.Add(body);
                index = Bodies.Count - 1;
            }
            var chunks = index < responses.Length ? responses[index] : [Content("extra")];
            var sse = string.Concat(chunks.Select(c => $"data: {c}\n\n")) + "data: [DONE]\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        }
    }

    private static string Content(string text) => FakeChatSse.Text(text);

    private static string ToolCall(string id, string name, object arguments) =>
        FakeChatSse.ToolCall(name, arguments, id, finishReason: "tool_calls");

    private static Settings CreateSettings() => new(
        DefaultProfile: "p",
        Profiles: [
            new Profile("p", Model: "m", Endpoint: "https://p.example.com", ApiKey: "k", PromptVariant: "glm")
        ],
        Tools: new ToolSettings(MaxIterations: 10, Shell: Shells.Bash),
        Jev: new JevSettings(ApiKey: ""));

    private async Task<Repl> CreateReplAsync(ScriptedHandler handler, ITerminal terminal)
    {
        var settings = CreateSettings();
        return await TestRepl.CreateAsync(Project, settings, settings.ProfileNamed("p"), terminal, new ReplOptions {
            ClientFactory = p => new ChatCompletionsClient(new HttpClient(handler), p), SessionFolder = Sessions,
            ProfileName = "p", InitialMode = AgentMode.Edit, JsonLines = (terminal as OneShotTerminal)?.JsonLines,
            UserHomeOverride = Path.Combine(_root, "home"), XdgConfigHomeOverride = Path.Combine(_root, "config") });
    }

    // Just wide enough for "Read src/a.txt", but narrower than the first Bash line.
    private ConsoleTerminal Interactive(string input) => new(new StringReader(input), _stdout, _stderr, width: 14);

    // A real terminal echoes the typed prompt and its Enter, so the line after the prompt starts a new screen line; the
    // captured stdout has no echo, so the prompt is dropped here.
    private static string[] Lines(StringWriter writer) =>
        writer.ToString().Replace("\r\n", "\n").Split('\n')
            .Select(Prompts.StripOne).ToArray();

    /// <summary>Asserts that <paramref name="expected"/> appear in <paramref name="lines"/> as consecutive lines.</summary>
    private static void AssertConsecutive(string[] lines, params string[] expected)
    {
        for (int i = 0; i + expected.Length <= lines.Length; i++)
        {
            if (lines.Skip(i).Take(expected.Length).SequenceEqual(expected)) return;
        }
        Assert.Fail("Lines not found in order:\n" + string.Join("\n", expected) + "\n--- in ---\n" + string.Join("\n", lines));
    }

    private string WriteFile(string relative, string text)
    {
        string path = Path.Combine(Project, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    /// <summary>
    /// One edit-mode turn that reads, greps, runs a two-line command and edits; returns the handler and the session file.
    /// </summary>
    private async Task<(ScriptedHandler Handler, string SessionFile)> RunEditTurnAsync()
    {
        string file = WriteFile(Path.Combine("src", "a.txt"), "one\ntwo\nthree\n");
        var handler = new ScriptedHandler(
            [Content("Looking."), ToolCall("c1", "Read", new { file_path = file })],
            [ToolCall("c2", "Grep", new { pattern = "two" })],
            [ToolCall("c3", "Bash", new { command = "  echo 'hi'\necho there" })],
            [ToolCall("c4", "Edit", new { file_path = file, old_string = "two", new_string = "TWO" })],
            [Content("Done.")]);
        await using (var repl = await CreateReplAsync(handler, Interactive("fix it\n/exit\n")))
            Assert.Equal(0, await repl.RunAsync());

        Assert.Equal("one\nTWO\nthree\n", File.ReadAllText(file));
        return (handler, SessionFiles.Single(Sessions));
    }

    [Fact]
    public async Task InteractiveEditTurnShowsEachCallInOrderAndTheEditsDiff()
    {
        await RunEditTurnAsync();

        var lines = Lines(_stdout);
        // The streamed text ends its own line before the first tool line.
        Assert.EndsWith("Looking.", lines[Array.IndexOf(lines, "Read src/a.txt") - 1]);
        var activity = lines.Where(line => Regex.IsMatch(line, "^(Read|Grep|Bash|Edit) |^  ")).ToArray();
        Assert.Equal(
            ["Read src/a.txt", "Grep two", "Bash   echo 'hi'", "  echo there", "Edit src/a.txt",
             "  @@ -1,3 +1,3 @@", "   one", "  -two", "  +TWO", "   three"],
            activity);
        AssertConsecutive(lines, "Edit src/a.txt", "  @@ -1,3 +1,3 @@", "   one", "  -two", "  +TWO", "   three");
        Assert.DoesNotContain("Read ", _stderr.ToString());
    }

    [Fact]
    public async Task ToolResultsAndRequestsCarryNoDisplayText()
    {
        var (handler, sessionFile) = await RunEditTurnAsync();

        // The follow-up request after the edit carries every result exactly as the session recorded it.
        using var last = JsonDocument.Parse(handler.Bodies[^1]);
        var sent = last.RootElement.GetProperty("messages").EnumerateArray()
            .Where(m => m.GetProperty("role").GetString() == "tool")
            .ToDictionary(m => m.GetProperty("tool_call_id").GetString()!, m => m.GetProperty("content").GetString()!);
        var stored = SessionFiles.Transcript(sessionFile)
            .SelectMany(message => message.Contents.OfType<FunctionResultContent>())
            .ToDictionary(result => result.CallId,
                result => result.Result is JsonElement element ? element.GetString()! : (string)result.Result!);
        Assert.Equal(["c1", "c2", "c3", "c4"], sent.Keys);
        Assert.Equal(stored, sent);
        Assert.Contains("two", sent["c1"]);
        Assert.StartsWith("hi\nthere\n", sent["c3"]);

        string[] display = ["Read src/a.txt", "Grep two", "Bash   echo 'hi'", "  echo there", "Edit src/a.txt", "@@ -1,3 +1,3 @@", "  -two", "  +TWO"];
        foreach (string text in handler.Bodies.Append(File.ReadAllText(sessionFile)))
        {
            string decoded = JsonDecoded(text);
            Assert.All(display, shown => Assert.DoesNotContain(shown, decoded));
        }
    }

    /// <summary>The text of every JSON string in each line of <paramref name="jsonLines"/>, so escapes cannot hide a match.</summary>
    private static string JsonDecoded(string jsonLines)
    {
        var builder = new StringBuilder();
        void Walk(JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.String: builder.Append(element.GetString()).Append((char)1); break;
                case JsonValueKind.Object: foreach (var p in element.EnumerateObject()) Walk(p.Value); break;
                case JsonValueKind.Array: foreach (var item in element.EnumerateArray()) Walk(item); break;
            }
        }
        foreach (string line in jsonLines.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            using var doc = JsonDocument.Parse(line);
            Walk(doc.RootElement);
        }
        return builder.ToString();
    }

    [Fact]
    public async Task JsonLinesKeepTheOriginalCommandWhileStderrShowsEverySanitizedLine()
    {
        const string command = "echo 'longer than the terminal'\necho '語😀\u001b[31m'";
        var handler = new ScriptedHandler([ToolCall("c1", "Bash", new { command })], [Content("Done.")]);
        using var terminal = new OneShotTerminal(_stdout, _stderr, width: 10, jsonLines: new JsonLinesOutput(_stdout));
        await using var repl = await CreateReplAsync(handler, terminal);

        Assert.Equal(0, await repl.RunOneShotAsync("go"));

        Assert.Equal(["Bash echo 'longer than the terminal'", "  echo '語😀_[31m'", ""], Lines(_stderr));
        var events = _stdout.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => JsonElement.Parse(line));
        var call = Assert.Single(events, e => e.GetProperty("type").GetString() == "toolCall");
        Assert.Equal(command, call.GetProperty("input").GetProperty("command").GetString());
    }

    [Fact]
    public async Task OneShotRunWritesToolActivityToStderrAndOnlyTheAnswerToStdout()
    {
        string file = WriteFile("a.txt", "x\n");
        var handler = new ScriptedHandler(
            [ToolCall("c1", "Read", new { file_path = file })],
            [ToolCall("c2", "Edit", new { file_path = file, old_string = "x", new_string = "y" })],
            [Content("All done.")]);
        using var terminal = new OneShotTerminal(_stdout, _stderr);
        await using var repl = await CreateReplAsync(handler, terminal);

        Assert.Equal(0, await repl.RunOneShotAsync("go"));

        Assert.Equal("All done." + Environment.NewLine, _stdout.ToString());
        Assert.Equal(["Read a.txt", "Edit a.txt", "  @@ -1 +1 @@", "  -x", "  +y", ""], Lines(_stderr));
    }
}
