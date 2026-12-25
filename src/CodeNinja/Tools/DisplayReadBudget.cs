using System.Text;

namespace CodeNinja.Tools;

/// <summary>
///     Opening a FIFO or a file on a hung mount can block a thread indefinitely, even after the caller stops
///     waiting. Invokers share one budget to protect the process-wide thread pool. Hitting a limit should
///     cost only the diff, never the tool call.
/// </summary>
public sealed class DisplayReadBudget
{
    public const long MaxBytes = 1_048_576;

    public const int MaxOutstanding = 4;

    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

    private int _outstanding;

    public DisplayReadBudget(TimeSpan? timeout = null)
    {
        var wait = timeout ?? DefaultTimeout;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(wait, TimeSpan.Zero, nameof(timeout));
        Timeout = wait;
    }

    public TimeSpan Timeout { get; }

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
            // The read may still be blocking a thread, so it must keep its slot.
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

    // Once the caller abandons the read, nobody else can observe its exceptions.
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

    private string? Read(string path)
    {
        // We already buffer chunks, so disable FileStream's own buffer.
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

        // One extra byte distinguishes an exact fit from an oversized stream.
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

/// <summary>A missing file before a write can be a successful read with null text.</summary>
public sealed record DisplayReadResult
{
    private DisplayReadResult(bool succeeded, string? text)
    {
        Succeeded = succeeded;
        Text = text;
    }

    public static DisplayReadResult Failed { get; } = new(succeeded: false, text: null);

    public bool Succeeded { get; }

    public string? Text { get; }

    public static DisplayReadResult Read(string? text)
    {
        return new DisplayReadResult(succeeded: true, text);
    }
}
