using Microsoft.Extensions.Logging;

namespace CodeNinja.Tests.Architecture.Fixtures;

// Fixtures for LoggerInjectionTests' holder and delegate checks: a registered holder whose closure and method group
// carry its logger, an unregistered holder, and a holder whose logger is not from its constructor.

internal sealed class RegisteredHolder(ILogger<RegisteredHolder> logger)
{
    private readonly ILogger<RegisteredHolder> _logger = logger;

    public Func<Action> Closure()
    {
        var local = _logger;

        return () => () => local.Ran();
    }

    public Action MethodGroup() => _logger.Ran;
}

internal sealed class UnregisteredHolder(ILogger<UnregisteredHolder> logger)
{
    private readonly ILogger<UnregisteredHolder> _logger = logger;

    public void Run() => _logger.Ran();
}

internal sealed class NotFromItsConstructor
{
    private readonly ILogger _logger = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

    public void Run() => _logger.Ran();
}
