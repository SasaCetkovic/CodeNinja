using System.Text.Json;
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
            for (var i = 0; i < 200; i++) log.Write("loop", new { worker, i, padding = new string('p', worker * 37) });
        })));

        var lines = File.ReadAllLines(first.FilePath);
        Assert.Equal(1600, lines.Length);
        var seen = lines.Select(line => JsonDocument.Parse(line).RootElement)
            .Select(e => (e.GetProperty("worker").GetInt32(), e.GetProperty("i").GetInt32())).ToHashSet();
        Assert.Equal(1600, seen.Count);
    }
}
