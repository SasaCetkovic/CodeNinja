namespace CodeNinja.Cli;

internal static class TerminalWidth
{
    public const int Default = 80;

    public static int Resolve(int? injected, bool realConsole)
    {
        if (injected is > 0)
        {
            return injected.Value;
        }

        if (realConsole)
        {
            try
            {
                var width = Console.WindowWidth;

                if (width > 0)
                {
                    return width;
                }
            }
            catch
            {
                // No terminal to measure (for example, a redirected stream).
            }
        }

        return Default;
    }
}
