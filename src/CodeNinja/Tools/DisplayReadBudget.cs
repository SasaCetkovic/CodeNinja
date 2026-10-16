using System.Text;

namespace CodeNinja.Tools;

/// <summary>
///     The limits on the display-only reads of a <c>Write</c>/<c>Edit</c> target that <see cref="ToolInvoker" /> makes for
///     <see cref="ToolCallCompleted.Change" />: each read is bounded in time and in bytes, and at most
///     <see cref="MaxOutstanding" /> reads have started and not yet finished, abandoned ones included. A read that is over a
///     limit, or that the budget does not start, only drops the diff; it never changes a call.
/// </summary>
/// <remarks>
///     Each read runs on the thread pool, because opening a FIFO or a file on a hung mount blocks its thread. A wait that
///     times out or is canceled abandons the read, which keeps its slot until it finishes, so a target that never opens
///     holds at most one of the <see cref="MaxOutstanding" /> threads. When the slots are full, a read is refused at once
///     rather than queued. The composition root makes one budget that every invoker of the process shares, because the
///     threads it protects belong to the process-wide thread pool.
/// </remarks>
public sealed class DisplayReadBudget
{
    /// <summary>The largest file, in bytes, that is read; a larger one fails the read.</summary>
    public const long MaxBytes = 1_048_576;

    /// <summary>How many reads may be started and not yet finished at once, abandoned ones included.</summary>
    public const int MaxOutstanding = 4;

    /// <summary>How long a caller waits for one read by default.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

    private int _outstanding;

    /// <param name="timeout">How long a caller waits for one read; <see cref="DefaultTimeout" /> when null.</param>
    /// <exception cref="ArgumentOutOfRangeException">The timeout is zero or less.</exception>
    public DisplayReadBudget(TimeSpan? timeout = null)
    {
        var wait = timeout ?? DefaultTimeout;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(wait, TimeSpan.Zero, nameof(timeout));
        Timeout = wait;
    }

    /// <summary>How long a caller waits for one read before it abandons it.</summary>
    public TimeSpan Timeout { get; }

    /// <summary>
    ///     Reads a file's text for display, decoded like <see cref="File.ReadAllText(string)" />: UTF-8 unless a byte order
    ///     mark says otherwise. No read starts when the token is already canceled or the started and unfinished reads are at
    ///     <see cref="MaxOutstanding" />. A read fails without reading the file when it is seekable and longer than
    ///     <see cref="MaxBytes" />, and as soon as more than <see cref="MaxBytes" /> bytes have been read from it otherwise.
    /// </summary>
    /// <param name="path">The file's full path.</param>
    /// <param name="missingIsNull">True to report a file that does not exist as null text instead of a failure.</param>
    /// <param name="cancellationToken">Ends the wait early; the read itself is left to finish.</param>
    /// <returns>
    ///     A read that succeeded with the text, or with null for a missing file when <paramref name="missingIsNull" /> is
    ///     true; <see cref="DisplayReadResult.Failed" /> when no read started, or it failed, was over the cap, timed out or
    ///     was canceled.
    /// </returns>
    public async Task<DisplayReadResult> ReadTextAsync(string path, bool missingIsNull, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(path);

        if (cancellationToken.IsCancellationRequested || !TryTakeSlot())
        {
            return DisplayReadResult.Failed;
        }

        Task<DisplayReadResult> read;
        try
        {
            // No token: a read that never starts would never give its slot back.
            read = Task.Run(() => ReadAndRelease(path, missingIsNull));
        }
        catch
        {
            Interlocked.Decrement(ref _outstanding);

            return DisplayReadResult.Failed;
        }

        try
        {
            return await read.WaitAsync(Timeout, cancellationToken);
        }
        catch
        {
            // Abandoned: the read keeps its slot until it finishes, and it never throws.
            return DisplayReadResult.Failed;
        }
    }

    private bool TryTakeSlot()
    {
        while (true)
        {
            var current = Volatile.Read(ref _outstanding);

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
    ///     The read itself; it catches every exception, so an abandoned read leaves nothing unobserved, and gives its slot
    ///     back when it ends.
    /// </summary>
    private DisplayReadResult ReadAndRelease(string path, bool missingIsNull)
    {
        try
        {
            if (missingIsNull && !File.Exists(path))
            {
                return DisplayReadResult.Read(null);
            }

            return Read(path) is { } text ? DisplayReadResult.Read(text) : DisplayReadResult.Failed;
        }
        catch
        {
            return DisplayReadResult.Failed;
        }
        finally
        {
            Interlocked.Decrement(ref _outstanding);
        }
    }

    /// <summary>
    ///     The file's text, or null when it is over <see cref="MaxBytes" />.
    /// </summary>
    private string? Read(string path)
    {
        // The mode, sharing and options of File.ReadAllText's open; reads are chunked here, so the stream buffers nothing.
        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            1,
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
        var limit = MaxBytes == long.MaxValue ? long.MaxValue : MaxBytes + 1;
        using var bytes = new MemoryStream((int)Math.Min(expected, Array.MaxLength));
        var chunk = new byte[(int)Math.Min(81_920, limit)];
        long total = 0;
        while (true)
        {
            var wanted = (int)Math.Min(chunk.Length, limit - total);
            var count = stream.Read(chunk, 0, wanted);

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

/// <summary>
///     The outcome of <see cref="DisplayReadBudget.ReadTextAsync" />: whether the read succeeded, and its text (null for a
///     missing file the caller reads as missing).
/// </summary>
public sealed record DisplayReadResult
{
    private DisplayReadResult(bool succeeded, string? text)
    {
        Succeeded = succeeded;
        Text = text;
    }

    /// <summary>No read started, or it failed, was over the cap, timed out or was canceled.</summary>
    public static DisplayReadResult Failed { get; } = new(succeeded: false, text: null);

    public bool Succeeded { get; }

    public string? Text { get; }

    /// <summary>A read that succeeded with <paramref name="text" />.</summary>
    public static DisplayReadResult Read(string? text)
    {
        return new DisplayReadResult(succeeded: true, text);
    }
}
