using System.Runtime.CompilerServices;
using CodeNinja.Agents;

namespace CodeNinja.Tests;

internal static class HermeticExternalRunners
{
    /// <summary>
    /// Keeps the suite from discovering or starting a real <c>claude</c> or <c>agy</c> on the developer's PATH: no built-in
    /// runner type is offered and a runner type reports its binary missing. Tests that need a runner pass a resolver for a
    /// fake script.
    /// </summary>
    [ModuleInitializer]
    internal static void HideRealRunners() => ExternalRunner.DefaultResolver = _ => null;
}
