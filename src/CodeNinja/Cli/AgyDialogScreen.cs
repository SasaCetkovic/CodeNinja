using System.Text.RegularExpressions;

namespace CodeNinja.Cli;

internal static partial class AgyDialogScreen
{
    private const string _Trust = "Yes, I trust this folder";
    private const string _Exit = "No, exit";
    private const string _Footer = "↑/↓ Navigate · enter Confirm";
    private const string _Message = "Do you trust the contents of this project? Antigravity CLI requires permission to read, edit, and execute files here.";

    public static bool HasFooter(string? screen) => DialogLines(screen) is not null;

    public static StartupDialog? Parse(string? screen)
    {
        // Match the entire startup screen, not an excerpt from history or a tool prompt with the same controls.
        // The explanation can wrap at word boundaries in a split pane.
        if (screen is null || DialogLines(screen) is not ["Accessing workspace:", var path, .. var message, var yes, var no, _Footer]
            || !path.StartsWith('/') || string.Join(' ', message) != _Message)
        {
            return null;
        }

        var current = (yes, no) switch
        {
            ("> " + _Trust, _Exit) => 0,
            (_Trust, "> " + _Exit) => 1,
            _ => -1
        };

        return current < 0 ? null : new StartupDialog(screen.TrimEnd(), [_Trust, _Exit], current, "agy.trust\n" + path);
    }

    private static string[]? DialogLines(string? screen)
    {
        if (screen?.Contains(_Footer, StringComparison.Ordinal) != true)
        {
            return null;
        }

        var lines = screen.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return lines switch
        {
            [.., _Footer] => lines,
            [.., _Footer, var status] when StatusLine().IsMatch(status) => lines[..^1],
            _ => null
        };
    }

    // Only the CLI's mode · model · effort status may follow the navigation hint.
    [GeneratedRegex(@"^[a-z]+ · [\w.+-]+(?: [\w.+-]+)* · [a-z]+$", RegexOptions.CultureInvariant)]
    private static partial Regex StatusLine();
}
