using System.Diagnostics;
using System.Text.Json;
using CodeNinja.Config;

namespace CodeNinja.Tests.Config;

/// <summary>
/// A13: a settings file is read and parsed once, and <c>/config</c> applies a change to exactly the text it validated.
/// </summary>
public sealed class SettingsFileReadTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-settings-read-").FullName;

    private string Project => Path.Combine(_root, "project");
    private string ProjectPath => Path.Combine(Project, ".codeninja", "settings.json");

    public SettingsFileReadTests() => Directory.CreateDirectory(Path.Combine(Project, ".codeninja"));

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void LoadSettingsFile_ReturnsTheSettingsWithTheTextAndRootTheyCameFrom()
    {
        const string text = "{\n  \"tools\": { \"maxIterations\": 5 },\n  \"jev\": { \"model\": \"m\" }\n}\n";
        File.WriteAllText(ProjectPath, text);

        var file = SettingsLoader.LoadSettingsFile(ProjectPath);

        Assert.Equal(text, file.Text);
        Assert.Equal(JsonValueKind.Object, file.Raw.ValueKind);
        Assert.Equal(5, file.Raw.GetProperty("tools").GetProperty("maxIterations").GetInt32());
        Assert.Equal(5, file.Settings.Tools!.MaxIterations);
        Assert.Null(file.Settings.Tools.MaxResultChars);
        Assert.Equal("m", file.Settings.Jev!.Model);
        Assert.Null(file.Settings.Jev.Timeout);
        Assert.Equal(JsonSerializer.Serialize(SettingsLoader.LoadAndValidateSettingsFile(ProjectPath)), JsonSerializer.Serialize(file.Settings));
    }

    [Fact]
    public void LoadSettingsFile_FailsAsTheLoaderDoes()
    {
        File.WriteAllText(ProjectPath, "\n {\"tools\": {\"maxIterations\": 1.5}}");

        var viaFile = Assert.Throws<SettingsValidationException>(() => SettingsLoader.LoadSettingsFile(ProjectPath));
        var viaLoader = Assert.Throws<SettingsValidationException>(() => SettingsLoader.LoadAndValidateSettingsFile(ProjectPath));

        Assert.Equal(viaLoader.Message, viaFile.Message);
        Assert.Contains("LineNumber: 1", viaFile.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Set_FileThatChangesAfterItsRead_EditsTheTextThatWasValidated()
    {
        if (OperatingSystem.IsWindows()) return;

        // A FIFO hands each open its own content (the pause lets the first reader see its end): the first read sees a
        // valid file, a second one would see a file the change could not be applied to. One read never opens it again.
        Run("mkfifo", ProjectPath);
        var writer = new ProcessStartInfo("bash") { RedirectStandardError = true };
        writer.ArgumentList.Add("-c");
        writer.ArgumentList.Add("printf %s \"$1\" > \"$3\"; sleep 1; printf %s \"$2\" > \"$3\"");
        writer.ArgumentList.Add("writer");
        writer.ArgumentList.Add("{\"tools\":{\"maxIterations\":5}}");
        writer.ArgumentList.Add("{\"tools\":{\"maxIterations\":6},\"bogus\":1}");
        writer.ArgumentList.Add(ProjectPath);
        using var process = Process.Start(writer)!;
        try
        {
            var editor = new SettingsEditor(Project, Path.Combine(_root, "xdg"), Path.Combine(_root, "home"));

            var change = await Task.Run(() => editor.Set(SettingsLayer.Project, "tools.timeoutSeconds", "9"))
                .WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal("9", change.Value);
            Assert.Equal("{\n  \"tools\": {\n    \"maxIterations\": 5,\n    \"timeoutSeconds\": 9\n  }\n}\n", File.ReadAllText(ProjectPath));
        }
        finally
        {
            // Still waiting to hand out the second content, which nobody reads.
            process.Kill(true);
        }
    }

    private static void Run(string fileName, string argument)
    {
        using var process = Process.Start(new ProcessStartInfo(fileName, [argument]))!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }
}
