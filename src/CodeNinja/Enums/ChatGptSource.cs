namespace CodeNinja.Enums;

/// <summary>Where a ChatGPT access token comes from.</summary>
public enum ChatGptSource
{
    /// <summary>CodeNinja's own sign-in, in <c>$XDG_STATE_HOME/codeninja/auth.json</c>, which CodeNinja refreshes.</summary>
    CodeNinja,

    /// <summary>A Codex CLI sign-in in <c>$CODEX_HOME/auth.json</c>, which CodeNinja only reads.</summary>
    Codex
}
