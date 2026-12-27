using CodeNinja.Tools;

namespace CodeNinja.Cli;

public partial class Repl
{
    private bool _atPrompt;

    public string Prompt => Mode.ToWire() + "> ";

    private void HandleModeCommand(AgentMode mode, string[] parts)
    {
        if (parts.Length > 1)
        {
            _terminal.WriteLine("Usage: /" + mode.ToWire());

            return;
        }

        RequestMode(mode);
    }

    // Shift+Tab must not replace a plan or handoff question with the mode prompt.
    private string? RotatePrompt()
    {
        if (!_atPrompt)
        {
            return null;
        }

        // An unavailable plan mode must not trap Shift+Tab in ask. Explicit /plan still reports why.
        var next = Mode.Next();
        RequestMode(_harness.ModeError(next) is null ? next : next.Next());

        return Prompt;
    }
}