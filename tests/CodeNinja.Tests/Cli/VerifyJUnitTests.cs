using CodeNinja.Cli;
using CodeNinja.Config;

namespace CodeNinja.Tests.Cli;

public sealed class VerifyJUnitTests : IDisposable
{
    // pytest --junitxml (default xunit2): only the inner suite provides counts.
    private const string _Pytest = """
        <?xml version="1.0" encoding="utf-8"?>
        <testsuites name="pytest tests">
          <testsuite name="pytest" errors="0" failures="0" skipped="1" tests="2" time="0.041" timestamp="2026-06-02T09:10:11.123456+00:00" hostname="runner">
            <properties><property name="BUILD" value="debug &amp; local" /></properties>
            <testcase classname="tests.test_stats" name="test_mean[1-2]" time="0.031" />
            <testcase classname="tests.test_stats" name="test_optional" time="0.000">
              <skipped type="pytest.skip" message="not installed">/work/tests/test_stats.py:18: not installed</skipped>
            </testcase>
          </testsuite>
        </testsuites>
        """;

    // jest-junit: aggregate counts at the root and separate suites for test files.
    private const string _Jest = """
        <?xml version="1.0" encoding="UTF-8"?>
        <testsuites name="jest tests" tests="3" failures="0" errors="0" time="0.461">
          <testsuite name="stats" errors="0" failures="0" skipped="1" timestamp="2026-06-02T09:10:11" time="0.105" tests="2">
            <testcase classname="stats mean" name="stats mean" time="0.002" />
            <testcase classname="stats empty" name="stats empty" time="0"><skipped /></testcase>
          </testsuite>
          <testsuite name="parse" errors="0" failures="0" skipped="0" timestamp="2026-06-02T09:10:11" time="0.103" tests="1">
            <testcase classname="parse inputs" name="parse inputs" time="0.001" />
          </testsuite>
        </testsuites>
        """;

    private const string _Standalone = """
        <testsuite name="fixture" timestamp="2026-06-02T09:10:11">
          <testcase name="minimal" />
          <testcase name="with metadata" classname="example.Fixture" file="fixture.test" line="42" time="0.003">
            <properties><property name="seed" value="42" /></properties>
            <system-out><![CDATA[diagnostics <not an outcome>]]></system-out>
          </testcase>
        </testsuite>
        """;

    private readonly string _root = ProjectTrust.Canonical(Directory.CreateTempSubdirectory("verify-junit-").FullName);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData(_Pytest, "1 passed, 0 failed, 1 skipped")]
    [InlineData(_Jest, "2 passed, 0 failed, 1 skipped")]
    [InlineData(_Standalone, "2 passed, 0 failed, 0 skipped")]
    public async Task AcceptsNamedCasesFromCommonReportShapes(string xml, string expected)
    {
        var result = await TestAsync(xml);
        Assert.True(result.Passed, result.Output);
        Assert.Equal(expected, result.Output);
    }

    [Theory]
    [InlineData(null, 0, "invalid or missing JUnit report")]
    [InlineData(_Pytest, 1, "exit code: 1")]
    [InlineData("<testsuite><testcase name='skipped'><skipped/></testcase></testsuite>", 0, "no tests executed")]
    [InlineData("<testsuite><testcase name='pass'/><testcase name='broken'><error/></testcase></testsuite>", 0, "1 failed")]
    [InlineData("<testsuite tests='1' disabled='1'><testcase name='case'/></testsuite>", 0, "JUnit disabled count")]
    [InlineData("<testsuites tests='2'><testsuite tests='1'><testcase name='case'/></testsuite></testsuites>", 0, "JUnit tests count")]
    [InlineData("<testsuite><testcase name='case' status='notrun'/></testsuite>", 0, "unsupported or inconsistent JUnit")]
    [InlineData("<testsuite><testcase name='case'><result>unknown</result></testcase></testsuite>", 0, "unsupported or inconsistent JUnit")]
    [InlineData("<testsuite><testcase name='case'><properties><property name='nested'><failure/></property></properties></testcase></testsuite>", 0, "unsupported or inconsistent JUnit")]
    public async Task RefusesUnprovenSuccessEvenWithValidStdoutSummary(string? xml, int exitCode, string expected)
    {
        var result = await TestAsync(xml, exitCode);
        Assert.False(result.Passed);
        Assert.Contains(expected, result.Output);
    }

    private Task<VerifyExecution> TestAsync(string? xml, int exitCode = 0)
    {
        var mirror = Directory.CreateDirectory(Path.Combine(_root, "mirror")).FullName;
        var tools = Directory.CreateDirectory(Path.Combine(_root, "tools")).FullName;
        var executable = Path.Combine(tools, OperatingSystem.IsWindows() ? "runner.exe" : "runner");
        File.WriteAllText(executable, "test stub");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var commands = new VerifyCommands(mirror, new VerifyRecipeSettings
        {
            Inputs = ["src"], Outputs = ["out"], Build = ["runner"], Test = ["runner", "--report", "{report}"]
        })
        {
            SearchPath = () => tools,
            Run = (start, _, _) =>
            {
                if (xml is not null) File.WriteAllText(start.ArgumentList[^1], xml);
                return Task.FromResult(new ProcessRunResult(exitCode, "codeninja-tests: passed=1 failed=0 skipped=0", "", false, false, false));
            }
        };
        return commands.TestAsync(null, default);
    }
}
