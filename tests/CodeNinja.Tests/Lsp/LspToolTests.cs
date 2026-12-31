using Microsoft.Extensions.Logging.Abstractions;
using System.Diagnostics;
using System.Text.Json;
using CodeNinja.Config;
using CodeNinja.Lsp;
using CodeNinja.Tests.Search;
using CodeNinja.Tools;
using CodeNinja.Utilities;
using Microsoft.Extensions.AI;
using static CodeNinja.Tests.Lsp.FakeLspServer;

namespace CodeNinja.Tests.Lsp;

/// <summary>
/// The <c>LSP</c> tool against the fake server: every row of the spec's I/O matrix, the disk sync on the wire, readiness,
/// cancellation, restart, shutdown and the answers to the server's own requests.
/// </summary>
public sealed class LspToolTests : IDisposable
{
    private const string Greet = "package main\n\n// Greet says hello.\nfunc Greet(name string) string {\n\treturn \"hello \" + name\n}\n";
    private const string Main = "package main\n\nimport \"fmt\"\n\nfunc main() {\n\tfmt.Println(Greet(\"x\"))\n}\n";

    private readonly FakeLspServer _fake = new();

    public LspToolTests()
    {
        _fake.Write("greet.go", Greet);
        _fake.Write("main.go", Main);
    }

    public void Dispose() => _fake.Dispose();

    private Dictionary<string, object?> Args(string operation, string file, int? line = null, string? symbol = null, int? character = null)
    {
        var args = new Dictionary<string, object?> { ["operation"] = operation, ["file_path"] = _fake.PathOf(file) };
        if (line is not null) args["line"] = line;
        if (symbol is not null) args["symbol"] = symbol;
        if (character is not null) args["character"] = character;
        return args;
    }

    private async Task<string> RunAsync(Dictionary<string, object?> args, int timeout = 10, LspTimings? timings = null)
    {
        await using var manager = _fake.Manager(timeout, timings);
        return await InvokeAsync(Tool(manager), args);
    }

    private void Results(Dictionary<string, object?> results, Dictionary<string, object?>? extra = null)
    {
        var options = extra ?? [];
        options["results"] = results;
        _fake.SetOptions(options);
    }

    [Theory]
    [InlineData(AgentMode.Ask)]
    [InlineData(AgentMode.Plan)]
    [InlineData(AgentMode.Edit)]
    public async Task TheGate_LetsTheReadToolRunInEveryMode_AndInASubAgent(AgentMode mode)
    {
        await using var manager = _fake.Manager();
        var tool = Tool(manager);
        var args = new AIFunctionArguments(Args("hover", "greet.go", 4, "Greet"));

        Assert.Equal(ToolAccess.Read, ToolFunction.GetAccess(tool));
        Assert.Null(new ModeGate(_fake.Root) { Mode = mode }.Check(tool, args));
        Assert.Null(new ModeGate(_fake.Root, delegationDepth: 1) { Mode = mode }.Check(tool, args));
    }

    [Fact]
    public async Task FindReferences_ListsSortedDeduplicatedLocationsWithTheirSource_DeclarationIncluded()
    {
        Results(new()
        {
            ["textDocument/references"] = new[] { _fake.Location("main.go", 5, 13), _fake.Location("greet.go", 3, 5), _fake.Location("main.go", 5, 13) }
        });

        string result = await RunAsync(Args("findReferences", "greet.go", 4, symbol: "Greet"));

        Assert.Equal($"{_fake.PathOf("greet.go")}:4:6: func Greet(name string) string {{\n{_fake.PathOf("main.go")}:6:14: fmt.Println(Greet(\"x\"))", result);
        var request = Assert.Single(_fake.Received("textDocument/references")).GetProperty("params");
        Assert.Equal(_fake.Uri("greet.go"), request.GetProperty("textDocument").GetProperty("uri").GetString());
        Assert.Equal(3, request.GetProperty("position").GetProperty("line").GetInt32());
        Assert.Equal(5, request.GetProperty("position").GetProperty("character").GetInt32());
        Assert.True(request.GetProperty("context").GetProperty("includeDeclaration").GetBoolean());
    }

    [Fact]
    public async Task NothingFound_SaysSoForTheOperationAndPosition()
    {
        Results(new()
        {
            ["textDocument/references"] = Array.Empty<object>(),
            ["textDocument/definition"] = null,
            ["textDocument/hover"] = null,
            ["textDocument/documentSymbol"] = Array.Empty<object>(),
            ["workspace/symbol"] = Array.Empty<object>(),
            ["textDocument/prepareCallHierarchy"] = null
        });
        string greet = _fake.PathOf("greet.go");
        await using var manager = _fake.Manager();
        var tool = Tool(manager);

        Assert.Equal($"No references found at {greet}:4:6", await InvokeAsync(tool, Args("findReferences", "greet.go", 4, character: 6)));
        Assert.Equal($"No definition found at {greet}:4:6", await InvokeAsync(tool, Args("goToDefinition", "greet.go", 4, character: 6)));
        Assert.Equal($"No hover information found at {greet}:4:6", await InvokeAsync(tool, Args("hover", "greet.go", 4, character: 6)));
        Assert.Equal($"No symbols found in {greet}", await InvokeAsync(tool, Args("documentSymbol", "greet.go")));
        var query = Args("workspaceSymbol", "greet.go");
        query["query"] = "Nope";
        Assert.Equal("No symbols found for query 'Nope'", await InvokeAsync(tool, query));
        Assert.Equal($"No call hierarchy item found at {greet}:4:6", await InvokeAsync(tool, Args("incomingCalls", "greet.go", 4, character: 6)));
    }

    [Fact]
    public async Task MissingServer_NamesTheCommandAndTheSetting_AndStartsNothing()
    {
        await using var manager = new LspManager(_fake.Root, null, _ => null);

        string result = await InvokeAsync(Tool(manager), Args("hover", "greet.go", 4, "Greet"));

        Assert.Equal("error: the Go language server 'gopls' was not found on PATH; install it or set lsp.servers.go in settings", result);
    }

    [Fact]
    public async Task UnsupportedFile_ListsTheSupportedLanguages()
    {
        string notes = _fake.Write("notes.md", "# notes\n");
        await using var manager = _fake.Manager();

        string result = await InvokeAsync(Tool(manager), Args("documentSymbol", "notes.md"));

        Assert.Equal($"error: LSP supports C#, Go, Python, Rust, TypeScript/TSX and JavaScript/JSX files: {notes}", result);
        Assert.Empty(_fake.Messages);
    }

