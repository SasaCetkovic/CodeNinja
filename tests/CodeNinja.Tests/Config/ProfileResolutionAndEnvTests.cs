using CodeNinja.Config;
using Xunit;

namespace CodeNinja.Tests.Config;

public class ProfileResolutionAndEnvTests
{
    [Fact]
    public void ResolveProfile_WithSetEnvironmentVariable_SubstitutesValue()
    {
        string varName = "TEST_API_KEY_" + Guid.NewGuid().ToString("N");
        string expectedSecret = "secret-token-12345";
        Environment.SetEnvironmentVariable(varName, expectedSecret);

        try
        {
            var profile = new Profile(
                ModelId: "test-model",
                Provider: new ProviderSettings(Endpoint: "https://api.test.com/v1", ApiKey: $"${{{varName}}}"),
                Protocol: "chat-completions"
            );

            var resolved = ProfileResolver.ResolveProfile(profile, "test-profile");

            Assert.Equal(expectedSecret, resolved.ApiKey);
            Assert.Equal(expectedSecret, resolved.Provider?.ApiKey);
        }
        finally
        {
            Environment.SetEnvironmentVariable(varName, null);
        }
    }

    [Fact]
    public void ResolveProfile_WithUnsetEnvironmentVariable_ThrowsUnsetEnvironmentVariableException()
    {
        string unsetVarName = "UNSET_KEY_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(unsetVarName, null); // Ensure unset

        var profile = new Profile(
            ModelId: "test-model",
            Provider: new ProviderSettings(Endpoint: "https://api.test.com/v1", ApiKey: $"${{{unsetVarName}}}"),
            Protocol: "chat-completions"
        );

        var ex = Assert.Throws<UnsetEnvironmentVariableException>(() =>
        {
            ProfileResolver.ResolveProfile(profile, "test-profile");
        });

        Assert.Equal(unsetVarName, ex.VariableName);
        Assert.Contains(unsetVarName, ex.Message);
        Assert.Contains("test-profile", ex.Message);
    }

    [Fact]
    public void ResolveProfile_ResolvesEnvVariablesInExtras()
    {
        string varName = "AFFINITY_ID_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(varName, "cluster-node-9");

        try
        {
            var profile = new Profile(
                ModelId: "test-model",
                Extras: new Dictionary<string, object?>
                {
                    ["sessionAffinity"] = $"${{{varName}}}"
                }
            );

            var resolved = ProfileResolver.ResolveProfile(profile, "test-profile");
            Assert.Equal("cluster-node-9", resolved.Extras?["sessionAffinity"]);
        }
        finally
        {
            Environment.SetEnvironmentVariable(varName, null);
        }
    }

    // DW-138: the not-found message labels the profile name (ESC and BEL become '_').
    [Fact]
    public void ResolveProfile_UnknownProfileName_MessageLabelsName()
    {
        var settings = new Settings(Profiles: new Dictionary<string, Profile> { ["p"] = new(ModelId: "m") });

        var ex = Assert.Throws<KeyNotFoundException>(() =>
            ProfileResolver.ResolveProfile(settings, "x\u001b]0;t\u0007"));

        Assert.Equal("Profile 'x_]0;t_' not found in settings.", ex.Message);
        McpSettingsTests.AssertSafeLabelText(ex.Message);
    }

    // DW-138: the unset-variable message labels the profile name; the exception's properties stay raw.
    [Fact]
    public void ResolveProfile_UnsetVariable_MessageLabelsProfileNameAndPropertiesStayRaw()
    {
        string unsetVarName = "UNSET_KEY_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(unsetVarName, null);
        const string profileName = "p\u001b\u202e";
        var settings = new Settings(Profiles: new Dictionary<string, Profile>
        {
            [profileName] = new(ModelId: "m", ApiKey: $"${{{unsetVarName}}}")
        });

        var ex = Assert.Throws<UnsetEnvironmentVariableException>(() =>
            ProfileResolver.ResolveProfile(settings, profileName));

        Assert.Equal($"Environment variable '{unsetVarName}' referenced in profile 'p__' is not set.", ex.Message);
        Assert.Equal(unsetVarName, ex.VariableName);
        Assert.Equal(profileName, ex.ProfileName);
        McpSettingsTests.AssertSafeLabelText(ex.Message);
    }

    // DW-138: the message labels the variable name and falls back to 'unknown'; VariableName stays raw.
    [Fact]
    public void UnsetEnvironmentVariableException_LabelsVariableNameAndDefaultsProfileToUnknown()
    {
        var ex = new UnsetEnvironmentVariableException("V\u001b", null);

        Assert.Equal("Environment variable 'V_' referenced in profile 'unknown' is not set.", ex.Message);
        Assert.Equal("V\u001b", ex.VariableName);
        Assert.Null(ex.ProfileName);
    }
}
