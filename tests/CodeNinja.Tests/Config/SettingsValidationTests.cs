using CodeNinja.Config;
using Xunit;

namespace CodeNinja.Tests.Config;

public class SettingsValidationTests
{
    [Fact]
    public void LoadAndValidateSettingsFile_UnknownKeyAtRoot_ThrowsNamingFileAndKey()
    {
        string tempFile = Path.GetTempFileName();
        try
        {
            File.WriteAllText(tempFile, """
            {
                "unrecognizedKey": "someValue"
            }
            """);

            var ex = Assert.Throws<SettingsValidationException>(() =>
            {
                SettingsLoader.LoadAndValidateSettingsFile(tempFile);
            });

            Assert.Equal(tempFile, ex.FilePath);
            Assert.Equal("unrecognizedKey", ex.Key);
            Assert.Contains(tempFile, ex.Message);
            Assert.Contains("unrecognizedKey", ex.Message);
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Fact]
    public void LoadAndValidateSettingsFile_UnknownKeyInNestedObject_ThrowsNamingFileAndKey()
    {
        string tempFile = Path.GetTempFileName();
        try
        {
            File.WriteAllText(tempFile, """
            {
                "tools": {
                    "unexpectedSetting": 42
                }
            }
            """);

            var ex = Assert.Throws<SettingsValidationException>(() =>
            {
                SettingsLoader.LoadAndValidateSettingsFile(tempFile);
            });

            Assert.Equal(tempFile, ex.FilePath);
            Assert.Contains("unexpectedSetting", ex.Key);
            Assert.Contains(tempFile, ex.Message);
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Fact]
    public void LoadAndValidateSettingsFile_WrongValueType_ThrowsNamingFileAndKey()
    {
        string tempFile = Path.GetTempFileName();
        try
        {
            // respectIgnore must be boolean, but string is provided
            File.WriteAllText(tempFile, """
            {
                "search": {
                    "respectIgnore": "not_a_boolean"
                }
            }
            """);

            var ex = Assert.Throws<SettingsValidationException>(() =>
            {
                SettingsLoader.LoadAndValidateSettingsFile(tempFile);
            });

            Assert.Equal(tempFile, ex.FilePath);
            Assert.Contains("respectIgnore", ex.Key);
            Assert.Contains(tempFile, ex.Message);
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Fact]
    public void LoadAndValidateSettingsFile_UnknownProfileProperty_ThrowsNamingFileAndKey()
    {
        string tempFile = Path.GetTempFileName();
        try
        {
            File.WriteAllText(tempFile, """
            {
                "profiles": {
                    "my-profile": {
                        "invalidField": "test"
                    }
                }
            }
            """);

            var ex = Assert.Throws<SettingsValidationException>(() =>
            {
                SettingsLoader.LoadAndValidateSettingsFile(tempFile);
            });

            Assert.Equal(tempFile, ex.FilePath);
            Assert.Contains("invalidField", ex.Key);
            Assert.Contains(tempFile, ex.Message);
        }
        finally
        {
            File.Delete(tempFile);
        }
    }
}
