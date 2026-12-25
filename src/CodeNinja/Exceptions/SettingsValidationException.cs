namespace CodeNinja.Exceptions;

public class SettingsValidationException : Exception
{
    public SettingsValidationException(string filePath, string key, string message)
        : base($"Error in settings file '{DisplayText.Safe(filePath)}': {DisplayText.Safe(message)} (key '{DisplayText.Safe(key)}')")
    {
        FilePath = filePath;
        Key = DisplayText.Safe(key);
        Reason = DisplayText.Safe(message);
    }

    // Preserve the exact path for file lookup. Only the copy in Message is safe to print.
    public string FilePath { get; }

    public string Key { get; }

    public string Reason { get; }
}
