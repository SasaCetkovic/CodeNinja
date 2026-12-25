namespace CodeNinja.Exceptions;

// Print Message instead of the raw names, which may contain terminal control characters.
public class UnsetEnvironmentVariableException : Exception
{
    public UnsetEnvironmentVariableException(string variableName, string? profileName = null)
        : base($"Environment variable '{DisplayText.Safe(variableName)}' referenced in profile '{DisplayText.Safe(profileName ?? "unknown")}' is not set.")
    {
        VariableName = variableName;
        ProfileName = profileName;
    }

    public string VariableName { get; }

    public string? ProfileName { get; }
}
