namespace CodeNinja.Config;

/// <summary>
///     Thrown when a settings file contains an unknown key or invalid value type.
///     This constructor is the one place settings error text is made safe to print: the file path, message and key in
///     <see cref="Exception.Message" /> go through <see cref="DisplayText.Safe" />.
/// </summary>
public class SettingsValidationException : Exception
{
    public SettingsValidationException(string filePath, string key, string message)
        : base($"Error in settings file '{DisplayText.Safe(filePath)}': {DisplayText.Safe(message)} (key '{DisplayText.Safe(key)}')")
    {
        FilePath = filePath;
        Key = DisplayText.Safe(key);
        Reason = DisplayText.Safe(message);
    }

    /// <summary>The settings file's path, unchanged. It identifies the file and is never printed as is.</summary>
    public string FilePath { get; }

    /// <summary>The display label (<see cref="DisplayText.Safe" />) of the key this error names.</summary>
    public string Key { get; }

    /// <summary>The display label (<see cref="DisplayText.Safe" />) of the message alone, without the file and key.</summary>
    public string Reason { get; }
}

/// <summary>
///     Thrown when a profile references an environment variable that is unset.
///     The variable and profile names in <see cref="Exception.Message" /> go through <see cref="DisplayText.Safe" />;
///     <see cref="VariableName" /> and <see cref="ProfileName" /> keep them raw.
/// </summary>
public class UnsetEnvironmentVariableException : Exception
{
    public UnsetEnvironmentVariableException(string variableName, string? profileName = null)
        : base($"Environment variable '{DisplayText.Safe(variableName)}' referenced in profile '{DisplayText.Safe(profileName ?? "unknown")}' is not set.")
    {
        VariableName = variableName;
        ProfileName = profileName;
    }

    /// <summary>The variable's name, unchanged. It identifies the variable and is never printed as is.</summary>
    public string VariableName { get; }

    /// <summary>The profile's name, unchanged, or null when unknown. It is never printed as is.</summary>
    public string? ProfileName { get; }
}