namespace CodeNinja.Cli;

/// <summary>
///     Transient liveness indicator drawn while CodeNinja is working and no output is streaming: up to
///     <see cref="MaxDashes" /> (12) gray dashes loading one by one each second, wrapping back to one dash after 12
///     seconds (5 full cycles per minute). Any terminal output clears the indicator line first and resets the quiet
///     countdown so dashes never collide with streamed text, tool lines, errors or prompts.
/// </summary>
internal sealed class ActivityIndicator : IDisposable
{
    public const int MaxDashes = 12;
    public const string ClearSequence = "\r\u001b[2K";
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(1);

    private const string _ClearToLineEnd = "\u001b[K";

    private static readonly string[] _coloredFrames = BuildFrames(colored: true);
    private static readonly string[] _plainFrames = BuildFrames(colored: false);

    private readonly Func<bool> _canDraw;
    private readonly TimeSpan _interval;
    private readonly TimeProvider _timeProvider;
    private readonly bool _useColor;
    private readonly Func<int> _width;
    private readonly Lock _writeLock;
    private readonly TextWriter _writer;

    private int _activeCount;
    private int _dashes;
    private bool _disposed;
    private int _pauseCount;
    private ITimer? _timer;
    private bool _visible;

    public ActivityIndicator(
        TextWriter writer,
        Lock writeLock,
        Func<bool> canDraw,
        Func<int> width,
        bool useColor,
        TimeProvider? timeProvider = null,
        TimeSpan? interval = null)
    {
        _writer = writer ?? throw new ArgumentNullException(nameof(writer));
        _writeLock = writeLock ?? throw new ArgumentNullException(nameof(writeLock));
        _canDraw = canDraw ?? throw new ArgumentNullException(nameof(canDraw));
        _width = width ?? throw new ArgumentNullException(nameof(width));
        _useColor = useColor;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _interval = interval ?? DefaultInterval;
    }

    /// <summary>
    ///     Starts the indicator (nesting is ref-counted). Disposing the returned handle ends this scope and clears any
    ///     visible dashes when the outermost scope closes.
    /// </summary>
    public IDisposable Begin()
    {
        lock (_writeLock)
        {
            if (_disposed)
            {
                return NoOpDisposable.Instance;
            }

            _activeCount++;
            if (_activeCount == 1 && _pauseCount == 0)
            {
                ArmTimerLocked();
            }
        }

        return new Scope(End);
    }

    /// <summary>
    ///     Temporarily pauses and clears the indicator (for example while reading a line or running an external editor).
    ///     Disposing the returned handle resumes it if an activity scope is still open.
    /// </summary>
    public IDisposable Pause()
    {
        lock (_writeLock)
        {
            if (_disposed)
            {
                return NoOpDisposable.Instance;
            }

            _pauseCount++;
            if (_pauseCount == 1)
            {
                StopAndClearLocked();
            }
        }

        return new Scope(Resume);
    }

    /// <summary>
    ///     Clears any visible dashes and restarts the 1-second quiet countdown. Caller holds <see cref="_writeLock" />.
    /// </summary>
    public void BeforeOutputLocked()
    {
        ClearLocked();
        _dashes = 0;
        if (_activeCount > 0 && _pauseCount == 0 && !_disposed)
        {
            _timer?.Change(_interval, _interval);
        }
    }

    /// <summary>
    ///     Restarts the 1-second quiet countdown without clearing (for example when mid-turn composing finishes). Caller
    ///     holds <see cref="_writeLock" />.
    /// </summary>
    public void ResetQuietTimerLocked()
    {
        _dashes = 0;
        if (_activeCount > 0 && _pauseCount == 0 && !_disposed)
        {
            _timer?.Change(_interval, _interval);
        }
    }

    public void Dispose()
    {
        ITimer? timer;
        lock (_writeLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _activeCount = 0;
            ClearLocked();
            _dashes = 0;
            timer = _timer;
            _timer = null;
        }

        timer?.Dispose();
    }

    /// <summary>Returns the precomputed frame for <paramref name="count" /> dashes (1..12).</summary>
    internal static string Frame(int count, bool colored)
    {
        var index = Math.Clamp(count, 1, MaxDashes) - 1;

        return colored ? _coloredFrames[index] : _plainFrames[index];
    }

    private static string[] BuildFrames(bool colored)
    {
        var frames = new string[MaxDashes];
        for (var i = 1; i <= MaxDashes; i++)
        {
            var dashes = new string('-', i);
            frames[i - 1] = "\r" + (colored ? TerminalStyle.GrayText(dashes) : dashes) + _ClearToLineEnd;
        }

        return frames;
    }

    private void End()
    {
        lock (_writeLock)
        {
            if (_disposed || _activeCount == 0)
            {
                return;
            }

            _activeCount--;
            if (_activeCount == 0)
            {
                StopAndClearLocked();
            }
        }
    }

    private void Resume()
    {
        lock (_writeLock)
        {
            if (_disposed || _pauseCount == 0)
            {
                return;
            }

            _pauseCount--;
            if (_pauseCount == 0 && _activeCount > 0)
            {
                ArmTimerLocked();
            }
        }
    }

    private void ArmTimerLocked()
    {
        if (_timer is null)
        {
            using (ExecutionContext.SuppressFlow())
            {
                _timer = _timeProvider.CreateTimer(OnTick, null, _interval, _interval);
            }
        }
        else
        {
            _timer.Change(_interval, _interval);
        }
    }

    private void StopAndClearLocked()
    {
        _timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        ClearLocked();
        _dashes = 0;
    }

    private void ClearLocked()
    {
        if (!_visible)
        {
            return;
        }

        _visible = false;
        try
        {
            _writer.Write(ClearSequence);
            _writer.Flush();
        }
        catch (IOException)
        {
            // Terminal went away; nothing left to clear.
        }
    }

    private void OnTick(object? state)
    {
        lock (_writeLock)
        {
            if (_disposed || _activeCount == 0 || _pauseCount > 0 || !_canDraw())
            {
                return;
            }

            // Keep the indicator strictly within one terminal row so \r\u001b[2K always erases it cleanly.
            var max = Math.Min(MaxDashes, Math.Max(1, _width() - 1));
            _dashes = _dashes >= max ? 1 : _dashes + 1;
            try
            {
                _writer.Write(Frame(_dashes, _useColor));
                _writer.Flush();
                _visible = true;
            }
            catch (IOException)
            {
                // Terminal went away; stop drawing.
            }
        }
    }

    private sealed class Scope(Action onDispose) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                onDispose();
            }
        }
    }
}

internal sealed class NoOpDisposable : IDisposable
{
    public static readonly NoOpDisposable Instance = new();

    public void Dispose()
    {
    }
}
