namespace CodeNinja.Enums;

/// <summary>How a message typed while a root turn is running is delivered.</summary>
public enum MidTurnInputKind
{
    /// <summary>Delivered to the active turn at the next tool result boundary, or as an immediate continuation once the response ends.</summary>
    Steer,

    /// <summary>Queued to run as the next prompt once the active turn finishes.</summary>
    FollowUp
}
