namespace CodeNinja.Cli;

/// <summary>
///     Warns once each time the fill crosses a threshold: it starts armed, a fill at or above the threshold while armed
///     warns and disarms it, and a fill below the threshold re-arms it. It takes any threshold, so one latch per setting
///     (<c>context.warnPercent</c>). The REPL's prompt loop evaluates each fill; the
///     REPL also calls <see cref="Rearm" /> for a resumed session and after a <c>/profile</c> switch that puts the fill below
///     the threshold (through the new profile's window or, for an estimated fill, its prompt), never warning there.
/// </summary>
public sealed class ContextWarningLatch
{
    /// <summary>Whether the next fill at or above the threshold warns.</summary>
    public bool IsArmed { get; private set; } = true;

    /// <summary>
    ///     Evaluates one fill and returns whether to print the warning now.
    /// </summary>
    public bool ShouldWarn(long percent, int threshold)
    {
        if (percent < threshold)
        {
            IsArmed = true;

            return false;
        }

        if (!IsArmed)
        {
            return false;
        }

        IsArmed = false;

        return true;
    }

    /// <summary>
    ///     Arms the latch again, as for a resumed session or a <c>/profile</c> switch that puts the fill below the threshold.
    /// </summary>
    public void Rearm()
    {
        IsArmed = true;
    }
}
