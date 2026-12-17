namespace CodeNinja.Cli;

/// <summary>
///     The logo an interactive session starts with: "CodeNinja" in figlet's <c>shadow</c> font, plain ASCII.
/// </summary>
public partial class Repl
{
    private static readonly string[] _logoLines =
    [
        $"{Environment.NewLine}{Environment.NewLine}",
        @"  ___|           |       \  |_)      _)",
        @" |      _ \   _` |  _ \   \ | | __ \  |  _` |",
        @" |     (   | (   |  __/ |\  | | |   | | (   |",
        @"\____|\___/ \__,_|\___|_| \_|_|_|  _| |\__,_|",
        @"                                  ___/"
    ];

    private static readonly int _logoWidth = _logoLines.Max(line => line.Length);

    /// <summary>
    ///     Writes the logo and a blank line on an interactive terminal at least <see cref="_logoWidth" /> columns wide;
    ///     elsewhere (piped output, a narrower terminal, where it would wrap) writes nothing.
    /// </summary>
    private void ShowLogo()
    {
        if (!_terminal.IsInteractive || _terminal.Width < _logoWidth)
        {
            return;
        }

        foreach (var line in _logoLines)
        {
            var styled = _terminal.UseColor && !string.IsNullOrWhiteSpace(line) ? TerminalStyle.OrangeText(line) : line;
            _terminal.WriteLine(styled);
        }

        _terminal.WriteLine();
    }
}
