namespace CodeNinja.Cli;

/// <summary>
///     The logo an interactive session starts with: "CodeNinja" in figlet's <c>shadow</c> font, plain ASCII.
/// </summary>
public partial class Repl
{
    private static readonly string[] LogoLines =
    [
        $"{Environment.NewLine}{Environment.NewLine}",
        @"  ___|           |       \  |_)      _)",
        @" |      _ \   _` |  _ \   \ | | __ \  |  _` |",
        @" |     (   | (   |  __/ |\  | | |   | | (   |",
        @"\____|\___/ \__,_|\___|_| \_|_|_|  _| |\__,_|",
        @"                                  ___/"
    ];

    private static readonly int LogoWidth = LogoLines.Max(line => line.Length);

    /// <summary>
    ///     Writes the logo and a blank line on an interactive terminal at least <see cref="LogoWidth" /> columns wide;
    ///     elsewhere (piped output, a narrower terminal, where it would wrap) writes nothing.
    /// </summary>
    private void ShowLogo()
    {
        if (!_terminal.IsInteractive || _terminal.Width < LogoWidth) return;

        foreach (var line in LogoLines) _terminal.WriteLine(line);
        _terminal.WriteLine(string.Empty);
    }
}
