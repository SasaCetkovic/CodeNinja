using System.Runtime.CompilerServices;

namespace CodeNinja.Tests;

internal static class HermeticJev
{
    /// <summary>
    /// Keeps the suite offline for Jev. Jev is off unless a test opts in with <c>jev.enabled: true</c>, so a Repl that is
    /// not opted in sends nothing even when <c>TYPESAFE_API_KEY</c> is set. <c>jev.apiKey</c> defaults to
    /// <c>${TYPESAFE_API_KEY}</c>, so removing the variable from this process is defense in depth for tests that do opt in
    /// through <c>DecisionRunnerFactory.Create</c>: no test can make a live TypeSafe call. Tests that need Jev answers inject a fake
    /// <c>IDecisionEngine</c>.
    /// </summary>
    [ModuleInitializer]
    internal static void RemoveTypeSafeKey() => Environment.SetEnvironmentVariable("TYPESAFE_API_KEY", null);
}
