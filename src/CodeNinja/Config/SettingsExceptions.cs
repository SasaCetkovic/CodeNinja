namespace CodeNinja.Config;

/// <summary>
/// Thrown when a settings file contains an unknown key or invalid value type.
/// This constructor is the one place settings error text is made safe to print: the file path, message and key in
/// <see cref="Exception.Message"/> go through <see cref="DisplayText.Safe"/>.
/// </summary>
public class SettingsValidationException : Exception
{
    /// <summary>The settings file's path, unchanged. It identifies the file and is never printed as is.</summary>
    public string FilePath { get; }

    /// <summary>The display label (<see cref="DisplayText.Safe"/>) of the key this error names.</summary>
    public string Key { get; }

    public SettingsValidationException(string filePath, string key, string message)
        : base($"Error in settings file '{DisplayText.Safe(filePath)}': {DisplayText.Safe(message)} (key '{DisplayText.Safe(key)}')")
    {
        FilePath = filePath;
        Key = DisplayText.Safe(key);
    }
}

/// <summary>
/// Thrown when a profile references an environment variable that is unset.
/// </summary>
public class UnsetEnvironmentVariableException : Exception
{
    public string VariableName { get; }
    public string? ProfileName { get; }

    public UnsetEnvironmentVariableException(string variableName, string? profileName = null)
        : base($"Environment variable '{variableName}' referenced in profile '{profileName ?? "unknown"}' is not set.")
    {
        VariableName = variableName;
        ProfileName = profileName;
    }
}
