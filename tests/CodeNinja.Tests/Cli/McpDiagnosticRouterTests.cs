using System.Text.Json.Nodes;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Mcp;
using CodeNinja.Session;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// The REPL's MCP diagnostics router, driven directly: a stdio server's stderr is recorded once per server and session
/// log, however many lines it writes, whether the lines come before the first bind, after it, or after a bind of the
/// same file again; a new file starts over, and other records pass through.
/// </summary>
public sealed class McpDiagnosticRouterTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("cn-mcp-router-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string[] Lines(string sessionId) => File.ReadAllLines(Path.Combine(_folder, sessionId + ".log.jsonl"))
        .Select(line => line[line.IndexOf(",\"session\"", StringComparison.Ordinal)..])
        .ToArray();

    private static string Stderr(string sessionId, string server) =>
        $$""","session":"{{sessionId}}","kind":"mcp","server":"{{server}}","reason":"server-stderr"}""";

    [Fact]
    public void StderrRecords_AreLoggedOncePerServerAndSessionLog_AcrossTheBufferAndRebinds()
    {
        var router = new Repl.McpDiagnosticRouter(new BufferedHookDiagnostics());

        router.Write("mcp", new McpStderrDiagnostic("one"));
        using (var first = new DiagnosticsLog(_folder, "s1"))
        {
            router.Bind(first);
            router.Write("mcp", new McpStderrDiagnostic("one"));
            router.Write("mcp", new McpStderrDiagnostic("one"));
            router.Write("mcp", new McpStderrDiagnostic("two"));
            router.Write("mcp", new JsonObject { ["server"] = "one", ["reason"] = "unknown-key" });
        }

        using (var again = new DiagnosticsLog(_folder, "s1"))
        {
            router.Bind(again);
            router.Write("mcp", new McpStderrDiagnostic("one"));
            router.Write("mcp", new McpStderrDiagnostic("two"));
        }

        using (var next = new DiagnosticsLog(_folder, "s2"))
        {
            router.Bind(next);
            router.Write("mcp", new McpStderrDiagnostic("one"));
            router.Write("mcp", new McpStderrDiagnostic("one"));
        }

        Assert.Equal(
            [Stderr("s1", "one"), Stderr("s1", "two"), ""","session":"s1","kind":"mcp","server":"one","reason":"unknown-key"}"""],
            Lines("s1"));
        Assert.Equal([Stderr("s2", "one")], Lines("s2"));
        Assert.Equal(8, router.StderrRecordsSeen);
    }
}
