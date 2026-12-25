namespace CodeNinja.Exceptions;

// Routing restrictions also apply to the parent profile. A denial must not trigger another fallback.
public sealed class ProfileNotPermittedException : Exception
{
    public ProfileNotPermittedException(string message) : base(message)
    {
    }
}
