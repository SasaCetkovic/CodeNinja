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

    [Theory]
    [InlineData("diff")]
    [InlineData("str_replace")]
    public void LoadAndValidateSettingsFile_UnsupportedEditFormat_ThrowsNamingProfileKey(string editFormat)
    {
        string tempFile = Path.GetTempFileName();
        try
        {
            File.WriteAllText(tempFile, $$"""
            {
                "profiles": { "mine": { "modelId": "m", "editFormat": "{{editFormat}}" } }
            }
            """);

            var ex = Assert.Throws<SettingsValidationException>(() => SettingsLoader.LoadAndValidateSettingsFile(tempFile));

            Assert.Equal(tempFile, ex.FilePath);
            Assert.Equal("profiles.mine.editFormat", ex.Key);
            Assert.Contains("searchReplace", ex.Message);
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Fact]
    public void LoadAndValidateSettingsFile_SearchReplaceEditFormat_IsAccepted()
    {
        string tempFile = Path.GetTempFileName();
        try
        {
            File.WriteAllText(tempFile, """
            {
                "profiles": { "mine": { "modelId": "m", "editFormat": "searchReplace" } }
            }
            """);

            var settings = SettingsLoader.LoadAndValidateSettingsFile(tempFile);

            Assert.Equal("searchReplace", settings.Profiles!["mine"].EditFormat);
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Theory]
    [InlineData("allow")]
    [InlineData("deny")]
    [InlineData("ALLOW")]
    [InlineData("Deny")]
    public void LoadAndValidateSettingsFile_ValidAskDefault_IsAccepted(string askDefault)
    {
        string tempFile = Path.GetTempFileName();
        try
        {
            File.WriteAllText(tempFile, $$"""
            {
                "hooks": {
                    "askDefault": "{{askDefault}}"
                }
            }
            """);

            var settings = SettingsLoader.LoadAndValidateSettingsFile(tempFile);

            Assert.Equal(askDefault, settings.Hooks?.AskDefault);
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Theory]
    [InlineData("block")]
    [InlineData("invalid")]
    [InlineData("")]
    public void LoadAndValidateSettingsFile_InvalidAskDefaultString_ThrowsNamingFileAndKey(string invalidValue)
    {
        string tempFile = Path.GetTempFileName();
        try
        {
            File.WriteAllText(tempFile, $$"""
            {
                "hooks": {
                    "askDefault": "{{invalidValue}}"
                }
            }
            """);

            var ex = Assert.Throws<SettingsValidationException>(() =>
            {
                SettingsLoader.LoadAndValidateSettingsFile(tempFile);
            });

            Assert.Equal(tempFile, ex.FilePath);
            Assert.Equal("hooks.askDefault", ex.Key);
            Assert.Contains(tempFile, ex.Message);
            Assert.Contains("hooks.askDefault", ex.Message);
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Theory]
    [InlineData("123")]
    [InlineData("true")]
    [InlineData("[]")]
    [InlineData("{}")]
    public void LoadAndValidateSettingsFile_InvalidAskDefaultType_ThrowsNamingFileAndKey(string invalidJsonValue)
    {
        string tempFile = Path.GetTempFileName();
        try
        {
            File.WriteAllText(tempFile, $$"""
            {
                "hooks": {
                    "askDefault": {{invalidJsonValue}}
                }
            }
            """);

            var ex = Assert.Throws<SettingsValidationException>(() =>
            {
                SettingsLoader.LoadAndValidateSettingsFile(tempFile);
            });

            Assert.Equal(tempFile, ex.FilePath);
            Assert.Equal("hooks.askDefault", ex.Key);
            Assert.Contains(tempFile, ex.Message);
            Assert.Contains("hooks.askDefault", ex.Message);
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(5)]
    public void LoadAndValidateSettingsFile_ValidMaxStopContinuations_IsAccepted(int value)
    {
        string tempFile = Path.GetTempFileName();
        try
        {
            File.WriteAllText(tempFile, $$"""
            {
                "hooks": {
                    "maxStopContinuations": {{value}}
                }
            }
            """);

            var settings = SettingsLoader.LoadAndValidateSettingsFile(tempFile);

            Assert.Equal(value, settings.Hooks?.MaxStopContinuations);
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Fact]
    public void LoadAndValidateSettingsFile_NegativeMaxStopContinuations_ThrowsNamingFileAndKey()
    {
        string tempFile = Path.GetTempFileName();
        try
        {
            File.WriteAllText(tempFile, """
            {
                "hooks": {
                    "maxStopContinuations": -1
                }
            }
            """);

            var ex = Assert.Throws<SettingsValidationException>(() =>
            {
                SettingsLoader.LoadAndValidateSettingsFile(tempFile);
            });

            Assert.Equal(tempFile, ex.FilePath);
            Assert.Equal("hooks.maxStopContinuations", ex.Key);
            Assert.Contains(tempFile, ex.Message);
            Assert.Contains("hooks.maxStopContinuations", ex.Message);
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Theory]
    [InlineData("\"5\"")]
    [InlineData("1.5")]
    [InlineData("-1.5")]
    public void LoadAndValidateSettingsFile_NonIntegerMaxStopContinuations_ThrowsNamingFileAndKey(string rawJsonValue)
    {
        string tempFile = Path.GetTempFileName();
        try
        {
            File.WriteAllText(tempFile, $$"""
            {
                "hooks": {
                    "maxStopContinuations": {{rawJsonValue}}
                }
            }
            """);

            var ex = Assert.Throws<SettingsValidationException>(() =>
            {
                SettingsLoader.LoadAndValidateSettingsFile(tempFile);
            });

            Assert.Equal(tempFile, ex.FilePath);
            Assert.Equal("hooks.maxStopContinuations", ex.Key);
            Assert.Contains(tempFile, ex.Message);
            Assert.Contains("hooks.maxStopContinuations", ex.Message);
        }
        finally
        {
            File.Delete(tempFile);
        }
    }
}
