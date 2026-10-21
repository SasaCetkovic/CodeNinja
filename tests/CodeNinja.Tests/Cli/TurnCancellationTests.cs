using System.Reflection;
using CodeNinja.Cli;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// The Ctrl+C rule both terminals share, with the session chat's wake runs: a first press cancels the registered turn and
/// the wake runs; with no turn registered, a press that cancels a wake run is a first press, and one that cancels nothing
/// runs the second-press action.
/// </summary>
public sealed class TurnCancellationTests
{
    // ConsoleCancelEventArgs has no public constructor.
    private static ConsoleCancelEventArgs Press() =>
        (ConsoleCancelEventArgs)Activator.CreateInstance(typeof(ConsoleCancelEventArgs), BindingFlags.Instance | BindingFlags.NonPublic,
            null, [ConsoleSpecialKey.ControlC], null)!;

    [Fact]
    public void NoTurnRegistered_APressThatCancelsWakeRuns_IsAFirstPress_AndOneThatCancelsNothing_RunsTheSecondPressAction()
    {
        int secondPresses = 0;
        bool wakeRunsLeft = true;
        var cancellation = new TurnCancellation(() => secondPresses++)
        {
            WakeCancellation = () =>
            {
                bool any = wakeRunsLeft;
                wakeRunsLeft = false;
                return any;
            }
        };

        var first = Press();
        cancellation.Handle(first);
        Assert.True(first.Cancel);
        Assert.Equal(0, secondPresses);

        var second = Press();
        cancellation.Handle(second);
        Assert.False(second.Cancel);
        Assert.Equal(1, secondPresses);
    }

    [Fact]
    public void ARegisteredTurn_IsCanceledWithTheWakeRuns_OnTheFirstPress()
    {
        int secondPresses = 0;
        int wakeCancels = 0;
        var cancellation = new TurnCancellation(() => secondPresses++) { WakeCancellation = () => ++wakeCancels > 0 };
        using var turn = new CancellationTokenSource();
        using (cancellation.Register(turn))
        {
            var first = Press();
            cancellation.Handle(first);

            Assert.True(first.Cancel);
            Assert.True(turn.IsCancellationRequested);
            Assert.Equal(1, wakeCancels);
            Assert.Equal(0, secondPresses);
        }
    }

    [Fact]
    public void WithoutWakeCancellation_APressWithNoTurn_RunsTheSecondPressAction()
    {
        int secondPresses = 0;
        var cancellation = new TurnCancellation(() => secondPresses++);

        cancellation.Handle(null);

        Assert.Equal(1, secondPresses);
    }
}
