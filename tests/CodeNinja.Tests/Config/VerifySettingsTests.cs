using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Exceptions;
using CodeNinja.Tests.Search;
using CodeNinja.Tests.Session;
using CodeNinja.Tests.Tools;

namespace CodeNinja.Tests.Config;

public sealed class VerifySettingsTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("verify-settings-");
    private string Project => Path.Combine(_temp.FullName, "checkout");
    private string Xdg => Path.Combine(_temp.FullName, "xdg");
    private string Home => Path.Combine(_temp.FullName, "home");
    private string ProjectPath => SettingsLoader.ResolveProjectConfigPath(Project);
    private string LocalPath => SettingsLoader.ResolveProjectConfigPath(Project, local: true);

    public void Dispose() => _temp.Delete(recursive: true);

    private const string _Recipe = """{"inputs":["src"],"outputs":["out"],"build":["python3","build.py"],"test":["pytest","--junitxml","{report}"],"reuse":true}""";

    private Settings Load() => SinkLoggers.UnloggedSettings.Load(Project, xdgConfigHomeOverride: Xdg, userHomeOverride: Home);
    private static string Wrap(string verify) => "{\"tools\":{\"verify\":" + verify + "}}";
    private static string RecipeConfiguration(string mode, string recipe) => Wrap("{\"mode\":\"" + mode + "\",\"recipe\":" + recipe + "}");

    private static void Put(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    [Fact]
    public void DefaultsOff_AndMergesModeAndSolutionSeparately()
    {
        Assert.Null(Load().Tools?.Verify);
        Assert.Equal(new VerifyToolSettings("off"), SettingsLoader.ParseSettingsText("seed", UserSettingsFile.DefaultContent()).Tools?.Verify);
        var userPath = SettingsLoader.ResolveUserConfigPath(Xdg, Home);
        Put(userPath, """{"tools":{"verify":{"solution":"nested/one.slnx"}}}""");
        Put(ProjectPath, """{"tools":{"verify":{"mode":"live"}}}""");
        Put(Path.Combine(Project, "nested", "one.slnx"), "<Solution />");

        Assert.Equal(new VerifyToolSettings("live", "nested/one.slnx"), Load().Tools?.Verify);

        Put(LocalPath, """{"tools":{"verify":{"mode":"off"}}}""");
        File.Delete(Path.Combine(Project, "nested", "one.slnx"));
        Assert.Equal(new VerifyToolSettings("off", "nested/one.slnx"), Load().Tools?.Verify);
    }

    [Theory]
    [InlineData("""{"mode":"snapshots"}""", "tools.verify.mode")]
    [InlineData("""{"mode":"LIVE"}""", "tools.verify.mode")]
    [InlineData("""{"solution":""}""", "tools.verify.solution")]
    [InlineData("""{"solution":"up/../one.sln"}""", "tools.verify.solution")]
    [InlineData("""{"solution":"/checkout/one.slnx"}""", "tools.verify.solution")]
    [InlineData("""{"solution":"C:one.sln"}""", "tools.verify.solution")]
    [InlineData("""{"solution":"nested\\one.sln"}""", "tools.verify.solution")]
    [InlineData("""{"solution":"nested/one.csproj"}""", "tools.verify.solution")]
    public void InvalidLayer_ReportsExactKey(string verify, string key)
    {
        var error = Assert.Throws<SettingsValidationException>(() => SettingsLoader.ParseSettingsText("test", "{\"tools\":{\"verify\":" + verify + "}}"));
        Assert.Equal(key, error.Key);
    }

    [Fact]
    public void SnapshotRequiresExactlyOneEffectiveTarget()
    {
        Put(ProjectPath, Wrap("""{"mode":"snapshot"}"""));
        var missing = Assert.Throws<SettingsValidationException>(Load);
        Assert.Equal(("tools.verify.recipe", ProjectPath), (missing.Key, missing.FilePath));

        Put(ProjectPath, Wrap("""{"mode":"snapshot","solution":"one.slnx"}"""));
        Assert.Equal("tools.verify.solution", Assert.Throws<SettingsValidationException>(Load).Key);
        Put(Path.Combine(Project, "one.slnx"), "<Solution />");
        Assert.Equal(new VerifyToolSettings("snapshot", "one.slnx"), Load().Tools?.Verify);

        Put(LocalPath, Wrap("{\"recipe\":" + _Recipe + "}"));
        var conflict = Assert.Throws<SettingsValidationException>(Load);
        Assert.Equal(("tools.verify.recipe", LocalPath), (conflict.Key, conflict.FilePath));

        Put(ProjectPath, RecipeConfiguration("live", _Recipe));
        Assert.Contains("only a solution", Assert.Throws<SettingsValidationException>(Load).Reason);
        Put(ProjectPath, RecipeConfiguration("off", _Recipe));
        Assert.Equal("off", Load().Tools?.Verify?.Mode);
    }

    [Fact]
    public void SnapshotRecipeIsAtomicAcrossLayersAndRoundTripsThroughSourceGeneration()
    {
        Put(ProjectPath, RecipeConfiguration("snapshot", _Recipe));
        var lower = new Settings(Tools: new ToolSettings(Verify: Load().Tools?.Verify));
        var parsed = SettingsLoader.ParseSettingsText("round-trip", JsonSerializer.Serialize(lower, SettingsJsonContext.Write.Settings));
        var roundTrip = Assert.IsType<VerifyRecipeSettings>(parsed.Tools?.Verify?.Recipe);
        Assert.Equal(["src"], roundTrip.Inputs);
        Assert.Equal(["out"], roundTrip.Outputs);
        Assert.Equal(["python3", "build.py"], roundTrip.Build);
        Assert.Equal(["pytest", "--junitxml", "{report}"], roundTrip.Test);
        Assert.True(roundTrip.Reuse);
        Assert.False(roundTrip.TestOnly);

        Put(LocalPath, Wrap("""{"recipe":{"build":["make"]}}"""));
        var higher = Load().Tools?.Verify;
        Assert.Equal("snapshot", higher?.Mode);
        var replacement = Assert.IsType<VerifyRecipeSettings>(higher?.Recipe);
        Assert.Empty(replacement.Inputs);
        Assert.Empty(replacement.Outputs);
        Assert.Equal(["make"], replacement.Build);
        Assert.Null(replacement.Test);
        Assert.True(replacement.Reuse);

        Put(LocalPath, Wrap("""{"recipe":{"outputs":["new-out"]}}"""));
        Assert.Equal(("tools.verify.recipe.outputs", LocalPath), ErrorLocation(Assert.Throws<SettingsValidationException>(Load)));
    }

    [Theory]
    [InlineData("""{"build":["make"]}""", false, null, true)]
    [InlineData("""{"build":["make"],"reuse":false}""", false, false, false)]
    [InlineData("""{"build":["make"],"reuse":true}""", false, true, true)]
    [InlineData("""{"test":["pytest"]}""", true, null, false)]
    [InlineData("""{"test":["pytest"],"reuse":false}""", true, false, false)]
    public void RecipeDefaultsAndExplicitReuseRoundTrip(string recipe, bool testOnly, bool? wireReuse, bool reuse)
    {
        var settings = SettingsLoader.ParseSettingsText("test", RecipeConfiguration("snapshot", recipe));
        var json = JsonSerializer.Serialize(settings, SettingsJsonContext.Write.Settings);
        var wireRecipe = JsonElement.Parse(json).GetProperty("tools").GetProperty("verify").GetProperty("recipe");
        Assert.False(wireRecipe.TryGetProperty("inputs", out _));
        Assert.False(wireRecipe.TryGetProperty("outputs", out _));
        Assert.False(wireRecipe.TryGetProperty("exclude", out _));
        Assert.False(wireRecipe.TryGetProperty("filterArgs", out _));
        Assert.False(wireRecipe.TryGetProperty("environment", out _));
        Assert.Equal(!testOnly, wireRecipe.TryGetProperty("build", out _));
        Assert.Equal(wireReuse.HasValue, wireRecipe.TryGetProperty("reuse", out var reuseProperty));
        if (wireReuse.HasValue) Assert.Equal(wireReuse.Value, reuseProperty.GetBoolean());

        var parsed = SettingsLoader.ParseSettingsText("default round-trip", json);
        var roundTrip = Assert.IsType<VerifyRecipeSettings>(parsed.Tools?.Verify?.Recipe);
        Assert.Empty(roundTrip.Inputs);
        Assert.Empty(roundTrip.Outputs);
        Assert.Null(roundTrip.Environment);
        Assert.Equal(testOnly, roundTrip.TestOnly);
        Assert.Equal(reuse, roundTrip.Reuse);
    }

    [Theory]
    [InlineData("development")]
    [InlineData("isolated")]
    public void PortableGlobsAndExtendedRecipeFieldsRoundTrip(string environment)
    {
        var recipe = $$"""{"inputs":["src","src/**/*.cs","tests/test_?.py"],"exclude":["src/private","src/generated/**/*.cs"],"outputs":["out/*.stamp"],"build":["node_modules/.bin/tsc"],"test":[".venv/bin/python","-m","pytest","--junitxml","{report}"],"filterArgs":["-k","{filter}"],"environment":"{{environment}}"}""";
        var settings = SettingsLoader.ParseSettingsText("test", RecipeConfiguration("snapshot", recipe));
        var json = JsonSerializer.Serialize(settings, SettingsJsonContext.Write.Settings);
        var wireRecipe = JsonElement.Parse(json).GetProperty("tools").GetProperty("verify").GetProperty("recipe");
        Assert.Equal(JsonValueKind.Array, wireRecipe.GetProperty("filterArgs").ValueKind);

        var parsed = SettingsLoader.ParseSettingsText("extended round-trip", json);
        var roundTrip = Assert.IsType<VerifyRecipeSettings>(parsed.Tools?.Verify?.Recipe);
        Assert.Equal(["src", "src/**/*.cs", "tests/test_?.py"], roundTrip.Inputs);
        Assert.Equal(["src/private", "src/generated/**/*.cs"], roundTrip.Exclude);
        Assert.Equal(["out/*.stamp"], roundTrip.Outputs);
        Assert.Equal(["node_modules/.bin/tsc"], roundTrip.Build);
        Assert.Equal([".venv/bin/python", "-m", "pytest", "--junitxml", "{report}"], roundTrip.Test);
        Assert.Equal(["-k", "{filter}"], roundTrip.FilterArgs);
        Assert.Equal(environment, roundTrip.Environment);
        Assert.True(roundTrip.Reuse);
    }

    [Fact]
    public void TestOnlySnapshotRecipeReplacesBuildRecipeAndRoundTrips()
    {
        Put(ProjectPath, RecipeConfiguration("snapshot", _Recipe));
        Put(LocalPath, Wrap("""{"recipe":{"Inputs":["src","tests"],"TEST":["python3","-B","-m","unittest","discover"],"reuse":false}}"""));
        var verify = Assert.IsType<VerifyToolSettings>(Load().Tools?.Verify);
        Assert.Equal(VerifyToolSettings.Snapshot, verify.Mode);
        var recipe = Assert.IsType<VerifyRecipeSettings>(verify.Recipe);
        Assert.True(recipe.TestOnly);
        Assert.Empty(recipe.Build);
        Assert.Empty(recipe.Outputs);
        Assert.False(recipe.Reuse);

        var json = JsonSerializer.Serialize(new Settings(Tools: new ToolSettings(Verify: verify)), SettingsJsonContext.Write.Settings);
        var wireRecipe = JsonElement.Parse(json).GetProperty("tools").GetProperty("verify").GetProperty("recipe");
        Assert.False(wireRecipe.TryGetProperty("build", out _));
        Assert.False(wireRecipe.TryGetProperty("outputs", out _));
        Assert.False(wireRecipe.TryGetProperty("testOnly", out _));
        var parsed = SettingsLoader.ParseSettingsText("test-only round-trip", json);
        var roundTrip = Assert.IsType<VerifyRecipeSettings>(parsed.Tools?.Verify?.Recipe);
        Assert.True(roundTrip.TestOnly);
        Assert.Equal(["src", "tests"], roundTrip.Inputs);
        Assert.Equal(["python3", "-B", "-m", "unittest", "discover"], roundTrip.Test);
    }

    private static (string Key, string File) ErrorLocation(SettingsValidationException error) => (error.Key, error.FilePath);

    [Theory]
    [InlineData("""{"inputs":[],"outputs":["out"],"build":["make"]}""", "inputs")]
    [InlineData("""{"inputs":null,"build":["make"]}""", "inputs")]
    [InlineData("""{"inputs":["src"],"outputs":["out"],"build":["make"],"Inputs":["also"]}""", "Inputs")]
    [InlineData("""{"build":["make"],"reuse":"true"}""", "reuse")]
    [InlineData("""{"build":["make"],"reuse":null}""", "reuse")]
    [InlineData("""{"build":["make"],"cwd":"src"}""", "cwd")]
    [InlineData("""{"outputs":["out"]}""", "outputs")]
    [InlineData("""{"outputs":["out"],"test":["pytest"]}""", "outputs")]
    [InlineData("""{"outputs":[],"build":["make"]}""", "outputs")]
    [InlineData("""{"outputs":null,"build":["make"]}""", "outputs")]
    [InlineData("""{"build":[],"test":["pytest"]}""", "build")]
    [InlineData("""{"build":null,"test":["pytest"]}""", "build")]
    [InlineData("""{"inputs":["src"]}""", "test")]
    [InlineData("""{"test":null}""", "test")]
    [InlineData("""{"test":[]}""", "test")]
    [InlineData("""{"test":["sh","-c","pytest"]}""", "test")]
    [InlineData("""{"test":["pytest"],"reuse":true}""", "reuse")]
    [InlineData("""{"test":["pytest"],"testOnly":true}""", "testOnly")]
    [InlineData("""{"test":["pytest"],"environment":null}""", "environment")]
    [InlineData("""{"test":["pytest"],"environment":"Development"}""", "environment")]
    [InlineData("""{"test":["pytest"],"environment":{"PATH":"tools"}}""", "environment")]
    [InlineData("""{"test":["pytest"],"exclude":[]}""", "exclude")]
    [InlineData("""{"test":["pytest"],"exclude":null}""", "exclude")]
    [InlineData("""{"test":["pytest"],"exclude":["/out/**"]}""", "exclude")]
    [InlineData("""{"test":["pytest"],"exclude":["out/../**"]}""", "exclude")]
    [InlineData("""{"test":["pytest"],"exclude":["src/.env*"]}""", "exclude")]
    [InlineData("""{"build":["make"],"outputs":["out/**/.git/config"]}""", "outputs")]
    [InlineData("""{"build":["make"],"filterArgs":["{filter}"]}""", "filterArgs")]
    [InlineData("""{"test":["pytest"],"filterArgs":null}""", "filterArgs")]
    [InlineData("""{"test":["pytest"],"filterArgs":[]}""", "filterArgs")]
    [InlineData("""{"test":["pytest"],"filterArgs":["-k"]}""", "filterArgs")]
    [InlineData("""{"test":["pytest"],"filterArgs":["{filter}","{filter}"]}""", "filterArgs")]
    [InlineData("""{"test":["pytest"],"filterArgs":["-k={filter}"]}""", "filterArgs")]
    [InlineData("""{"test":["pytest"],"filterArgs":["{filter}","{report}"]}""", "filterArgs")]
    [InlineData("""{"test":["pytest"],"filterArgs":["{filter}","../other"]}""", "filterArgs")]
    [InlineData("""{"test":["pytest"],"filterArgs":["{filter}","--root=/outside"]}""", "filterArgs")]
    [InlineData("""{"test":["pytest"],"filterArgs":["{filter}","a;b"]}""", "filterArgs")]
    [InlineData("""{"test":["pytest","{filter}"]}""", "test")]
    public void MalformedRecipeReportsExactKey(string recipe, string key)
    {
        var error = Assert.Throws<SettingsValidationException>(() => SettingsLoader.ParseSettingsText("test", RecipeConfiguration("snapshot", recipe)));
        Assert.Equal($"tools.verify.recipe.{key}", error.Key);
    }

    [Theory]
    [InlineData("""["/src"]""")]
    [InlineData("""["."]""")]
    [InlineData("""["lib/../src"]""")]
    [InlineData("""["C:src"]""")]
    [InlineData("""["lib\\src"]""")]
    [InlineData("""["lib/\u001fsrc"]""")]
    [InlineData("""["src/**tail"]""")]
    [InlineData("""["src/***"]""")]
    [InlineData("""["src/[ab]"]""")]
    [InlineData("""["src/**/../out"]""")]
    [InlineData("""["src//**"]""")]
    [InlineData("""["src/**/"]""")]
    [InlineData("""["src/**/*.css","Src/**/*.js"]""")]
    [InlineData("""["src/*","src/*"]""")]
    [InlineData("""["**/.ssh/*.txt"]""")]
    [InlineData("""["src/**/*.pem"]""")]
    [InlineData("""[".GiT/config"]""")]
    [InlineData("""["nested/.agents"]""")]
    [InlineData("""["nested/.dotnet"]""")]
    [InlineData("""[".codeninja/settings.jsonc"]""")]
    [InlineData("""["src/.ENV.local"]""")]
    [InlineData("""["src/credentials/private.txt"]""")]
    [InlineData("""["src/private.PEM"]""")]
    [InlineData("""["src/CON.txt"]""")]
    [InlineData("""["CODENI~1/state"]""")]
    [InlineData("""["src","src"]""")]
    [InlineData("""["src/file","src"]""")]
    [InlineData("""["src/one","Src/two"]""")]
    [InlineData("""["café/one","cafe\u0301/two"]""")]
    public void RecipePathsRejectUnsafeOrAliasedInputs(string paths)
    {
        var error = Assert.Throws<SettingsValidationException>(() => SettingsLoader.ParseSettingsText("test", RecipeConfiguration("snapshot", _Recipe.Replace("[\"src\"]", paths, StringComparison.Ordinal))));
        Assert.Equal("tools.verify.recipe.inputs", error.Key);
    }

    [Fact]
    public void RecipePathsRejectOverlapAndObserveMergedSensitivePatterns()
    {
        var overlap = _Recipe.Replace("[\"out\"]", "[\"src/compiled\"]", StringComparison.Ordinal);
        Assert.Equal("tools.verify.recipe.outputs", Assert.Throws<SettingsValidationException>(
            () => SettingsLoader.ParseSettingsText("test", RecipeConfiguration("snapshot", overlap))).Key);

        Put(SettingsLoader.ResolveUserConfigPath(Xdg, Home), """{"search":{"sensitiveFiles":["out"]}}""");
        Put(ProjectPath, RecipeConfiguration("snapshot", _Recipe));
        Assert.Equal(("tools.verify.recipe.outputs", ProjectPath), ErrorLocation(Assert.Throws<SettingsValidationException>(Load)));
    }

    [Fact]
    public void RecipePathListsAreBounded()
    {
        static string Paths(int count) => "[" + string.Join(",", Enumerable.Range(1, count).Select(i => $"\"src/file{i}\"")) + "]";
        string FromCount(int count) => RecipeConfiguration("snapshot", _Recipe.Replace("[\"src\"]", Paths(count), StringComparison.Ordinal));
        Assert.Equal(64, SettingsLoader.ParseSettingsText("test", FromCount(64)).Tools?.Verify?.Recipe?.Inputs.Count);
        Assert.Equal("tools.verify.recipe.inputs", Assert.Throws<SettingsValidationException>(() => SettingsLoader.ParseSettingsText("test", FromCount(65))).Key);
    }

    [Theory]
    [InlineData("""["python3 build.py"]""")]
    [InlineData("""["/bin/make"]""")]
    [InlineData("""["C:/tools/make"]""")]
    [InlineData("""["tools\\make"]""")]
    [InlineData("""["tools/../make"]""")]
    [InlineData("""["././make"]""")]
    [InlineData("""["tools/*"]""")]
    [InlineData("""["tools/bash"]""")]
    [InlineData("""["tools/env.exe"]""")]
    [InlineData("""["tools/build.cmd"]""")]
    [InlineData("""[".env/scripts/make"]""")]
    [InlineData("""["tools/secrets/make"]""")]
    [InlineData("""["tools/make.pem"]""")]
    [InlineData("""[".git/make"]""")]
    [InlineData("""["bash","-c","make"]""")]
    [InlineData("""["cmd.exe","/c","make"]""")]
    [InlineData("""["env","make"]""")]
    [InlineData("""["python3","{report}"]""")]
    [InlineData("""["make","src; make other"]""")]
    [InlineData("""["make","src\nother"]""")]
    [InlineData("""["make","src/../other"]""")]
    [InlineData("""["make","/outside"]""")]
    [InlineData("""["make","--out=/outside"]""")]
    [InlineData("""["make","--out=C:\\outside"]""")]
    [InlineData("""["make","--out=..\\outside"]""")]
    [InlineData("""[]""")]
    public void RecipeBuildRequiresAPlainBoundedArgv(string build)
    {
        var recipe = _Recipe.Replace("[\"python3\",\"build.py\"]", build, StringComparison.Ordinal);
        var error = Assert.Throws<SettingsValidationException>(() => SettingsLoader.ParseSettingsText("test", RecipeConfiguration("snapshot", recipe)));
        Assert.Equal("tools.verify.recipe.build", error.Key);
    }

    [Theory]
    [InlineData("make")]
    [InlineData("./check")]
    [InlineData("tools/build")]
    [InlineData(".venv/bin/python")]
    [InlineData("node_modules/.bin/tsc")]
    public void RecipeArgvAcceptsBareNamesAndRelativeExecutables(string executable) =>
        Assert.True(VerifyRecipeSettings.IsExecutableName(executable));

    [Fact]
    public void RelativeExecutablesObserveMergedSensitivePatterns()
    {
        Put(SettingsLoader.ResolveUserConfigPath(Xdg, Home), """{"search":{"sensitiveFiles":["tools/hidden"]}}""");
        Put(ProjectPath, RecipeConfiguration("snapshot", """{"build":["./tools/hidden/build"]}"""));
        Assert.Equal(("tools.verify.recipe.build", ProjectPath), ErrorLocation(Assert.Throws<SettingsValidationException>(Load)));
    }

    [Theory]
    [InlineData("test_short")]
    [InlineData("Tests.Suite.Case-1")]
    [InlineData("^TestParse$")]
    [InlineData("tests/test_example.py::TestSuite::test_case[data-name]")]
    [InlineData("tests/path with spaces/test_file.py")]
    [InlineData("(unit or smoke) and not slow")]
    public void RecipeDefersPlainTestFiltersToConfiguredArgv(string filter) =>
        Assert.True(VerifyRecipeSettings.IsTestFilter(filter));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("--help")]
    [InlineData(" --help")]
    [InlineData("@options.txt")]
    [InlineData("/tmp/test.py")]
    [InlineData("(not /tmp/test.py)")]
    [InlineData("C:/tmp/test.py")]
    [InlineData("C:relative.py")]
    [InlineData("tests/../test.py")]
    [InlineData("(not ../test.py)")]
    [InlineData("test\n")]
    [InlineData("test\teither")]
    [InlineData("test;other")]
    [InlineData("test&&other")]
    [InlineData("test*name")]
    [InlineData("test$HOME")]
    [InlineData("test`echo`")]
    public void RecipeRejectsOptionPathAndShellSyntaxInTestFilters(string? filter) =>
        Assert.False(VerifyRecipeSettings.IsTestFilter(filter));

    [Fact]
    public void RecipeFilterTextAndArgvAreBounded()
    {
        Assert.True(VerifyRecipeSettings.IsTestFilter(new string('t', 256)));
        Assert.False(VerifyRecipeSettings.IsTestFilter(new string('t', 257)));

        string Configuration(IEnumerable<string> argv) => RecipeConfiguration("snapshot", "{\"test\":[\"pytest\"],\"filterArgs\":[\"{filter}\"," +
            string.Join(",", argv.Select(arg => $"\"{arg}\"")) + "]}");
        Assert.Equal("tools.verify.recipe.filterArgs", Assert.Throws<SettingsValidationException>(() =>
            SettingsLoader.ParseSettingsText("test", Configuration(Enumerable.Repeat("-k", 64)))).Key);
        Assert.Equal("tools.verify.recipe.filterArgs", Assert.Throws<SettingsValidationException>(() =>
            SettingsLoader.ParseSettingsText("test", Configuration(Enumerable.Repeat(new string('a', 1024), 8)))).Key);
    }

    [Theory]
    [InlineData("""["pytest","--junitxml={report}"]""")]
    [InlineData("""["pytest","{report}","{report}"]""")]
    [InlineData("""["pytest","{unknown}"]""")]
    [InlineData("""["{report}"]""")]
    public void RecipeOnlyTestAcceptsOneExactReportArgument(string test)
    {
        var recipe = _Recipe.Replace("[\"pytest\",\"--junitxml\",\"{report}\"]", test, StringComparison.Ordinal);
        var error = Assert.Throws<SettingsValidationException>(() => SettingsLoader.ParseSettingsText("test", RecipeConfiguration("snapshot", recipe)));
        Assert.Equal("tools.verify.recipe.test", error.Key);
    }

    [Fact]
    public void LiveRequiresAnExistingRegularSolution_AndAttributesErrorsToTheRecipe()
    {
        Put(ProjectPath, """{"tools":{"verify":{"mode":"live"}}}""");
        Put(LocalPath, """{"tools":{"maxRepairs":1}}""");
        var missing = Assert.Throws<SettingsValidationException>(Load);
        Assert.Equal(("tools.verify.solution", ProjectPath), (missing.Key, missing.FilePath));

        Put(LocalPath, """{"tools":{"verify":{"solution":"missing.sln"}}}""");
        var absent = Assert.Throws<SettingsValidationException>(Load);
        Assert.Equal(("tools.verify.solution", LocalPath), (absent.Key, absent.FilePath));
        Directory.CreateDirectory(Path.Combine(Project, "missing.sln"));
        Assert.Equal("tools.verify.solution", Assert.Throws<SettingsValidationException>(Load).Key);
    }

    [SymlinkFact]
    public void LiveRejectsLinksAtAnyRecipeComponent()
    {
        var target = _temp.CreateSubdirectory("outside").FullName;
        var solution = Path.Combine(target, "one.sln");
        Put(solution, "");
        Put(ProjectPath, """{"tools":{"verify":{"mode":"live","solution":"one.sln"}}}""");
        File.CreateSymbolicLink(Path.Combine(Project, "one.sln"), solution);
        Assert.Equal("tools.verify.solution", Assert.Throws<SettingsValidationException>(Load).Key);

        Directory.CreateSymbolicLink(Path.Combine(Project, "nested"), target);
        Put(ProjectPath, """{"tools":{"verify":{"mode":"live","solution":"nested/one.sln"}}}""");
        Assert.Equal("tools.verify.solution", Assert.Throws<SettingsValidationException>(Load).Key);
    }

    [Fact]
    public void LiveRejectsHardLinkedSolutions()
    {
        var target = Path.Combine(_temp.FullName, "outside.slnx");
        Put(target, "<Solution />");
        Put(ProjectPath, """{"tools":{"verify":{"mode":"live","solution":"one.slnx"}}}""");
        File.CreateHardLink(Path.Combine(Project, "one.slnx"), target);
        Assert.Equal("tools.verify.solution", Assert.Throws<SettingsValidationException>(Load).Key);
    }

    [PlatformFact(Needs.Unix)]
    public async Task LiveRejectsFifosWithoutOpeningThem()
    {
        Put(ProjectPath, """{"tools":{"verify":{"mode":"live","solution":"one.sln"}}}""");
        await TestFifo.CreateAsync(Path.Combine(Project, "one.sln"));
        Assert.Equal("tools.verify.solution", Assert.Throws<SettingsValidationException>(Load).Key);
    }

    [Fact]
    public void Editor_RequiresRestart_AndLeavesAValidRecipeIntactOnError()
    {
        var editor = new SettingsEditor(Project, Xdg, Home);
        var mode = SettingsEditor.Require("tools.verify.mode");
        var solution = SettingsEditor.Require("tools.verify.solution");
        Assert.False(mode.Live);
        Assert.False(solution.Live);
        Assert.Equal("\"off\"", editor.Show(mode).Effective.Value);
        Assert.Throws<SettingsEditException>(() => editor.Set(SettingsLayer.Project, mode.Name, "live"));
        Assert.False(File.Exists(ProjectPath));

        Put(Path.Combine(Project, "one.sln"), "");
        editor.Set(SettingsLayer.Project, solution.Name, "one.sln");
        editor.Set(SettingsLayer.Project, mode.Name, "live");
        Assert.Throws<SettingsEditException>(() => editor.Unset(SettingsLayer.Project, solution.Name));
        Assert.Equal(new VerifyToolSettings("live", "one.sln"), Load().Tools?.Verify);
    }

    [Fact]
    public void EditorValidatesAndEditsTheEntireSnapshotRecipeBeforePublishing()
    {
        var editor = new SettingsEditor(Project, Xdg, Home);
        var recipe = SettingsEditor.Require("tools.verify.recipe");
        Assert.False(recipe.Live);
        Assert.Null(SettingsEditor.Find("tools.verify.recipe.build"));
        Assert.Throws<SettingsEditException>(() => editor.Set(SettingsLayer.Project, "tools.verify.mode", "snapshot"));
        Assert.False(File.Exists(ProjectPath));

        editor.Set(SettingsLayer.Project, recipe.Name, _Recipe);
        editor.Set(SettingsLayer.Project, "tools.verify.mode", "snapshot");
        var saved = File.ReadAllText(ProjectPath);
        Assert.Throws<SettingsEditException>(() => editor.Set(SettingsLayer.Project, recipe.Name, """{"build":[]}"""));
        Assert.Throws<SettingsEditException>(() => editor.Set(SettingsLayer.Project, "tools.verify.solution", "other.sln"));
        Assert.Throws<SettingsEditException>(() => editor.Unset(SettingsLayer.Project, recipe.Name));
        Assert.Equal(saved, File.ReadAllText(ProjectPath));
        Assert.Equal(SettingsLayer.Project, editor.Show(recipe).Effective.Source);
        Assert.True(Load().Tools?.Verify?.Recipe?.Reuse);

        var restricted = new SettingsEditor(Project, Xdg, Home) { Restricted = true };
        Assert.Throws<SettingsEditException>(() => restricted.Set(SettingsLayer.Project, recipe.Name, _Recipe));
        Assert.Empty(restricted.Show(recipe).Layers);
    }

    [Theory]
    [InlineData(VerifyToolSettings.Live)]
    [InlineData(VerifyToolSettings.Snapshot)]
    public void Harness_ExposesVerifyOnlyForTrustedOptInAndEffectiveShell(string mode)
    {
        var live = new Settings(Tools: new ToolSettings(Shell: "bash", Verify: new VerifyToolSettings(mode, "one.sln")));
        var standard = HarnessPolicy.Resolve(live, AgentMode.Edit);
        Assert.True(standard.Includes("Verify"));
        Assert.True(standard.VerifyEnabled);
        Assert.Null(standard.ToolNames);
        Assert.False(HarnessPolicy.Resolve(new Settings(), AgentMode.Edit).Includes("Verify"));
        Assert.False(HarnessPolicy.Resolve(live with { Restricted = true }, AgentMode.Edit).Includes("Verify"));
        Assert.False(HarnessPolicy.Resolve(live with { Harness = new HarnessSettings("lean") }, AgentMode.Edit).Includes("Verify"));

        var custom = live with { Harness = new HarnessSettings("custom", Tools: ["Read", "Bash", "Verify"]) };
        Assert.True(HarnessPolicy.Resolve(custom, AgentMode.Edit).Includes("Verify"));
        var off = custom with { Tools = new ToolSettings(Shell: "bash", Verify: new VerifyToolSettings("off")) };
        Assert.DoesNotContain("Verify", HarnessPolicy.Resolve(off, AgentMode.Edit).ToolNames!);
        var noShell = live with { Harness = new HarnessSettings("custom", Tools: ["Read", "Verify"]) };
        Assert.Contains("selected shell (Bash)", Assert.Throws<SettingsValidationException>(() => HarnessPolicy.Resolve(noShell, AgentMode.Edit)).Reason);
    }
}
