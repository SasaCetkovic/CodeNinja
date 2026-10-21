namespace CodeNinja.Exceptions;

/// <summary>
///     A sub-agent's profile that the hard routing restrictions forbid (<c>agents.routing.deniedProviders</c>), whether the
///     call, its type or the parent fallback chose it. The message is the call's <c>error:</c> result without the prefix; no
///     other profile is chosen in its place.
/// </summary>
public sealed class ProfileNotPermittedException : Exception
{
    public ProfileNotPermittedException(string message) : base(message)
    {
    }
}
