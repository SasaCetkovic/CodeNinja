namespace CodeNinja.Enums;

/// <summary>A settings layer, from lowest to highest precedence; <see cref="Default" /> is the built-in defaults.</summary>
public enum SettingsLayer
{
    Default,
    User,
    Project,
    Local
}
