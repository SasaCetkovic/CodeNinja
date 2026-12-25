namespace CodeNinja.Enums;

public enum CodexAuthState
{
    Missing,

    // The token may still have expired.
    Usable,

    // CodeNinja can't reuse this sign-in because it doesn't read the OS keyring.
    Keyring,
    Unusable
}
