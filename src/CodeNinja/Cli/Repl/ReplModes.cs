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

        RequestMode(Mode.Next());

        return Prompt;
    }
}