    [Fact]
    public async Task AbsentCapability_NamesTheServerAndTheOperation()
    {
        _fake.SetOptions(new() { ["capabilities"] = new Dictionary<string, object?> { ["definitionProvider"] = true, ["implementationProvider"] = false } });

        string result = await RunAsync(Args("goToImplementation", "greet.go", 4, "Greet"));

        Assert.Equal("error: the Go language server (python3) does not support goToImplementation", result);
        Assert.Empty(_fake.Received("textDocument/implementation"));
    }

    [Fact]
    public async Task InitializeError_IsTheResult_AndTheNextCallStartsAgain()
    {
        _fake.SetOptions(new() { ["initError"] = "cannot load workspace" });
        await using var manager = _fake.Manager();
        var tool = Tool(manager);

        Assert.Equal("error: the Go language server (python3) failed to start: cannot load workspace", await InvokeAsync(tool, Args("hover", "greet.go", 4, "Greet")));

        _fake.SetOptions(new() { ["results"] = new Dictionary<string, object?> { ["textDocument/hover"] = new { contents = "func Greet" } } });
        Assert.Equal("func Greet", await InvokeAsync(tool, Args("hover", "greet.go", 4, "Greet")));
        Assert.Equal(2, _fake.Events("start").Length);
    }

    [Fact]
    public async Task ServerThatExitsAtStart_QuotesItsStderrTail()
    {
        _fake.SetOptions(new() { ["exitAtStart"] = "fatal: no go.mod found" });

        string result = await RunAsync(Args("hover", "greet.go", 4, "Greet"));

        Assert.StartsWith("error: the Go language server (python3) exited: ", result);
        Assert.Contains("fatal: no go.mod found", result);
        Assert.DoesNotContain('\n', result);
    }

