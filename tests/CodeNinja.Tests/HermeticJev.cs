using System.Runtime.CompilerServices;

namespace CodeNinja.Tests;

internal static class HermeticJev
{
    /// <summary>
    /// Keeps the suite offline for Jev. <c>jev.apiKey</c> defaults to <c>${TYPESAFE_API_KEY}</c>, and every Repl now asks
    /// <c>skill.hint</c> once per prompt whenever its catalog has skills, which a test without <c>userHomeOverride</c>
    /// finds in the real <c>~/.claude/skills</c>, and <c>hook.askBrake</c> whenever a PreToolUse hook answers <c>ask</c>
    /// and <c>hooks.askDefault</c> resolves it to allow. With the variable removed from this process, no test can make a
    /// live TypeSafe call; tests that need Jev inject a fake <c>IJevClient</c>.
    /// </summary>
    [ModuleInitializer]
    internal static void RemoveTypeSafeKey() => Environment.SetEnvironmentVariable("TYPESAFE_API_KEY", null);
}
