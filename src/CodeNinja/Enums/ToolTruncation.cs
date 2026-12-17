namespace CodeNinja.Enums;

/// <summary>How a tool result longer than <c>tools.maxResultChars</c> is cut before spilling the full output.</summary>
public enum ToolTruncation
{
    /// <summary>Keep the first <c>tools.maxResultChars</c> characters.</summary>
    Head,

    /// <summary>Keep a leading slice and a larger trailing slice so errors, summaries and exit codes stay visible.</summary>
    HeadAndTail
}
