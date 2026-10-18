namespace CodeNinja.Enums;

/// <summary>How <see cref="Cli.LineEditor.ReadLine" /> ended.</summary>
public enum LineEditorOutcome
{
    /// <summary>Enter submitted the line.</summary>
    Submitted,

    /// <summary>Ctrl+D on an empty line.</summary>
    EndOfInput,

    /// <summary>Ctrl+C on an empty line.</summary>
    Interrupted
}
