namespace CodeNinja.Enums;

/// <summary>
///     The state of a prompt's user copy: missing; unedited (its bytes equal the shipped text); edited; edited while the
///     shipped default has changed since CodeNinja last wrote the copy; or added (a user file whose name is not shipped).
/// </summary>
public enum UserCopyState
{
    Missing,
    Unedited,
    Edited,
    EditedDefaultChanged,
    Added
}
