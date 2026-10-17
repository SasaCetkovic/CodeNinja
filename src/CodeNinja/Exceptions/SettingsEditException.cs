namespace CodeNinja.Exceptions;

/// <summary>A <c>/config</c> failure; its message is one display-safe line naming the key and the reason.</summary>
public sealed class SettingsEditException(string message) : Exception(message);
