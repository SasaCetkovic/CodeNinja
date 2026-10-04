using System.Text;

namespace CodeNinja.Tools;

/// <summary>
/// The limits on the display-only reads of a <c>Write</c>/<c>Edit</c> target that <see cref="ToolInvoker"/> makes for
/// <see cref="ToolCallCompleted.Change"/> (FR21): each read is bounded in time and in bytes, and at most
/// <see cref="MaxOutstanding"/> reads have started and not yet finished, abandoned ones included. A read that is over a
/// limit, or that the budget does not start, only drops the diff; it never changes a call.
/// </summary>
/// <remarks>
/// Each read runs on the thread pool, because opening a FIFO or a file on a hung mount blocks its thread. A wait that
/// times out or is cancelled abandons the read, which keeps its slot until it finishes, so a target that never opens
/// holds at most one of the <see cref="MaxOutstanding"/> threads. When the slots are full, a read is refused at once
/// rather than queued. Every invoker shares <see cref="Shared"/> unless it is given its own budget, because the threads it
/// protects belong to the process-wide thread pool.
/// </remarks>
public sealed class DisplayReadBudget
{
    /// <summary>How long a caller waits for one read by default.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

    /// <summary>The largest file, in bytes, read by default.</summary>
    public const long DefaultMaxBytes = 1_048_576;

    /// <summary>How many reads may be started and not yet finished at once by default.</summary>
    public const int DefaultMaxOutstanding = 4;

    /// <summary>The process-wide budget every <see cref="ToolInvoker"/> uses unless it is given its own.</summary>
    public static DisplayReadBudget Shared { get; } = new();

    private int _outstanding;

    /// <param name="timeout">How long a caller waits for one read; <see cref="DefaultTimeout"/> when null.</param>
    /// <param name="maxBytes">The largest file, in bytes, that is read.</param>
    /// <param name="maxOutstanding">How many reads may be started and not yet finished at once.</param>
    /// <exception cref="ArgumentOutOfRangeException">The timeout is zero or less, or a limit is negative.</exception>
    public DisplayReadBudget(TimeSpan? timeout = null, long maxBytes = DefaultMaxBytes, int maxOutstanding = DefaultMaxOutstanding)
    {
        TimeSpan wait = timeout ?? DefaultTimeout;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(wait, TimeSpan.Zero, nameof(timeout));
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(maxOutstanding);
        Timeout = wait;
        MaxBytes = maxBytes;
        MaxOutstanding = maxOutstanding;
    }

    /// <summary>How long a caller waits for one read before it abandons it.</summary>
    public TimeSpan Timeout { get; }

    /// <summary>The largest file, in bytes, that is read; a larger one fails the read.</summary>
    public long MaxBytes { get; }

    /// <summary>How many reads may be started and not yet finished at once, abandoned ones included.</summary>
    public int MaxOutstanding { get; }

    /// <summary>The reads that have started and not yet finished, abandoned ones included.</summary>
    public int Outstanding => Volatile.Read(ref _outstanding);

    /// <summary>
    /// Reads a file's text for display, decoded like <see cref="File.ReadAllText(string)"/>: UTF-8 unless a byte order
    /// mark says otherwise. No read starts when the token is already cancelled or <see cref="Outstanding"/> is at
    /// <see cref="MaxOutstanding"/>. A read fails without reading the file when it is seekable and longer than
    /// <see cref="MaxBytes"/>, and as soon as more than <see cref="MaxBytes"/> bytes have been read from it otherwise.
    /// </summary>
    /// <param name="path">The file's full path.</param>
    /// <param name="missingIsNull">True to report a file that does not exist as null text instead of a failure.</param>
    /// <param name="cancellationToken">Ends the wait early; the read itself is left to finish.</param>
    /// <returns>
    /// <c>Ok</c> true with the text, or with null for a missing file when <paramref name="missingIsNull"/> is true;
    /// <c>Ok</c> false when no read started, or it failed, was over the cap, timed out or was cancelled.
    /// </returns>
    public async Task<(bool Ok, string? Text)> TryReadTextAsync(string path, bool missingIsNull,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (cancellationToken.IsCancellationRequested || !TryTakeSlot())
        {
            return (false, null);
        }

        Task<(bool Ok, string? Text)> read;
        try
        {
            // No token: a read that never starts would never give its slot back.
            read = Task.Run(() => ReadAndRelease(path, missingIsNull));
        }
        catch
        {
            Interlocked.Decrement(ref _outstanding);
            return (false, null);
        }

        try
        {
            return await read.WaitAsync(Timeout, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Abandoned: the read keeps its slot until it finishes, and it never throws.
            return (false, null);
        }
    }

    private bool TryTakeSlot()
    {
        while (true)
        {
            int current = Volatile.Read(ref _outstanding);
            if (current >= MaxOutstanding)
            {
                return false;
            }
            if (Interlocked.CompareExchange(ref _outstanding, current + 1, current) == current)
            {
                return true;
            }
        }
    }

    /// <summary>
    /// The read itself; it catches every exception, so an abandoned read leaves nothing unobserved, and gives its slot
    /// back when it ends.
    /// </summary>
    private (bool Ok, string? Text) ReadAndRelease(string path, bool missingIsNull)
    {
        try
        {
            if (missingIsNull && !File.Exists(path))
            {
                return (true, null);
            }
            return Read(path) is { } text ? (true, text) : (false, null);
        }
        catch
        {
            return (false, null);
        }
        finally
        {
            Interlocked.Decrement(ref _outstanding);
        }
    }

    /// <summary>
    /// The file's text, or null when it is over <see cref="MaxBytes"/>.
    /// </summary>
    private string? Read(string path)
    {
        // The mode, sharing and options of File.ReadAllText's open; reads are chunked here, so the stream buffers nothing.
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1,
            FileOptions.SequentialScan);
        long expected = 0;
        if (stream.CanSeek)
        {
            expected = stream.Length;
            if (expected > MaxBytes)
            {
                return null;
            }
        }

        // At most MaxBytes + 1 bytes are ever read: one byte past the cap is enough to know the file is over it.
        long limit = MaxBytes == long.MaxValue ? long.MaxValue : MaxBytes + 1;
        using var bytes = new MemoryStream((int)Math.Min(expected, Array.MaxLength));
        var chunk = new byte[(int)Math.Min(81_920, limit)];
        long total = 0;
        while (true)
        {
            int wanted = (int)Math.Min(chunk.Length, limit - total);
            int count = stream.Read(chunk, 0, wanted);
            if (count == 0)
            {
                break;
            }
            total += count;
            if (total > MaxBytes)
            {
                return null;
            }
            bytes.Write(chunk, 0, count);
        }

        bytes.Position = 0;
        using var reader = new StreamReader(bytes, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }
}
