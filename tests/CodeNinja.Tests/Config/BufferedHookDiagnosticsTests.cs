using CodeNinja.Config;
using Xunit;

namespace CodeNinja.Tests.Config;

public class BufferedHookDiagnosticsTests
{
    private class TestHookDiagnostics : IHookDiagnostics
    {
        public List<(string Kind, object Fields)> Entries { get; } = new();

        public void Write(string kind, object fields)
        {
            Entries.Add((kind, fields));
        }
    }

    [Fact]
    public void BufferedHookDiagnostics_BuffersEvents_AndDrainsToTarget()
    {
        var buffer = new BufferedHookDiagnostics();
        buffer.Write("hook", new { file = "f1.json", error = "err1" });
        buffer.Write("hook", new { file = "f2.json", error = "err2" });

        var target = new TestHookDiagnostics();
        buffer.DrainTo(target);

        Assert.Equal(2, target.Entries.Count);
        Assert.Equal("hook", target.Entries[0].Kind);
        Assert.Equal("hook", target.Entries[1].Kind);

        // After drain, buffer should be empty, subsequent drain does nothing
        var target2 = new TestHookDiagnostics();
        buffer.DrainTo(target2);
        Assert.Empty(target2.Entries);
    }

    [Fact]
    public void BufferedHookDiagnostics_DrainTo_NullTarget_ThrowsArgumentNullException()
    {
        var buffer = new BufferedHookDiagnostics();
        buffer.Write("hook", new { });

        Assert.Throws<ArgumentNullException>(() => buffer.DrainTo(null!));
    }

    [Fact]
    public void BufferedHookDiagnostics_ThreadSafeConcurrentWritesAndDrain()
    {
        var buffer = new BufferedHookDiagnostics();
        const int count = 100;

        Parallel.For(0, count, i =>
        {
            buffer.Write("test", new { index = i });
        });

        var target = new TestHookDiagnostics();
        buffer.DrainTo(target);

        Assert.Equal(count, target.Entries.Count);
    }
}
