namespace CodeNinja.Enums;

public enum ChatGptSource
{
    CodeNinja,

    // Codex owns this sign-in, so only Codex may refresh it.
    Codex
}