    [Fact]
    public async Task Timeout_IsTheResult_CancelsTheRequest_AndKeepsTheServerUp()
    {
        Results(new() { ["textDocument/hover"] = new { contents = "func Greet" } }, new() { ["hangOn"] = "textDocument/definition" });
        await using var manager = _fake.Manager(timeout: 1);
        var tool = Tool(manager);

        // The deadline must cancel an in-flight definition request, not the initial project scan or handshake.
        var server = await manager.GetServerAsync(manager.ServerFor("main.go")!, _fake.PathOf("main.go"), CancellationToken.None);
        await server.WaitUntilReadyAsync(CancellationToken.None);
        Assert.Equal("error: the Go language server did not answer within 1 s", await InvokeAsync(tool, Args("goToDefinition", "main.go", 6, "Greet")));
        Assert.Equal("func Greet", await InvokeAsync(tool, Args("hover", "greet.go", 4, "Greet")));

        long id = Assert.Single(_fake.Received("textDocument/definition")).GetProperty("id").GetInt64();
        Assert.Equal(id, Assert.Single(_fake.Received("$/cancelRequest")).GetProperty("params").GetProperty("id").GetInt64());
        Assert.Single(_fake.Events("start"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StalledDocumentWrite_CancellationOrDeadlineRetiresTheServerAndTheNextCallWorks(bool cancel)
    {
        _fake.Write("large.go", new string('x', 4 * 1024 * 1024));
        _fake.SetOptions(new() { ["stallLargeFrame"] = true });
        await using var manager = _fake.Manager(timeout: cancel ? 30 : 2);
        var tool = Tool(manager);
        var server = await manager.GetServerAsync(manager.ServerFor("large.go")!, _fake.PathOf("large.go"), CancellationToken.None);
        int pid = server.ProcessId;
        using var cts = new CancellationTokenSource();
        var invocation = InvokeAsync(tool, Args("documentSymbol", "large.go"), cts.Token);
        await LspTestWait.ForAsync(() => _fake.Events("stalled-body").Length == 1);
        var bound = TimeSpan.FromSeconds(5);
        if (cancel)
        {
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => invocation.WaitAsync(bound));
        }
        else
        {
            Assert.Equal("error: the Go language server did not answer within 2 s", await invocation.WaitAsync(bound));
        }

        Assert.True(server.HasExited);
        Results(new() { ["textDocument/hover"] = new { contents = "fresh" } });
        Assert.Equal("fresh", await InvokeAsync(tool, Args("hover", "main.go", 6, "Greet")).WaitAsync(bound));
        Assert.False(ProcessRunning(pid));
        Assert.Equal(2, _fake.Events("start").Length);
        var opened = Assert.Single(_fake.Received("textDocument/didOpen"));
        Assert.Equal(_fake.Uri("main.go"), opened.GetProperty("params").GetProperty("textDocument").GetProperty("uri").GetString());
    }

    [Fact]
    public async Task Loading_TheRequestWaitsForTheProgressToEndAndTheQuietPeriod()
    {
        Results(new() { ["textDocument/definition"] = _fake.Location("greet.go", 3, 5) }, new() { ["progress"] = new object[] { new object[] { "Loading packages", 1.0 } } });

        string result = await RunAsync(Args("goToDefinition", "main.go", 6, "Greet"), timings: LspTimings.Default);

        Assert.StartsWith($"{_fake.PathOf("greet.go")}:4:6: ", result);
        double ended = Assert.Single(_fake.Events("progress-end")).GetProperty("t").GetDouble();
        double requested = Assert.Single(_fake.Received("textDocument/definition")).GetProperty("t").GetDouble();
        double initialized = Assert.Single(_fake.Received("initialized")).GetProperty("t").GetDouble();
        Assert.True(requested - ended >= 0.45, $"sent {requested - ended:F3} s after the progress ended");
        Assert.True(requested - initialized >= 0.95, $"sent {requested - initialized:F3} s after initialized");
    }

    [Fact]
    public async Task Loading_ThatOutlastsTheTimeout_NamesTheProgress()
    {
        _fake.SetOptions(new() { ["progress"] = new object[] { new object[] { "Indexing", 30 } } });

        // The first request waits a little after initialized, so the progress has surely begun.
        string result = await RunAsync(Args("goToDefinition", "main.go", 6, "Greet"), timeout: 1,
            timings: new LspTimings(TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(300)));

        Assert.Equal("error: the Go language server is still loading the project (Indexing)", result);
        Assert.Empty(_fake.Received("textDocument/definition"));
    }

    [Fact]
    public async Task ProjectFiles_ChangesGoInTheWatchedFilesNotification()
    {
        _fake.Write("go.mod", "module example.com/m\n\ngo 1.21\n");
        _fake.Write("notes.txt", "not a Go file\n");
        Results(new() { ["textDocument/hover"] = new { contents = "x" } });
        await using var manager = _fake.Manager();
        var tool = Tool(manager);
        await InvokeAsync(tool, Args("hover", "greet.go", 4, "Greet"));

        _fake.Write("go.mod", "module example.com/m\n\ngo 1.22\n\nrequire example.com/x v1.0.0\n");
        _fake.Write("go.sum", "example.com/x v1.0.0 h1:x\n");
        _fake.Write("notes.txt", "still not a Go file, now longer\n");
        await InvokeAsync(tool, Args("hover", "greet.go", 4, "Greet"));

        var changes = Assert.Single(_fake.Received("workspace/didChangeWatchedFiles")).GetProperty("params").GetProperty("changes")
            .EnumerateArray().Select(c => (c.GetProperty("uri").GetString(), c.GetProperty("type").GetInt32())).ToList();
        Assert.Equal([(_fake.Uri("go.mod"), 2), (_fake.Uri("go.sum"), 1)], changes);
    }

    [Fact]
    public async Task StaleDisk_TheServerSeesEveryEditBeforeTheRequest()
    {
        _fake.Write("old.go", "package main\n");
        Results(new() { ["textDocument/hover"] = new { contents = "x" } });
        await using var manager = _fake.Manager();
        var tool = Tool(manager);
        await InvokeAsync(tool, Args("hover", "greet.go", 4, "Greet"));

        // The open document changes; main.go changes, new.go appears and old.go goes, none of them open.
        _fake.Write("greet.go", Greet + "\nfunc Other() {}\n");
        _fake.Write("main.go", Main + "\n// edited\n");
        _fake.Write("new.go", "package main\n");
        File.Delete(_fake.PathOf("old.go"));
        await InvokeAsync(tool, Args("hover", "main.go", 6, "Greet"));

        var wire = _fake.Messages.Where(m => m.TryGetProperty("method", out _)).Select(m => m.GetProperty("method").GetString()).ToList();
        int secondRequest = wire.LastIndexOf("textDocument/hover");
        Assert.Equal(["textDocument/didChange", "workspace/didChangeWatchedFiles", "textDocument/didOpen", "textDocument/hover"], wire[(secondRequest - 3)..(secondRequest + 1)]);

        var change = Assert.Single(_fake.Received("textDocument/didChange")).GetProperty("params");
        Assert.Equal(_fake.Uri("greet.go"), change.GetProperty("textDocument").GetProperty("uri").GetString());
        Assert.Equal(2, change.GetProperty("textDocument").GetProperty("version").GetInt32());
        Assert.Equal(Greet + "\nfunc Other() {}\n", change.GetProperty("contentChanges")[0].GetProperty("text").GetString());

        var changes = Assert.Single(_fake.Received("workspace/didChangeWatchedFiles")).GetProperty("params").GetProperty("changes")
            .EnumerateArray().Select(c => (c.GetProperty("uri").GetString(), c.GetProperty("type").GetInt32())).ToList();
        Assert.Equal([(_fake.Uri("main.go"), 2), (_fake.Uri("new.go"), 1), (_fake.Uri("old.go"), 3)], changes);

        var opened = _fake.Received("textDocument/didOpen").Select(m => m.GetProperty("params").GetProperty("textDocument")).ToList();
        Assert.Equal([_fake.Uri("greet.go"), _fake.Uri("main.go")], opened.Select(d => d.GetProperty("uri").GetString()));
        Assert.Equal("go", opened[1].GetProperty("languageId").GetString());
        Assert.Equal(Main + "\n// edited\n", opened[1].GetProperty("text").GetString());

        // Deleting an open document closes the editor buffer and invalidates the watched file, exactly once.
        File.Delete(_fake.PathOf("greet.go"));
        Assert.Equal("x", await InvokeAsync(tool, Args("hover", "main.go", 6, "Greet")));
        Assert.Equal(_fake.Uri("greet.go"), Assert.Single(_fake.Received("textDocument/didClose")).GetProperty("params").GetProperty("textDocument").GetProperty("uri").GetString());
        var deletion = Assert.Single(_fake.Received("workspace/didChangeWatchedFiles").Skip(1));
        var file = Assert.Single(deletion.GetProperty("params").GetProperty("changes").EnumerateArray());
        Assert.Equal(_fake.Uri("greet.go"), file.GetProperty("uri").GetString());
        Assert.Equal(3, file.GetProperty("type").GetInt32());

        Assert.Equal("x", await InvokeAsync(tool, Args("hover", "main.go", 6, "Greet")));
        Assert.Single(_fake.Received("textDocument/didClose"));
        Assert.Equal(2, _fake.Received("workspace/didChangeWatchedFiles").Length);
        Assert.Single(_fake.Received("textDocument/didChange"));
    }

    [Fact]
    public async Task OpenTarget_SameSizeAndTimestampEditIsSyncedOnceBeforeTheNextRequest()
    {
        Results(new() { ["textDocument/hover"] = new { contents = "x" } });
        await using var manager = _fake.Manager();
        var tool = Tool(manager);
        var path = _fake.PathOf("greet.go");
        var stamp = File.GetLastWriteTimeUtc(path);
        Assert.Equal("x", await InvokeAsync(tool, Args("hover", "greet.go", 4, "Greet")));

        var edited = Greet.Replace("Greet", "Hello", StringComparison.Ordinal);
        _fake.Write("greet.go", edited);
        File.SetLastWriteTimeUtc(path, stamp);
        Assert.Equal("x", await InvokeAsync(tool, Args("hover", "greet.go", 4, "Hello")));
        var change = Assert.Single(_fake.Received("textDocument/didChange")).GetProperty("params");
        Assert.Equal(2, change.GetProperty("textDocument").GetProperty("version").GetInt32());
        Assert.Equal(edited, change.GetProperty("contentChanges")[0].GetProperty("text").GetString());

        Assert.Equal("x", await InvokeAsync(tool, Args("hover", "greet.go", 4, "Hello")));
        Assert.Single(_fake.Received("textDocument/didChange"));
        Assert.Empty(_fake.Received("workspace/didChangeWatchedFiles"));
    }

    [SymlinkFact]
    public async Task OpenFileLink_TracksTheFinalTargetAndKeepsTheOpenedUri()
    {
        var target = _fake.Write("first.txt", "package main\n");
        var link = _fake.PathOf("source.go");
        File.CreateSymbolicLink(_fake.PathOf("via.txt"), target);
        File.CreateSymbolicLink(link, _fake.PathOf("via.txt"));
        Results(new() { ["textDocument/hover"] = new { contents = "x" } });
        await using var manager = _fake.Manager();
        var tool = Tool(manager);
        Assert.Equal("x", await InvokeAsync(tool, Args("hover", "source.go", 1, "main")));

        const string edited = "package main\nvar A = 1\n";
        const string replaced = "package main\nvar B = 2\n";
        _fake.Write("first.txt", edited);
        Assert.Equal("x", await InvokeAsync(tool, Args("hover", "main.go", 6, "Greet")));
        var other = _fake.Write("second.txt", replaced);
        File.SetLastWriteTimeUtc(other, File.GetLastWriteTimeUtc(target));
        File.Delete(_fake.PathOf("via.txt"));
        File.CreateSymbolicLink(_fake.PathOf("via.txt"), other);
        Assert.Equal("x", await InvokeAsync(tool, Args("hover", "source.go", 1, "main")));

        var updates = _fake.Received("textDocument/didChange").Select(m => m.GetProperty("params")).ToArray();
        Assert.Equal([edited, replaced], updates.Select(p => p.GetProperty("contentChanges")[0].GetProperty("text").GetString()));
        Assert.All(updates, p => Assert.Equal(_fake.Uri("source.go"), p.GetProperty("textDocument").GetProperty("uri").GetString()));
        File.Delete(other);
        Assert.Equal("x", await InvokeAsync(tool, Args("hover", "main.go", 6, "Greet")));
        var closed = Assert.Single(_fake.Received("textDocument/didClose"));
        Assert.Equal(_fake.Uri("source.go"), closed.GetProperty("params").GetProperty("textDocument").GetProperty("uri").GetString());
    }

    private Dictionary<string, object?> ParseArgs(string json)
    {
        // Replace entire JSON values so path separators and other special characters are escaped on the wire.
        json = json.Replace("\"<greet>\"", TestJson.Serialize(_fake.PathOf("greet.go")))
            .Replace("\"<missing>\"", TestJson.Serialize(_fake.PathOf("missing.go")));
        return JsonSerializer.Deserialize<Dictionary<string, object?>>(json, TestJson.Options)!;
    }

    public static TheoryData<string, string> BadArguments => new()
    {
        { """{"operation":"hover","file_path":"greet.go","line":4,"symbol":"Greet"}""", "error: file_path must be an absolute path" },
        { """{"operation":"hover","file_path":"<greet>","symbol":"Greet"}""", "error: line is required for hover" },
        { """{"operation":"hover","file_path":"<greet>","line":99,"symbol":"Greet"}""", "error: line 99 is past the end of <greet> (6 lines)" },
        { """{"operation":"hover","file_path":"<greet>","line":4,"character":34}""", "error: character 34 is past the end of line 4 of <greet> (32 characters)" },
        { """{"operation":"hover","file_path":"<greet>","line":4,"symbol":"Hello"}""", "error: symbol 'Hello' is not on line 4 of <greet>" },
        { """{"operation":"hover","file_path":"<greet>","line":4,"symbol":"Greet","character":6}""", "error: provide exactly one of character or symbol for hover" },
        { """{"operation":"incomingCalls","file_path":"<greet>","line":4}""", "error: provide exactly one of character or symbol for incomingCalls" },
        { """{"operation":"workspaceSymbol","file_path":"<greet>"}""", "error: query is required for workspaceSymbol and must not be blank" },
        { """{"operation":"documentSymbol","file_path":"<missing>"}""", "error: file not found: <missing>" },
    };

    [Theory]
    [MemberData(nameof(BadArguments))]
    public async Task BadArguments_NameTheArgument_AndStartNoServer(string json, string expected)
    {
        string greet = _fake.PathOf("greet.go"), missing = _fake.PathOf("missing.go");
        var args = ParseArgs(json);

        string result = await RunAsync(args);

        Assert.Equal(expected.Replace("<greet>", greet).Replace("<missing>", missing), result);
        Assert.Empty(_fake.Messages);
    }

    [Fact]
    public async Task Symbol_PicksItsFirstWholeWordOccurrence_ElseItsFirstOccurrence()
    {
        Assert.Equal(13, LspTool.FindSymbol("\tfmt.Println(Greet(\"x\"))", "Greet"));
        Assert.Equal(15, LspTool.FindSymbol("var Greeting = Greet()", "Greet"));
        Assert.Equal(4, LspTool.FindSymbol("var Greeting = x", "Greet"));
        Assert.Equal(-1, LspTool.FindSymbol("var x", "Greet"));

        // character is 1-based, the wire position 0-based.
        Results(new() { ["textDocument/hover"] = new { contents = "x" } });
        await RunAsync(Args("hover", "main.go", 6, character: 14));
        Assert.Equal(13, Assert.Single(_fake.Received("textDocument/hover")).GetProperty("params").GetProperty("position").GetProperty("character").GetInt32());
    }

    [Fact]
    public async Task LargeResult_ShowsTheFirst200LinesAndCountsTheRest()
    {
        _fake.Write("many.go", string.Concat(Enumerable.Range(0, 250).Select(i => $"var v{i} = Greet(\"x\")\n")));
        Results(new() { ["textDocument/references"] = Enumerable.Range(0, 250).Select(i => _fake.Location("many.go", i, 9)).ToArray() });

        string[] lines = (await RunAsync(Args("findReferences", "greet.go", 4, "Greet"))).Split('\n');

        Assert.Equal(201, lines.Length);
        Assert.Equal($"{_fake.PathOf("many.go")}:1:10: var v0 = Greet(\"x\")", lines[0]);
        Assert.Equal("… 50 more", lines[^1]);
    }

    [Fact]
    public async Task CsharpCallHierarchy_UsesTheEscapedDocumentUri_AndPreservesOpaqueData()
    {
        const string file = "Greet ü%20.cs";
        _fake.Write(file, "static void Greet() {}\n");
        string uri = _fake.Uri(file);
        string display = new Uri(uri).ToString();
        Assert.NotEqual(uri, display);
        var prepared = new { name = "Greet", kind = 6, uri = display, range = Range(0, 0, 0, 22), selectionRange = Range(0, 12, 0, 17), data = new { uri = display, id = 7 } };
        Results(new()
        {
            ["textDocument/prepareCallHierarchy"] = new[] { prepared },
            ["callHierarchy/incomingCalls"] = Array.Empty<object>(),
            ["callHierarchy/outgoingCalls"] = Array.Empty<object>()
        });
        var settings = new LspSettings(new Dictionary<string, LspServerSettings> { ["csharp"] = _fake.ServerSettings });
        await using var manager = new LspManager(_fake.Root, settings, timings: Fast);
        var tool = Tool(manager);
        foreach (string operation in new[] { "incomingCalls", "outgoingCalls" })
        {
            await InvokeAsync(tool, Args(operation, file, 1, "Greet"));
            var item = Assert.Single(_fake.Received("callHierarchy/" + operation)).GetProperty("params").GetProperty("item");
            Assert.True(JsonElement.DeepEquals(TestJson.ToElement(prepared with { uri = uri }), item), item.GetRawText());
        }
    }

    [Fact]
    public async Task Formats_HoverSymbolsCallHierarchyLinksAndForeignUris()
    {
        string greet = _fake.PathOf("greet.go"), main = _fake.PathOf("main.go");
        var greetItem = new Dictionary<string, object?>
        {
            ["name"] = "Greet", ["kind"] = 12, ["detail"] = "example.com/m", ["uri"] = _fake.Uri("greet.go"),
            ["range"] = Range(3, 0, 5, 1), ["selectionRange"] = Range(3, 5, 3, 10), ["data"] = new { id = 7 }
        };
        var mainItem = new Dictionary<string, object?>
        {
            ["name"] = "main", ["kind"] = 12, ["uri"] = _fake.Uri("main.go"), ["range"] = Range(4, 0, 6, 1), ["selectionRange"] = Range(4, 5, 4, 9)
        };
        Results(new()
        {
            ["textDocument/hover"] = new { contents = new object[] { "Greet says hello.", new { language = "go", value = "func Greet(name string) string" } } },
            ["textDocument/definition"] = new object[]
            {
                new { targetUri = _fake.Uri("greet.go"), targetRange = Range(2, 0, 5, 1), targetSelectionRange = Range(3, 5, 3, 10) },
                new { uri = "jdt://contents/rt.jar/String.class", range = Range(10, 2, 10, 8) }
            },
            ["textDocument/documentSymbol"] = new object[]
            {
                new { name = "Other", kind = 12, range = Range(7, 0, 8, 0), selectionRange = Range(7, 5, 7, 10) },
                new
                {
                    name = "Greet", kind = 12, range = Range(3, 0, 5, 1), selectionRange = Range(3, 5, 3, 10),
                    children = new object[] { new { name = "name", kind = 13, range = Range(3, 11, 3, 22), selectionRange = Range(3, 11, 3, 15) } }
                }
            },
            ["workspace/symbol"] = new object[] { new { name = "Greet", kind = 12, containerName = "example.com/m", location = _fake.Location("greet.go", 3, 5) } },
            ["textDocument/prepareCallHierarchy"] = new object[] { greetItem },
            ["callHierarchy/incomingCalls"] = new object[] { new { from = mainItem, fromRanges = new object[] { Range(5, 13, 5, 18) } } },
            ["callHierarchy/outgoingCalls"] = new object[] { new { to = mainItem, fromRanges = new object[] { Range(4, 1, 4, 2) } } }
        });
        await using var manager = _fake.Manager();
        var tool = Tool(manager);

        Assert.Equal("Greet says hello.\n\n```go\nfunc Greet(name string) string\n```", await InvokeAsync(tool, Args("hover", "greet.go", 4, "Greet")));
        Assert.Equal($"{greet}:4:6: func Greet(name string) string {{\njdt://contents/rt.jar/String.class:11:3", await InvokeAsync(tool, Args("goToDefinition", "main.go", 6, "Greet")));
        Assert.Equal($"{greet}:4-6: function Greet\n  {greet}:4-4: variable name\n{greet}:8-8: function Other", await InvokeAsync(tool, Args("documentSymbol", "greet.go")));
        var query = Args("workspaceSymbol", "greet.go");
        query["query"] = "Greet";
        Assert.Equal($"{greet}:4:6: function Greet (in example.com/m)", await InvokeAsync(tool, query));
        Assert.Equal($"{greet}:4:6: function Greet (in example.com/m)", await InvokeAsync(tool, Args("prepareCallHierarchy", "greet.go", 4, "Greet")));
        Assert.Equal($"{main}:6:14: function main: fmt.Println(Greet(\"x\"))", await InvokeAsync(tool, Args("incomingCalls", "greet.go", 4, "Greet")));
        Assert.Equal($"{main}:5:6: function main", await InvokeAsync(tool, Args("outgoingCalls", "greet.go", 4, "Greet")));

        // The first prepared item goes back as the server returned it, data included.
        var item = _fake.Received("callHierarchy/incomingCalls")[0].GetProperty("params").GetProperty("item");
        Assert.Equal(7, item.GetProperty("data").GetProperty("id").GetInt32());

        // MarkupContent, the shape servers send, gives its value as it is, trimmed.
        Results(new() { ["textDocument/hover"] = new { contents = new { kind = "markdown", value = "```go\nfunc Greet(name string) string\n```\n\nGreet says hello.\n" } } });
        Assert.Equal("```go\nfunc Greet(name string) string\n```\n\nGreet says hello.", await InvokeAsync(tool, Args("hover", "greet.go", 4, "Greet")));
    }

    [Fact]
    public async Task ServerRequests_AreAnswered_ApplyEditRefused_AndUnknownMethodsRejected()
    {
        Results(new() { ["textDocument/hover"] = new { contents = "x" } }, new()
        {
            ["serverRequests"] = new object[]
            {
                new { method = "window/workDoneProgress/create", @params = new { token = "t" } },
                new { method = "client/registerCapability", @params = new { registrations = Array.Empty<object>() } },
                new { method = "client/unregisterCapability", @params = new { unregisterations = Array.Empty<object>() } },
                new { method = "workspace/configuration", @params = new { items = new object[] { new { section = "gopls" }, new { section = "go" } } } },
                new { method = "window/showMessageRequest", @params = new { type = 1, message = "?" } },
                new { method = "workspace/applyEdit", @params = new { edit = new { } } },
                new { method = "workspace/codeLens/refresh", @params = (object?)null }
            }
        });
        await RunAsync(Args("hover", "greet.go", 4, "Greet"));

        var answers = _fake.Messages.Where(m => !m.TryGetProperty("method", out _) && m.TryGetProperty("id", out _))
            .ToDictionary(m => m.GetProperty("id").GetInt32());
        Assert.Equal(7, answers.Count);
        foreach (int id in new[] { 1001, 1002, 1003, 1005 }) Assert.Equal(JsonValueKind.Null, answers[id].GetProperty("result").ValueKind);
        Assert.Equal([JsonValueKind.Null, JsonValueKind.Null], answers[1004].GetProperty("result").EnumerateArray().Select(e => e.ValueKind));
        Assert.False(answers[1006].GetProperty("result").GetProperty("applied").GetBoolean());
        Assert.Equal(-32601, answers[1007].GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task Initialize_RunsInTheProjectRoot_WithOurProcessIdTheRootAndUtf16()
    {
        Results(new() { ["textDocument/hover"] = new { contents = "x" } });
        await RunAsync(Args("hover", "greet.go", 4, "Greet"));

        Assert.Equal(_fake.Root, Assert.Single(_fake.Events("start")).GetProperty("cwd").GetString());
        var init = Assert.Single(_fake.Received("initialize")).GetProperty("params");
        Assert.Equal(Environment.ProcessId, init.GetProperty("processId").GetInt32());
        Assert.Equal(LspUri.FromPath(_fake.Root), init.GetProperty("rootUri").GetString());
        Assert.Equal(LspUri.FromPath(_fake.Root), init.GetProperty("workspaceFolders")[0].GetProperty("uri").GetString());
        Assert.Equal("[\"utf-16\"]", init.GetProperty("capabilities").GetProperty("general").GetProperty("positionEncodings").GetRawText());
        Assert.Single(_fake.Received("initialized"));
    }

    [Fact]
    public async Task Cancel_SendsCancelRequest_AndLeavesTheServerRunning()
    {
        Results(new() { ["textDocument/hover"] = new { contents = "x" } }, new() { ["hangOn"] = "textDocument/definition" });
        await using var manager = _fake.Manager();
        var tool = Tool(manager);
        using var cancel = new CancellationTokenSource();
        var invocation = InvokeAsync(tool, Args("goToDefinition", "main.go", 6, "Greet"), cancel.Token);
        try
        {
            await LspTestWait.ForAsync(() => _fake.Received("textDocument/definition").Length > 0);
            Assert.False(invocation.IsCompleted);
        }
        finally
        {
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => invocation);
        }
        await LspTestWait.ForAsync(() => _fake.Received("$/cancelRequest").Length > 0);
        long id = Assert.Single(_fake.Received("textDocument/definition")).GetProperty("id").GetInt64();
        Assert.Equal(id, Assert.Single(_fake.Received("$/cancelRequest")).GetProperty("params").GetProperty("id").GetInt64());

        Assert.Equal("x", await InvokeAsync(tool, Args("hover", "greet.go", 4, "Greet")));
        Assert.Single(_fake.Events("start"));
    }

    [Fact]
    public async Task ServerThatCrashes_IsReported_AndStartedAgainByTheNextCall()
    {
        Results(new() { ["textDocument/hover"] = new { contents = "x" } }, new() { ["crashOn"] = "textDocument/definition" });
        await using var manager = _fake.Manager();
        var tool = Tool(manager);

        string crashed = await InvokeAsync(tool, Args("goToDefinition", "main.go", 6, "Greet"));
        Assert.StartsWith("error: the Go language server (python3) exited: ", crashed);
        Assert.Contains("crashing on textDocument/definition", crashed);

        Assert.Equal("x", await InvokeAsync(tool, Args("hover", "greet.go", 4, "Greet")));
        var pids = _fake.Events("start").Select(e => e.GetProperty("pid").GetInt32()).ToList();
        Assert.Equal(2, pids.Count);
        Assert.NotEqual(pids[0], pids[1]);
    }

    [Fact]
    public async Task ConcurrentCalls_ShareOneStart()
    {
        Results(new() { ["textDocument/hover"] = new { contents = "x" } }, new() { ["initDelay"] = 0.5 });
        await using var manager = _fake.Manager();
        var tool = Tool(manager);

        string[] results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => InvokeAsync(tool, Args("hover", "greet.go", 4, "Greet"))));

        Assert.All(results, r => Assert.Equal("x", r));
        Assert.Single(_fake.Events("start"));
        Assert.Single(_fake.Received("textDocument/didOpen"));
    }

    [Fact]
    public async Task ContentModified_IsRetriedWithinTheTimeout()
    {
        Results(new() { ["textDocument/definition"] = _fake.Location("greet.go", 3, 5) }, new() { ["contentModified"] = new Dictionary<string, int> { ["textDocument/definition"] = 2 } });

        string result = await RunAsync(Args("goToDefinition", "main.go", 6, "Greet"));

        Assert.StartsWith($"{_fake.PathOf("greet.go")}:4:6: ", result);
        Assert.Equal(3, _fake.Received("textDocument/definition").Length);
    }

    [Fact]
    public async Task Dispose_SendsShutdownThenExit_AndTheProcessIsGone()
    {
        Results(new() { ["textDocument/hover"] = new { contents = "x" } });
        var manager = _fake.Manager();
        await InvokeAsync(Tool(manager), Args("hover", "greet.go", 4, "Greet"));
        int pid = Assert.Single(_fake.Events("start")).GetProperty("pid").GetInt32();

        await manager.DisposeAsync();

        var methods = _fake.Messages.Where(m => m.TryGetProperty("method", out _)).Select(m => m.GetProperty("method").GetString()).ToList();
        Assert.Equal(["shutdown", "exit"], methods[^2..]);
        Assert.False(ProcessRunning(pid));
        Assert.Equal("error: the session is ending", await InvokeAsync(Tool(manager), Args("hover", "greet.go", 4, "Greet")));
    }

    [Fact]
    public async Task Dispose_KillsAServerThatIgnoresShutdown_WithinItsBound()
    {
        Results(new() { ["textDocument/hover"] = new { contents = "x" } }, new() { ["hangOn"] = "shutdown" });
        var manager = _fake.Manager();
        await InvokeAsync(Tool(manager), Args("hover", "greet.go", 4, "Greet"));
        int pid = Assert.Single(_fake.Events("start")).GetProperty("pid").GetInt32();

        var clock = Stopwatch.StartNew();
        await manager.DisposeAsync();

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(4), $"dispose took {clock.Elapsed}");
        Assert.False(ProcessRunning(pid));
    }

