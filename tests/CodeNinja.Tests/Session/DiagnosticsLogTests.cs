using System.Text.Json;
using CodeNinja.Session;

namespace CodeNinja.Tests.Session;

/// <summary>A4: the diagnostics log keeps its file open, and lines from several instances never collide.</summary>
public sealed class DiagnosticsLogTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("cn-diagnostics-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void Write_PutsTsSessionKindFirst_AndFieldsNeverOverrideThem()
    {
        using var log = new DiagnosticsLog(Path.Combine(_folder, "sessions"), "s1");

        log.Write("hook", new { session = "other", kind = "x", ts = "y", @event = "Stop", note = "<ü>\n", count = 2 });

        var line = File.ReadAllLines(log.FilePath).Single();
        Assert.Matches("""^\{"ts":"[^"]+","session":"s1","kind":"hook","event":"Stop","note":"\\u003C\\u00FC\\u003E\\n","count":2\}$""", line);
        Assert.True(DateTime.TryParse(JsonDocument.Parse(line).RootElement.GetProperty("ts").GetString(), out _));
    }

    [Fact]
    public void Write_NonObjectFields_WritesOnlyTheFirstThree()
    {
        using var log = new DiagnosticsLog(_folder, "s1");

        log.Write("cache", null!);
        log.Write("cache", "text");

        Assert.All(File.ReadAllLines(log.FilePath), line =>
            Assert.Equal(["ts", "session", "kind"], JsonDocument.Parse(line).RootElement.EnumerateObject().Select(p => p.Name)));
    }

    [Fact]
    public async Task TwoInstancesOnOneFile_KeepEveryLineWhole()
    {
        using var first = new DiagnosticsLog(_folder, "shared");
        using var second = new DiagnosticsLog(_folder, "shared");

        await Task.WhenAll(Enumerable.Range(0, 8).Select(worker => Task.Run(() =>
        {
            var log = worker % 2 == 0 ? first : second;
            for (var i = 0; i < 200; i++) log.Write("loop", new { worker, i, padding = new string('p', worker * 37) });
        })));

        var lines = File.ReadAllLines(first.FilePath);
        Assert.Equal(1600, lines.Length);
        var seen = lines.Select(line => JsonDocument.Parse(line).RootElement)
            .Select(e => (e.GetProperty("worker").GetInt32(), e.GetProperty("i").GetInt32())).ToHashSet();
        Assert.Equal(1600, seen.Count);
    }

    [Fact]
    public void WriteAfterDispose_StillAppends()
    {
        var log = new DiagnosticsLog(_folder, "s1");
        log.Write("a", new { n = 1 });
        log.Dispose();
        log.Write("b", new { n = 2 });
        log.Dispose();

        Assert.Equal(["a", "b"], File.ReadAllLines(log.FilePath).Select(l => JsonDocument.Parse(l).RootElement.GetProperty("kind").GetString()));
    }

    [Fact]
    public void OpenLog_LetsOthersReadAndDelete_AndARemovedFileIsCreatedAgain()
    {
        using var log = new DiagnosticsLog(_folder, "s1");
        log.Write("a", new { });

        Assert.Single(File.ReadAllLines(log.FilePath));
        Directory.Delete(_folder, true);

        log.Write("b", new { });
        log.Write("c", new { });

        Assert.Equal(["b", "c"], File.ReadAllLines(log.FilePath).Select(l => JsonDocument.Parse(l).RootElement.GetProperty("kind").GetString()));
    }
}
