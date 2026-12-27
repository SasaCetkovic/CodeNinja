using CodeNinja.Cli;
using CodeNinja.Utilities;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// <see cref="HerdrReporter"/> with a fake runner: when the <c>HERDR_*</c> variables make a reporter, the argument lists
/// of <c>pane report-agent</c> and <c>pane release-agent</c>, a <c>--seq</c> that only rises, only the latest state
/// reported once one is in flight, a failure raised for the owner to log, and nothing reported after the release.
/// </summary>
public sealed class HerdrReporterTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private readonly string _root = Directory.CreateTempSubdirectory("cn-herdr-runner-").FullName;

    public void Dispose() => Directory.Delete(_root, true);

    /// <summary>
    /// A fake <c>herdr</c>: it appends its arguments, separated by <c>|</c>, as one line to <c>args</c>, and answers
    /// <c>fail</c> with a stderr line and exit 4 and <c>silent</c> with exit 3 and no output.
    /// </summary>
    private string FakeHerdrScript()
    {
        return TestScripts.WriteExecutable(Path.Combine(_root, "herdr"), $$"""
            #!/usr/bin/env bash
            { printf '%s|' "$@"; echo; } >> {{ShellQuote.Quote(Path.Combine(_root, "args"))}}
            case "$1" in
              fail) echo 'no pane w9:p9' >&2; echo 'second line' >&2; exit 4 ;;
              silent) exit 3 ;;
            esac
            """);
    }

    private string[] RecordedArguments() => File.ReadAllLines(Path.Combine(_root, "args"));

    /// <summary>
    /// Records every argument list; a report waits for <see cref="Gate"/> when one is set, and <see cref="Fail"/> makes it
    /// fail.
    /// </summary>
    internal sealed class FakeHerdr : IHerdrRunner
    {
        private readonly Lock _lock = new();
        private readonly List<string[]> _commands = [];

        public TaskCompletionSource? Gate { get; set; }
        public string? Fail { get; set; }

        public string[][] Commands
        {
            get { lock (_lock) return [.. _commands]; }
        }

        /// <summary>The <c>report-agent</c> commands so far.</summary>
        public string[][] Reports => Commands.Where(c => c[1] == "report-agent").ToArray();

        public async Task<string?> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
        {
            lock (_lock) _commands.Add([.. arguments]);
            if (Gate is { } gate && arguments[1] == "report-agent") await gate.Task.WaitAsync(cancellationToken);
            return Fail;
        }

        /// <summary>The value after <paramref name="flag"/> in <paramref name="command"/>, before any <c>--</c>; null when absent.</summary>
        public static string? Value(string[] command, string flag)
        {
            int end = Array.IndexOf(command, "--") is var dash and >= 0 ? dash : command.Length;
            int at = Array.IndexOf(command, flag, 0, end);
            return at >= 0 ? command[at + 1] : null;
        }
    }

    internal static async Task Until(Func<bool> condition)
    {
        using var deadline = new CancellationTokenSource(Wait);
        while (!condition()) await Task.Delay(10, deadline.Token);
    }

    private static Func<string, string?> Environment(params (string Name, string Value)[] variables) =>
        name => variables.FirstOrDefault(v => v.Name == name).Value;

    private static readonly (string, string)[] Inside =
    [
        ("HERDR_ENV", "1"), ("HERDR_PANE_ID", "w1:p2"),
        ("HERDR_BIN_PATH", OperatingSystem.IsWindows() ? @"C:\fake\herdr.exe" : "/opt/homebrew/bin/herdr"),
        ("HERDR_SOCKET_PATH", "/tmp/herdr.sock")
    ];

    internal static string? InsideHerdr(string name) =>
        name == "HERDR_PANE_ID" ? "w1:p7" : Inside.FirstOrDefault(v => v.Item1 == name).Item2;

    [Fact]
    public void Check_OutsideHerdr_GivesNothing_AndNoNote()
    {
        Assert.Equal(new HerdrCheck(null, null), HerdrReporter.Check(_ => null));
        Assert.Equal(new HerdrCheck(null, null), HerdrReporter.Check(Environment([.. Inside.Where(v => v.Item1 != "HERDR_ENV"), ("HERDR_ENV", "0")])));
    }

    [Fact]
    public void Check_InsideHerdrWithEveryVariable_GivesAReporter()
    {
        var check = HerdrReporter.Check(Environment(Inside), new FakeHerdr());

        Assert.NotNull(check.Reporter);
        Assert.Null(check.Note);
    }

    [Theory]
    [InlineData("HERDR_PANE_ID", "", "CodeNinja runs inside Herdr (HERDR_ENV is 1), but HERDR_PANE_ID is not set, so it reports nothing to Herdr")]
    [InlineData("HERDR_PANE_ID", "  ", "CodeNinja runs inside Herdr (HERDR_ENV is 1), but HERDR_PANE_ID is not set, so it reports nothing to Herdr")]
    [InlineData("HERDR_SOCKET_PATH", "\t", "CodeNinja runs inside Herdr (HERDR_ENV is 1), but HERDR_SOCKET_PATH is not set, so it reports nothing to Herdr")]
    [InlineData("HERDR_BIN_PATH", null, "CodeNinja runs inside Herdr (HERDR_ENV is 1), but HERDR_BIN_PATH is not set, so it reports nothing to Herdr")]
    [InlineData("HERDR_SOCKET_PATH", null, "CodeNinja runs inside Herdr (HERDR_ENV is 1), but HERDR_SOCKET_PATH is not set, so it reports nothing to Herdr")]
    [InlineData("HERDR_BIN_PATH", "herdr", "CodeNinja runs inside Herdr (HERDR_ENV is 1), but HERDR_BIN_PATH is not an absolute path, so it reports nothing to Herdr")]
    public void Check_InsideHerdrWithAVariableMissingOrARelativeExecutable_GivesTheNote(string name, string? value, string note)
    {
        var variables = Inside.Where(v => v.Item1 != name).ToList();
        if (value is not null) variables.Add((name, value));

        Assert.Equal(new HerdrCheck(null, note), HerdrReporter.Check(Environment([.. variables])));
    }

    [Fact]
    public async Task ProcessRunner_PassesArgumentsWithoutAShell_AndReportsTheFirstStderrLineOrTheExitCode()
    {
        var runner = new HerdrProcessRunner(FakeHerdrScript());

        var ok = await runner.RunAsync(["pane", "report-agent", "w1:p2", "--message", "Implement in edit mode?", "$HOME; echo x"], CancellationToken.None);
        var fail = await runner.RunAsync(["fail"], CancellationToken.None);
        var silent = await runner.RunAsync(["silent"], CancellationToken.None);
        var missing = await new HerdrProcessRunner(Path.Combine(_root, "no-herdr")).RunAsync(["pane"], CancellationToken.None);

        Assert.Null(ok);
        Assert.Equal("pane|report-agent|w1:p2|--message|Implement in edit mode?|$HOME; echo x|", RecordedArguments()[0]);
        Assert.Equal("no pane w9:p9", fail);
        Assert.Equal("exited with code 3", silent);
        Assert.StartsWith("cannot start herdr: ", missing);
    }

    [Fact]
    public async Task Check_WithoutARunner_ReportsThroughTheExecutableHerdrBinPathNames()
    {
        string executable = FakeHerdrScript();
        var check = HerdrReporter.Check(Environment([.. Inside.Where(v => v.Item1 != "HERDR_BIN_PATH"), ("HERDR_BIN_PATH", executable)]));
        var reporter = Assert.IsType<HerdrReporter>(check.Reporter);
        using var lifetime = new CancellationTokenSource();

        reporter.Report(new HerdrReport(HerdrState.Idle, null, null), lifetime.Token);
        await Until(() => File.Exists(Path.Combine(_root, "args")));
        await reporter.ReleaseAsync(lifetime.Token);

        var lines = RecordedArguments();
        Assert.Equal(2, lines.Length);
        Assert.StartsWith("pane|report-agent|w1:p2|--source|codeninja|--agent|codeninja|--state|idle|--seq|", lines[0]);
        Assert.StartsWith("pane|release-agent|w1:p2|--source|codeninja|--agent|codeninja|--seq|", lines[1]);
    }

    [Fact]
    public void ReportArguments_NameThePaneSourceAgentStateAndSeq_TheOffersQuestion_AndTheSessionToResume()
    {
        Assert.Equal(
            ["pane", "report-agent", "w1:p2", "--source", "codeninja", "--agent", "codeninja", "--state", "working", "--seq", "7"],
            HerdrReporter.ReportArguments("w1:p2", new HerdrReport(HerdrState.Working, null, null), "7"));
        Assert.Equal(
            ["pane", "report-agent", "w1:p2", "--source", "codeninja", "--agent", "codeninja", "--state", "blocked", "--seq", "8",
                "--message", "Implement in edit mode?", "--agent-session-id", "s1", "--", "codeninja", "-w", "feature", "--resume", "s1"],
            HerdrReporter.ReportArguments("w1:p2",
                new HerdrReport(HerdrState.Blocked, "Implement in edit mode?", new HerdrSession("s1", ["codeninja", "-w", "feature", "--resume", "s1"])), "8"));
        Assert.Equal("idle", HerdrReporter.ReportArguments("p", new HerdrReport(HerdrState.Idle, null, null), "1")[8]);
    }

    [Fact]
    public async Task OnceAReportIsInFlight_OnlyTheLatestOfTheStatesReportedMeanwhileRuns()
    {
        var herdr = new FakeHerdr { Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var reporter = new HerdrReporter(herdr, "w1:p2");
        using var lifetime = new CancellationTokenSource();

        reporter.Report(new HerdrReport(HerdrState.Working, null, null), lifetime.Token);
        await Until(() => herdr.Reports.Length == 1);
        reporter.Report(new HerdrReport(HerdrState.Idle, null, null), lifetime.Token);
        reporter.Report(new HerdrReport(HerdrState.Blocked, "Start a fresh session from it?", null), lifetime.Token);
        herdr.Gate.SetResult();
        await Until(() => herdr.Reports.Length == 2);
        await reporter.ReleaseAsync(lifetime.Token);

        Assert.Equal(["working", "blocked"], herdr.Reports.Select(r => FakeHerdr.Value(r, "--state")));
        Assert.Equal("Start a fresh session from it?", FakeHerdr.Value(herdr.Reports[1], "--message"));
        Assert.Null(FakeHerdr.Value(herdr.Reports[0], "--message"));
    }

    [Fact]
    public async Task Seq_RisesWithEveryCommand_EvenWhenTheClockStandsStillOrGoesBack()
    {
        var herdr = new FakeHerdr();
        long now = 1_000;
        var reporter = new HerdrReporter(herdr, "w1:p2", () => now);
        using var lifetime = new CancellationTokenSource();

        reporter.Report(new HerdrReport(HerdrState.Working, null, null), lifetime.Token);
        await Until(() => herdr.Reports.Length == 1);
        now = 500;
        reporter.Report(new HerdrReport(HerdrState.Idle, null, null), lifetime.Token);
        await Until(() => herdr.Reports.Length == 2);
        now = 5_000;
        reporter.Report(new HerdrReport(HerdrState.Working, null, null), lifetime.Token);
        await Until(() => herdr.Reports.Length == 3);
        now = 0;
        await reporter.ReleaseAsync(lifetime.Token);

        Assert.Equal(["1000", "1001", "5000", "5001"], herdr.Commands.Select(c => FakeHerdr.Value(c, "--seq")));
    }

    [Fact]
    public async Task Release_DropsTheQueuedState_WaitsForTheOneInFlight_ThenReleasesThePane_AndNothingIsReportedAfterwards()
    {
        var herdr = new FakeHerdr { Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var reporter = new HerdrReporter(herdr, "w1:p2");
        using var lifetime = new CancellationTokenSource();
        reporter.Report(new HerdrReport(HerdrState.Working, null, null), lifetime.Token);
        await Until(() => herdr.Reports.Length == 1);
        reporter.Report(new HerdrReport(HerdrState.Idle, null, null), lifetime.Token);

        var releasing = reporter.ReleaseAsync(lifetime.Token);
        Assert.False(releasing.IsCompleted);
        herdr.Gate.SetResult();
        await releasing.WaitAsync(Wait);
        reporter.Report(new HerdrReport(HerdrState.Working, null, null), lifetime.Token);
        await reporter.ReleaseAsync(lifetime.Token);

        var commands = herdr.Commands;
        Assert.Equal(2, commands.Length);
        Assert.Equal("working", FakeHerdr.Value(commands[0], "--state"));
        Assert.Equal(["pane", "release-agent", "w1:p2", "--source", "codeninja", "--agent", "codeninja", "--seq"], commands[1][..^1]);
        Assert.True(long.Parse(commands[1][^1]) > long.Parse(FakeHerdr.Value(commands[0], "--seq")!));
    }

    [Fact]
    public async Task AFailedReport_RaisesFailed_WithTheSubcommandAndWhy_AndAFailedReleaseRaisesNothing()
    {
        var herdr = new FakeHerdr { Fail = "socket not found" };
        var reporter = new HerdrReporter(herdr, "w1:p2");
        var failures = new List<(string, string)>();
        reporter.Failed += (command, error) => { lock (failures) failures.Add((command, error)); };
        using var lifetime = new CancellationTokenSource();

        reporter.Report(new HerdrReport(HerdrState.Working, null, null), lifetime.Token);
        await Until(() => { lock (failures) return failures.Count == 1; });
        await reporter.ReleaseAsync(lifetime.Token);

        Assert.Equal([("report-agent", "socket not found")], failures);
        Assert.Equal("release-agent", herdr.Commands[^1][1]);
    }

    [Fact]
    public async Task ACanceledLifetime_EndsTheReportInFlight_AndTheReleaseStillRuns()
    {
        var herdr = new FakeHerdr { Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var reporter = new HerdrReporter(herdr, "w1:p2");
        using var lifetime = new CancellationTokenSource();
        reporter.Report(new HerdrReport(HerdrState.Working, null, null), lifetime.Token);
        await Until(() => herdr.Reports.Length == 1);

        await lifetime.CancelAsync();
        using var releasing = new CancellationTokenSource();
        await reporter.ReleaseAsync(releasing.Token).WaitAsync(Wait);

        Assert.Equal(["report-agent", "release-agent"], herdr.Commands.Select(c => c[1]));
    }
}