    [Fact]
    public async Task ACommandPath_IsResolvedAgainstTheProjectRoot_AndAMissingOneIsNamed()
    {
        Results(new() { ["textDocument/hover"] = new { contents = "via the wrapper" } });
        Directory.CreateDirectory(_fake.PathOf("bin"));
        string wrapper = TestScripts.WriteExecutable(_fake.PathOf("bin/fake-ls"),
            $"#!/bin/sh\nexec python3 {ShellQuote.Join(_fake.ServerSettings.Args!)} \"$@\"\n");

        _fake.Write("nested/go.mod", "module example.com/nested");
        _fake.Write("nested/greet.go", Greet);
        await using (var manager = new LspManager(_fake.Root, Settings("./bin/" + Path.GetFileName(wrapper)), timings: Fast))
        {
            Assert.Equal("via the wrapper", await InvokeAsync(Tool(manager), Args("hover", "nested/greet.go", 4, "Greet")));
            Assert.Equal(_fake.PathOf("nested"), Assert.Single(_fake.Events("start")).GetProperty("cwd").GetString());
        }

        await using (var manager = new LspManager(_fake.Root, Settings("./bin/nope"), timings: Fast))
        {
            Assert.Equal($"error: the Go language server command '{_fake.PathOf(Path.Combine("bin", "nope"))}' does not exist; fix lsp.servers.go in settings",
                await InvokeAsync(Tool(manager), Args("hover", "greet.go", 4, "Greet")));
        }

        static LspSettings Settings(string command) => new(new Dictionary<string, LspServerSettings> { ["go"] = new(command, RootMarkers: ["go.mod"]) });
    }

