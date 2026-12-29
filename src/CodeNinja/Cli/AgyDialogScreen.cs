using System.Text.RegularExpressions;

namespace CodeNinja.Cli;

internal static partial class AgyDialogScreen
{
    private const string _Trust = "Yes, I trust this folder";
    private const string _Exit = "No, exit";
    private const string _Footer = "↑/↓ Navigate · enter Confirm";
    private const string _Message = "Do you trust the contents of this project? Antigravity CLI requires permission to read, edit, and execute files here.";

    // Detection is deliberately broader than Parse. Never send keys to a question or tool approval.
    public static bool HasFooter(string? screen)
    {
        var lines = Lines(screen);
        if (lines.Length == 0 || lines[^1].StartsWith('>'))
        {
            return false;
        }

        return Controls(lines[^1]) || lines.Length > 1 && Controls(lines[^2]);
    }

    private static bool Controls(string line) =>
        line.Contains("needs you", StringComparison.OrdinalIgnoreCase) ||
        line.Contains("enter ", StringComparison.OrdinalIgnoreCase) && (line.Contains("↑/↓", StringComparison.Ordinal) || line.Contains(" · esc ", StringComparison.OrdinalIgnoreCase));

    // A missing capture, busy indicator or unfamiliar overlay is not evidence that Enter is safe.
    public static bool CanPaste(string? screen) => !HasFooter(screen) && Lines(screen) is [.., var status] && status.StartsWith("? for shortcuts", StringComparison.Ordinal);

    public static StartupDialog? Parse(string? screen)
    {
        if (screen is null)
        {
            return null;
        }

        var lines = Lines(screen);
        if (lines is [.., _Footer, var status] && StatusLine().IsMatch(status))
        {
            lines = lines[..^1];
        }

        // Only the exact workspace trust screen is eligible for Jev. Both the path and explanation may wrap.
        if (lines is not ["Accessing workspace:", .. var body, var yes, var no, _Footer])
        {
            return null;
        }

        var question = Array.FindIndex(body, line => line.StartsWith("Do you trust", StringComparison.Ordinal));
        if (question < 1 || string.Join(' ', body[question..]) != _Message || !(body[0].StartsWith('/') || body[0].StartsWith("~/", StringComparison.Ordinal)))
        {
            return null;
        }

        var current = (yes, no) switch
        {
            ("> " + _Trust, _Exit) => 0,
            (_Trust, "> " + _Exit) => 1,
            _ => -1
        };

        return current < 0 ? null : new StartupDialog(screen.TrimEnd(), [_Trust, _Exit], current, "agy.trust\n" + string.Concat(body[..question]));
    }

    private static string[] Lines(string? screen) => screen?.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];

    [GeneratedRegex(@"^[a-zA-Z][\w -]* · [\w.+:/() -]+(?: · [\w-]+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex StatusLine();
}
