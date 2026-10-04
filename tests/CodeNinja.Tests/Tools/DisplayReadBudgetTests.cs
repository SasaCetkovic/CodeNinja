using System.Diagnostics;
using System.Text;
using CodeNinja.Tools;

namespace CodeNinja.Tests.Tools;

/// <summary>
/// DW-168: the limits on display-only reads of a <c>Write</c>/<c>Edit</c> target.
/// </summary>
public sealed class DisplayReadBudgetTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-display-read-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string WriteBytes(string name, byte[] bytes)
    {
        string path = Path.Combine(_root, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    [Fact]
    public void DefaultsAreFiveSecondsOneMebibyteAndFourReads()
    {
        var budget = new DisplayReadBudget();
        Assert.Equal(TimeSpan.FromSeconds(5), budget.Timeout);
        Assert.Equal(1_048_576, budget.MaxBytes);
        Assert.Equal(4, budget.MaxOutstanding);
        Assert.Equal(0, budget.Outstanding);
        Assert.Same(DisplayReadBudget.Shared, DisplayReadBudget.Shared);
        Assert.Equal(TimeSpan.FromSeconds(5), DisplayReadBudget.Shared.Timeout);
        Assert.Equal(1_048_576, DisplayReadBudget.Shared.MaxBytes);
        Assert.Equal(4, DisplayReadBudget.Shared.MaxOutstanding);

        var custom = new DisplayReadBudget(TimeSpan.FromMilliseconds(200), maxBytes: 0, maxOutstanding: 0);
        Assert.Equal(TimeSpan.FromMilliseconds(200), custom.Timeout);
        Assert.Equal(0, custom.MaxBytes);
        Assert.Equal(0, custom.MaxOutstanding);
    }

    [Fact]
    public void ANonPositiveTimeoutOrANegativeLimitThrows()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new DisplayReadBudget(TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DisplayReadBudget(TimeSpan.FromSeconds(-1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DisplayReadBudget(Timeout.InfiniteTimeSpan));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DisplayReadBudget(maxBytes: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DisplayReadBudget(maxOutstanding: -1));
    }

    [Fact]
    public async Task TextIsDecodedLikeFileReadAllText()
    {
        var budget = new DisplayReadBudget();
        byte[][] inputs =
        [
            Encoding.UTF8.GetBytes("plain é\n"),
            [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes("bom é\n")],
            [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes("utf-16le é\n")],
            [.. Encoding.BigEndianUnicode.GetPreamble(), .. Encoding.BigEndianUnicode.GetBytes("utf-16be é\n")],
            [.. Encoding.UTF32.GetPreamble(), .. Encoding.UTF32.GetBytes("utf-32le é\n")],
            [0x61, 0xff, 0xfe, 0x62, 0xc3],
            [],
        ];
        for (int i = 0; i < inputs.Length; i++)
        {
            string path = WriteBytes($"f{i}.txt", inputs[i]);
            Assert.Equal((true, File.ReadAllText(path)), await budget.TryReadTextAsync(path, missingIsNull: false, CancellationToken.None));
            Assert.Equal(0, budget.Outstanding);
        }
    }

    [Fact]
    public async Task AMissingFileIsNullOnlyWhenAsked()
    {
        var budget = new DisplayReadBudget();
        string missing = Path.Combine(_root, "missing.txt");
        Assert.Equal((true, null), await budget.TryReadTextAsync(missing, missingIsNull: true, CancellationToken.None));
        Assert.Equal((false, null), await budget.TryReadTextAsync(missing, missingIsNull: false, CancellationToken.None));
        Assert.Equal(0, budget.Outstanding);
    }

    [Fact]
    public async Task ASeekableFileOverTheCapFailsAndOneAtTheCapIsRead()
    {
        var budget = new DisplayReadBudget(maxBytes: 8);
        string atCap = WriteBytes("at.txt", "12345678"u8.ToArray());
        string overCap = WriteBytes("over.txt", "123456789"u8.ToArray());

        Assert.Equal((true, "12345678"), await budget.TryReadTextAsync(atCap, missingIsNull: true, CancellationToken.None));
        Assert.Equal((false, null), await budget.TryReadTextAsync(overCap, missingIsNull: true, CancellationToken.None));
        Assert.Equal(0, budget.Outstanding);
    }

    [Theory]
    [InlineData(8, true)]
    [InlineData(9, false)]
    public async Task ANonSeekableFileFailsOnceMoreThanTheCapIsRead(int written, bool ok)
    {
        if (OperatingSystem.IsWindows()) return;
        string fifo = await TestFifo.CreateAsync(Path.Combine(_root, "pipe.txt"));
        var budget = new DisplayReadBudget(TimeSpan.FromSeconds(10), maxBytes: 8);

        var read = budget.TryReadTextAsync(fifo, missingIsNull: false, CancellationToken.None);
        // The read is the FIFO's reader, so this writer's open does not block for long.
        await Task.Run(() =>
        {
            using var writer = new FileStream(fifo, FileMode.Open, FileAccess.Write);
            writer.Write(Encoding.ASCII.GetBytes(new string('x', written)));
        }).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(ok ? (true, new string('x', written)) : (false, null), await read.WaitAsync(TimeSpan.FromSeconds(10)));
        await TestFifo.WaitForOutstandingAsync(budget, 0);
    }

    [Fact]
    public async Task CancellingARunningReadEndsTheWaitWhileTheReadKeepsItsSlot()
    {
        if (OperatingSystem.IsWindows()) return;
        string fifo = await TestFifo.CreateAsync(Path.Combine(_root, "pipe.txt"));
        var budget = new DisplayReadBudget(TimeSpan.FromSeconds(30));
        using var cts = new CancellationTokenSource();

        var read = budget.TryReadTextAsync(fifo, missingIsNull: false, cts.Token);
        try
        {
            await TestFifo.WaitForOutstandingAsync(budget, 1);
            cts.Cancel();
            Assert.Equal((false, null), await read.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(1, budget.Outstanding);
        }
        finally
        {
            await TestFifo.ReleaseReaderAsync(fifo);
        }
        await TestFifo.WaitForOutstandingAsync(budget, 0);
    }

    [Fact]
    public async Task NoReadStartsWhenNoneIsAllowedOrTheTokenIsCancelled()
    {
        string file = WriteBytes("a.txt", "a"u8.ToArray());
        var none = new DisplayReadBudget(maxOutstanding: 0);
        Assert.Equal((false, null), await none.TryReadTextAsync(file, missingIsNull: true, CancellationToken.None));
        Assert.Equal(0, none.Outstanding);

        var budget = new DisplayReadBudget();
        Assert.Equal((false, null), await budget.TryReadTextAsync(file, missingIsNull: true, new CancellationToken(canceled: true)));
        Assert.Equal(0, budget.Outstanding);
    }
}

/// <summary>
/// FIFOs for display-read tests. Opening a FIFO for reading blocks until a writer opens it, and the other way round, so
/// a test that blocks a reader releases it by opening the FIFO for writing.
/// </summary>
internal static class TestFifo
{
    public static async Task<string> CreateAsync(string path)
    {
        using var mkfifo = Process.Start("mkfifo", [path]);
        await mkfifo.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, mkfifo.ExitCode);
        return path;
    }

    /// <summary>
    /// Lets a reader blocked opening <paramref name="path"/> finish, by opening it for writing. Only a FIFO with a blocked
    /// reader may be released this way: otherwise this writer blocks instead, for at most 10 seconds here.
    /// </summary>
    public static Task ReleaseReaderAsync(string path) =>
        Task.Run(() =>
        {
            using var writer = new FileStream(path, FileMode.Open, FileAccess.Write);
        }).WaitAsync(TimeSpan.FromSeconds(10));

    /// <summary>Polls until <paramref name="budget"/> has <paramref name="expected"/> reads outstanding, for at most 10 seconds.</summary>
    public static async Task WaitForOutstandingAsync(DisplayReadBudget budget, int expected)
    {
        var clock = Stopwatch.StartNew();
        while (budget.Outstanding != expected)
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"{budget.Outstanding} reads outstanding, expected {expected}");
            await Task.Delay(10);
        }
    }
}