    private ToolInvoker Invoker() =>
        new(Path.Combine(_fake.Root, ".session"), "session", new ToolSettings(), new DisplayReadBudget(), NullLogger<ToolInvoker>.Instance, new ModeGate(_fake.Root) { Mode = AgentMode.Ask });

    /// <summary>Calls the tool through the choke point with arguments as they arrive from the model (JSON elements).</summary>
    private async Task<string> InvokeThroughChokePointAsync(AIFunction tool, Dictionary<string, object?> args)
    {
        var wire = args.ToDictionary(a => a.Key, a => (object?)JsonSerializer.SerializeToElement(a.Value, TestJson.Options));
        var context = new FunctionInvocationContext
        {
            Function = tool, Arguments = new AIFunctionArguments(wire), CallContent = new FunctionCallContent("lsp", tool.Name, wire)
        };
        return Assert.IsType<string>(await Invoker().InvokeAsync(context, CancellationToken.None));
    }

    [Fact]
    public async Task ThroughTheChokePoint_TheSchemaAcceptsWhatTheToolReads()
    {
        Results(new()
        {
            ["textDocument/references"] = new[] { _fake.Location("greet.go", 3, 5), _fake.Location("main.go", 5, 13) },
            ["textDocument/definition"] = _fake.Location("greet.go", 3, 5),
            ["workspace/symbol"] = new object[] { new { name = "Greet", kind = 12, location = _fake.Location("greet.go", 3, 5) } }
        });
        string greet = _fake.PathOf("greet.go"), main = _fake.PathOf("main.go");
        await using var manager = _fake.Manager();
        var tool = Tool(manager);

        Assert.Equal($"{greet}:4:6: func Greet(name string) string {{\n{main}:6:14: fmt.Println(Greet(\"x\"))",
            await InvokeThroughChokePointAsync(tool, Args("findReferences", "greet.go", 4, symbol: "Greet")));
        Assert.Equal($"{greet}:4:6: func Greet(name string) string {{",
            await InvokeThroughChokePointAsync(tool, Args("goToDefinition", "main.go", 6, character: 14)));
        var query = Args("workspaceSymbol", "greet.go");
        query["query"] = "Greet";
        Assert.Equal($"{greet}:4:6: function Greet", await InvokeThroughChokePointAsync(tool, query));
        Assert.Equal(13, _fake.Received("textDocument/definition")[0].GetProperty("params").GetProperty("position").GetProperty("character").GetInt32());
    }

