namespace CodeNinja.Enums;

/// <summary>How a Codex CLI sign-in looks to CodeNinja.</summary>
public enum CodexAuthState
{
    /// <summary>There is no <c>auth.json</c>: no Codex sign-in, and nothing is printed.</summary>
    Missing,

    /// <summary>A ChatGPT sign-in CodeNinja can reuse (its token may still have expired).</summary>
    Usable,

    /// <summary>Codex keeps its sign-in in the OS keyring, which CodeNinja doesn't read.</summary>
    Keyring,

    /// <summary>The file exists but is not a sign-in CodeNinja can use; <see cref="Providers.ChatGpt.CodexAuthStatus.Reason" /> says why.</summary>
    Unusable
}
