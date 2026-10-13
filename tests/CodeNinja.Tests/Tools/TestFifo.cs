using System.Diagnostics;

namespace CodeNinja.Tests.Tools;

/// <summary>
/// FIFOs for tests of reads that must not hang: opening a FIFO for reading blocks until a writer opens it.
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
}