    [Theory]
    [InlineData("""{"operation":"rename","file_path":"<greet>"}""")]
    [InlineData("""{"operation":"workspaceSymbol","file_path":"<greet>","query":"  "}""")]
    public async Task ThroughTheChokePoint_TheSchemaRejectsAnUnknownOperationAndABlankQuery(string json)
    {
        var args = ParseArgs(json);
        await using var manager = _fake.Manager();

        string result = await InvokeThroughChokePointAsync(Tool(manager), args);

        Assert.StartsWith("error: invalid arguments for LSP:", result);
        Assert.Empty(_fake.Messages);
    }

    [Fact]
    public async Task CustomServer_UsesTheNearestWorkspaceAndSendsEachExtensionsLanguageId()
    {
        Results(new() { ["textDocument/hover"] = new { contents = "custom hover" } }, new()
        {
            ["serverRequests"] = new[] { new { method = "workspace/workspaceFolders" } }
        });
        var entry = _fake.ServerSettings with
        {
            LanguageIds = new() { [".c"] = "c", [".hpp"] = "cpp" },
            RootMarkers = ["Makefile", "*.proj"]
        };
        var path = _fake.Write(".codeninja/settings.json", TestJson.Serialize(new { lsp = new { servers = new { clangd = entry } } }));
        var settings = SettingsLoader.LoadAndValidateSettingsFile(path);
        _fake.Write("lib/Makefile", "");
        _fake.Write("lib/sub/app.proj", "");
        _fake.Write("lib/sub/src/a.c", "int a;");
        _fake.Write("lib/sub/b.HPP", "int b;");
        _fake.Write("lib/main.c", "int main();");
        _fake.Write("loose/file.c", "int x;");

        await using var manager = new LspManager(_fake.Root, settings.Lsp, timings: Fast);
        var tool = Tool(manager);
        Assert.Contains(".hpp", tool.Description);
        Assert.Contains(".hpp", await InvokeAsync(tool, Args("documentSymbol", "notes.md")));
        Assert.Empty(_fake.Messages);

        async Task Hover(string file) => Assert.Equal("custom hover", await InvokeAsync(tool, Args("hover", file, 1, character: 1)));
        await Hover("lib/sub/src/a.c");
        _fake.Write("lib/sub/app.proj", "modified");
        _fake.Write("lib/other.c", "outside the active workspace");
        await Hover("lib/sub/b.HPP");

        var init = Assert.Single(_fake.Received("initialize")).GetProperty("params");
        Assert.Equal(_fake.Uri("lib/sub"), init.GetProperty("rootUri").GetString());
        Assert.True(init.GetProperty("capabilities").GetProperty("workspace").GetProperty("workspaceFolders").GetBoolean());
        var folders = init.GetProperty("workspaceFolders");
        Assert.Equal(_fake.Uri("lib/sub"), Assert.Single(folders.EnumerateArray()).GetProperty("uri").GetString());
        var answer = Assert.Single(_fake.Messages, m => m.TryGetProperty("id", out var id) && id.GetInt32() == 1001);
        Assert.True(JsonElement.DeepEquals(folders, answer.GetProperty("result")), answer.GetRawText());
        var opened = _fake.Received("textDocument/didOpen").Select(m => m.GetProperty("params").GetProperty("textDocument"));
        Assert.Equal(["c", "cpp"], opened.Select(d => d.GetProperty("languageId").GetString()));
        var changes = Assert.Single(_fake.Received("workspace/didChangeWatchedFiles")).GetProperty("params").GetProperty("changes");
        Assert.Equal(_fake.Uri("lib/sub/app.proj"), Assert.Single(changes.EnumerateArray()).GetProperty("uri").GetString());

        await Hover("lib/main.c");
        await Hover("loose/file.c");
        await Hover("lib/sub/src/a.c");
        Assert.Equal([_fake.PathOf(Path.Combine("lib", "sub")), _fake.PathOf("lib"), _fake.Root],
            _fake.Events("start").Select(m => m.GetProperty("cwd").GetString()));
    }

