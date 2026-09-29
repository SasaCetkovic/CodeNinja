namespace CodeNinja.Config;

/// <summary>
/// Thrown when a settings file contains an unknown key or invalid value type.
/// </summary>
public class SettingsValidationException : Exception
{
    public string FilePath { get; }
    public string Key { get; }

    public SettingsValidationException(string filePath, string key, string message)
        : base($"Error in settings file '{filePath}': {message} (key '{key}')")
    {
        FilePath = filePath;
        Key = key;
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
