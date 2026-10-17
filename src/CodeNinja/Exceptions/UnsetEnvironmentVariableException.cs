using CodeNinja.Utilities;

namespace CodeNinja.Exceptions;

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