    [Fact]
    public async Task DirectoryMarkers_SelectSeparateWorkspaces_AndDisposeStopsBothProcesses()
    {
        Results(new() { ["textDocument/hover"] = new { contents = "ok" } });
        var entry = _fake.ServerSettings with
        {
            LanguageIds = new() { [".swift"] = "swift" },
            RootMarkers = [".git", "*.xcodeproj", "buildServer.json"]
        };
        Directory.CreateDirectory(_fake.PathOf("repo/.git"));
        Directory.CreateDirectory(_fake.PathOf("repo/app/App.xcodeproj"));
        _fake.Write("repo/lib/lib.swift", "let x = 1");
        _fake.Write("repo/app/src/main.swift", "let y = 2");

        int[] pids;
        await using (var manager = new LspManager(_fake.Root, new LspSettings(new() { ["swift"] = entry }), timings: Fast))
        {
            var tool = Tool(manager);
            async Task Hover(string file) => Assert.Equal("ok", await InvokeAsync(tool, Args("hover", file, 1, character: 1)));
            await Hover("repo/lib/lib.swift");
            await Hover("repo/app/src/main.swift");
            Assert.Equal([_fake.Uri("repo"), _fake.Uri("repo/app")], _fake.Received("initialize").Select(m => m.GetProperty("params").GetProperty("rootUri").GetString()));

            // A new marker directory and its unrelated contents aren't watched files.
            _fake.Write("repo/app/Other.xcodeproj/project.pbxproj", "{}");
            _fake.Write("repo/app/buildServer.json", "{}");
            _fake.Write("repo/app/src/new.swift", "let z = 3");
            _fake.Write("repo/outside.swift", "let w = 4");
            await Hover("repo/app/src/main.swift");
            var changes = Assert.Single(_fake.Received("workspace/didChangeWatchedFiles")).GetProperty("params").GetProperty("changes");
            Assert.Equal([_fake.Uri("repo/app/buildServer.json"), _fake.Uri("repo/app/src/new.swift")], changes.EnumerateArray().Select(c => c.GetProperty("uri").GetString()));

            var starts = _fake.Events("start");
            Assert.Equal([_fake.PathOf("repo"), _fake.PathOf(Path.Combine("repo", "app"))], starts.Select(m => m.GetProperty("cwd").GetString()));
            pids = starts.Select(m => m.GetProperty("pid").GetInt32()).ToArray();
            Assert.NotEqual(pids[0], pids[1]);
            Assert.All(pids, pid => Assert.True(ProcessRunning(pid)));
        }

        var messages = _fake.Messages;
        Assert.All(pids, pid =>
        {
            Assert.False(ProcessRunning(pid));
            var last = messages.Where(m => m.GetProperty("pid").GetInt32() == pid).TakeLast(2);
            Assert.Equal(["shutdown", "exit"], last.Select(m => m.GetProperty("method").GetString()));
        });
    }

