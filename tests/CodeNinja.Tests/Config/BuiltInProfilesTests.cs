using System.Text.Json;
using System.Text.Json.Serialization;
using CodeNinja.Config;
using Xunit;

namespace CodeNinja.Tests.Config;

/// <summary>The built-in profiles are valid settings profiles: written into a user settings file, each loads unchanged.</summary>
public class BuiltInProfilesTests
{
    private static readonly JsonSerializerOptions Options = new(TestJson.Options) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    [Fact]
    public void EveryBuiltInProfile_PassesSettingsValidation_AndLoadsUnchanged_WhenWrittenAsASettingsProfile()
    {
        var builtIns = BuiltInProfiles.GetDefaultSettings().Profiles!;
        // Under new names, so a loaded profile cannot be the built-in one itself.
        var written = BuiltInProfiles.StartCandidates.ToDictionary(name => "mine " + name, name => builtIns[name]);
        string root = Directory.CreateTempSubdirectory("cn-builtin-profiles-").FullName;
        string project = Path.Combine(root, "project");
        string xdg = Path.Combine(root, "xdg");
        Directory.CreateDirectory(project);
        Directory.CreateDirectory(Path.Combine(xdg, "codeninja"));
        try
        {
            File.WriteAllText(Path.Combine(xdg, "codeninja", "settings.json"),
                JsonSerializer.Serialize(new Settings(Profiles: written), Options));

            var loaded = SinkLoggers.UnloggedSettings.Load(project, null, xdg, Path.Combine(root, "home"), TextWriter.Null).Profiles!;

            Assert.All(written, entry =>
                Assert.Equal(JsonSerializer.Serialize(entry.Value, Options), JsonSerializer.Serialize(loaded[entry.Key], Options)));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
