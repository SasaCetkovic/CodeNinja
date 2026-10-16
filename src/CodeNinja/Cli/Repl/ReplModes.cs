using CodeNinja.Tools;

namespace CodeNinja.Cli;

/// <summary>
///     The REPL's mode UX: the <c>/ask</c>, <c>/plan</c> and <c>/edit</c> commands, the <c>&lt;mode&gt;&gt; </c> prompt that
///     shows the mode the next turn runs in, and the Shift+Tab rotation the line editor drives through its hook.
/// </summary>
public partial class Repl
{
    // Whether the REPL loop's own prompt is being read, as opposed to the plan or handoff offer, which keep their text.
    private bool _atPrompt;

    /// <summary>The prompt of the REPL loop: the requested mode's name and <c>&gt; </c> (<c>ask&gt; </c>).</summary>
    public string Prompt => Mode.ToWire() + "> ";

    /// <summary>
    ///     <c>/ask</c>, <c>/plan</c> or <c>/edit</c>: requests <paramref name="mode" /> from the next prompt, which shows it; no
    ///     message is printed. With an argument, prints <c>Usage: /&lt;mode&gt;</c> and changes nothing.
    /// </summary>
    private void HandleModeCommand(AgentMode mode, string[] parts)
    {
        if (parts.Length > 1)
        {
            _terminal.WriteLine("Usage: /" + mode.ToWire());

            return;
        }

        RequestMode(mode);
    }

    /// <summary>
    ///     Shift+Tab in the line editor: at the REPL prompt, requests the next mode in the rotation ask → plan → edit → ask
    ///     and returns the prompt that shows it, which the editor redraws its row with. At the plan or handoff offer,
    ///     returns null, so the key changes nothing and the offer keeps its text.
    /// </summary>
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