    [Fact]
    public async Task ExplicitMapping_OnlyTheNewOwnerOpensAndWatchesJavaScript()
    {
        Results(new() { ["textDocument/hover"] = new { contents = "built-in" } });
        using var custom = new FakeLspServer(new() { ["results"] = new Dictionary<string, object?> { ["textDocument/hover"] = new { contents = "custom" } } });
        var servers = new
        {
            typescript = new { command = _fake.ServerSettings.Command, args = _fake.ServerSettings.Args },
            javascript = new { command = custom.ServerSettings.Command, args = custom.ServerSettings.Args, languageIds = new Dictionary<string, string> { [".JS"] = "customJS" } }
        };
        var path = _fake.Write(".codeninja/settings.json", TestJson.Serialize(new { lsp = new { servers } }));
        var settings = SettingsLoader.LoadAndValidateSettingsFile(path);
        _fake.Write("main.ts", "let x = 1;");
        _fake.Write("main.js", "let y = 2;");
        await using var manager = new LspManager(_fake.Root, settings.Lsp, timings: Fast);
        var tool = Tool(manager);

        await HoverBothAsync();
        _fake.Write("other.ts", "let z = 3;");
        _fake.Write("other.js", "let w = 4;");
        await HoverBothAsync();

        AssertOwnership(_fake, "ts", "typescript");
        AssertOwnership(custom, "js", "customJS");

        async Task HoverBothAsync()
        {
            Assert.Equal("built-in", await InvokeAsync(tool, Args("hover", "main.ts", 1, character: 1)));
            Assert.Equal("custom", await InvokeAsync(tool, Args("hover", "main.js", 1, character: 1)));
        }

        void AssertOwnership(FakeLspServer server, string extension, string languageId)
        {
            var opened = Assert.Single(server.Received("textDocument/didOpen")).GetProperty("params").GetProperty("textDocument");
            Assert.Equal(_fake.Uri($"main.{extension}"), opened.GetProperty("uri").GetString());
            Assert.Equal(languageId, opened.GetProperty("languageId").GetString());
            var changes = Assert.Single(server.Received("workspace/didChangeWatchedFiles")).GetProperty("params").GetProperty("changes");
            Assert.Equal(_fake.Uri($"other.{extension}"), Assert.Single(changes.EnumerateArray()).GetProperty("uri").GetString());
        }
    }

    [SymlinkFact]
    public async Task RootMarkers_DoNotSelectWorkspacesOutsideTheProjectOrThroughDirectoryLinks()
    {
        using var other = new FakeLspServer();
        other.Write("go.mod", "module example.com/other");
        var file = other.Write("main.go", Main);
        Directory.CreateSymbolicLink(_fake.PathOf("linked"), other.Root);
        Results(new() { ["textDocument/hover"] = new { contents = "ok" } });
        var entry = _fake.ServerSettings with { RootMarkers = ["go.mod"] };
        await using var manager = new LspManager(_fake.Root, new LspSettings(new() { ["go"] = entry }), timings: Fast);
        var tool = Tool(manager);

        Assert.Equal("ok", await InvokeAsync(tool, Args("hover", file, 6, "Greet")));
        Assert.Equal("ok", await InvokeAsync(tool, Args("hover", "linked/main.go", 6, "Greet")));
        Assert.Equal(_fake.Root, Assert.Single(_fake.Events("start")).GetProperty("cwd").GetString());
    }

    [Fact]
    public async Task ProjectSettings_StartTheConfiguredServerInTheProjectRoot()
    {
        Results(new() { ["textDocument/hover"] = new { contents = "from the fake" } });
        var server = _fake.ServerSettings;
        _fake.Write(".codeninja/settings.json", JsonSerializer.Serialize(new { lsp = new { servers = new { go = new { command = server.Command, args = server.Args } } } }, TestJson.Options));
        string home = Directory.CreateTempSubdirectory("cn-lsp-home-").FullName;
        try
        {
            var settings = SinkLoggers.UnloggedSettings.Load(_fake.Root, xdgConfigHomeOverride: Path.Combine(home, "xdg"), userHomeOverride: home, stderr: TextWriter.Null);
            await using var manager = new LspManager(_fake.Root, settings.Lsp, timings: Fast);

            Assert.Equal("from the fake", await InvokeAsync(Tool(manager), Args("hover", "greet.go", 4, "Greet")));
            Assert.Equal(_fake.Root, Assert.Single(_fake.Events("start")).GetProperty("cwd").GetString());
        }
        finally
        {
            Directory.Delete(home, true);
        }
    }
}
