namespace CodeNinja.Cli;

internal sealed record StartupDialog(string Screen, IReadOnlyList<string> Options, int Current, string Key)
{
    public IReadOnlyList<string> KeysFor(int option)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(option);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(option, Options.Count);
        var step = option > Current ? "Down" : "Up";

        return [.. Enumerable.Repeat(step, Math.Abs(option - Current)), "Enter"];
    }
}
