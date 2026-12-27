using System.Text.Json;
using System.Text.Json.Nodes;
using CodeNinja.Config;
using CodeNinja.Providers;
using CodeNinja.Session;

namespace CodeNinja.Tests.Session;

/// <summary>A4: lines that several diagnostics log instances write to one file never collide.</summary>
public sealed class DiagnosticsLogTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("cn-diagnostics-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public async Task TwoInstancesOnOneFile_KeepEveryLineWhole()
    {
        using var first = new DiagnosticsLog(_folder, "shared");
        using var second = new DiagnosticsLog(_folder, "shared");

        await Task.WhenAll(Enumerable.Range(0, 8).Select(worker => Task.Run(() =>
        {
            var log = worker % 2 == 0 ? first : second;
            for (var i = 0; i < 200; i++) log.Write("loop", new JsonObject { ["worker"] = worker, ["i"] = i, ["padding"] = new string('p', worker * 37) });
        })));

        var lines = LockedFile.ReadAllLines(first.FilePath);
        Assert.Equal(1600, lines.Length);
        var seen = lines.Select(line => JsonDocument.Parse(line).RootElement)
            .Select(e => (e.GetProperty("worker").GetInt32(), e.GetProperty("i").GetInt32())).ToHashSet();
        Assert.Equal(1600, seen.Count);
    }

    [Fact]
    public void JsonObjectFields_FollowTsSessionAndKind_InTheirOrder_AndNeverReplaceThem()
    {
        using var log = new DiagnosticsLog(_folder, "s1");

        log.Write("loop", new JsonObject
        {
            ["zeta"] = 1,
            ["kind"] = "other",
            ["alpha"] = "é <a>",
            ["ts"] = "earlier",
            ["nested"] = new JsonObject { ["b"] = true, ["list"] = new JsonArray("x", 2) },
            ["session"] = "other",
            ["none"] = null
        });

        var line = Assert.Single(LockedFile.ReadAllLines(log.FilePath));
        var root = JsonDocument.Parse(line).RootElement;
        Assert.Equal(["ts", "session", "kind", "zeta", "alpha", "nested", "none"], root.EnumerateObject().Select(p => p.Name));
        Assert.True(DateTime.TryParse(root.GetProperty("ts").GetString(), out _));
        Assert.EndsWith(
            ""","session":"s1","kind":"loop","zeta":1,"alpha":"\u00E9 \u003Ca\u003E","nested":{"b":true,"list":["x",2]},"none":null}""",
            line);
    }

    [Fact]
    public void DiagnosticFieldsRecord_WritesCamelCaseNames_AndLeavesOutANullError()
    {
        using var log = new DiagnosticsLog(_folder, "s1");

        log.Write("provider", new ProviderCallRecord("m", "ok", "stop", 300, 256, 40, null));
        log.Write("provider", new ProviderCallRecord("m", "error", null, null, null, null, null, Error: "boom"));

        var lines = LockedFile.ReadAllLines(log.FilePath);
        Assert.Equal(2, lines.Length);
        Assert.All(lines, l => Assert.StartsWith("{\"ts\":\"", l));
        Assert.EndsWith(
            ""","session":"s1","kind":"provider","model":"m","outcome":"ok","finishReason":"stop","inputTokens":300,"cachedInputTokens":256,"outputTokens":40,"reasoningTokens":null}""",
            lines[0]);
        Assert.EndsWith(
            ""","session":"s1","kind":"provider","model":"m","outcome":"error","finishReason":null,"inputTokens":null,"cachedInputTokens":null,"outputTokens":null,"reasoningTokens":null,"error":"boom"}""",
            lines[1]);
    }

    [Fact]
    public void DiscardedAttempt_WritesTheRetryLine_WithItsCallsNested()
    {
        using var log = new DiagnosticsLog(_folder, "s1");

        log.Write("retry", new DiscardedAttempt("msg_1", 1, "unknown tool 'Nope'", "tool_calls", "text", "thought",
            [new DiscardedCall("call_0", "Nope", """{"x":1}""")]));

        var line = Assert.Single(LockedFile.ReadAllLines(log.FilePath));
        Assert.StartsWith("{\"ts\":\"", line);
        Assert.EndsWith(
            ""","session":"s1","kind":"retry","messageId":"msg_1","attempt":1,"reason":"unknown tool \u0027Nope\u0027","finishReason":"tool_calls","text":"text","reasoning":"thought","calls":[{"callId":"call_0","name":"Nope","arguments":"{\u0022x\u0022:1}"}]}""",
            line);
    }

    [Fact]
    public void NullRecord_IsSwallowed_AndWritesNoLine()
    {
        using var log = new DiagnosticsLog(_folder, "s1");

        log.Write("provider", (IDiagnosticFields)null!);
        log.Write("loop", new JsonObject { ["after"] = true });

        var line = Assert.Single(LockedFile.ReadAllLines(log.FilePath));
        Assert.EndsWith(""","kind":"loop","after":true}""", line);
    }
}
