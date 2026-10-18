namespace CodeNinja.Enums;

/// <summary>How an editor run by <see cref="Cli.ExternalEditor.Edit" /> ended.</summary>
public enum EditorOutcome
{
    /// <summary>The editor exited with code 0 and was not canceled.</summary>
    Saved,

    /// <summary>The editor could not start or exited with a non-zero code; one error line was printed.</summary>
    Failed,

    /// <summary>The cancellation token was requested while the editor ran.</summary>
    Canceled
}
