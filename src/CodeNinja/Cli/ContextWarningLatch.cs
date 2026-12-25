namespace CodeNinja.Cli;

// Use one latch per threshold so a warning for one setting can't suppress another.
public sealed class ContextWarningLatch
{
    public bool IsArmed { get; private set; } = true;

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

    // A resume or profile switch can change the fill, but only the prompt loop should issue warnings.
    public void Rearm()
    {
        IsArmed = true;
    }
}
