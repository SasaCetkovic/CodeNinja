namespace CodeNinja.Cli;

internal sealed record VerifyExecution(bool Passed, string Output, bool UnsafeOutputs = false, bool Canceled = false)
{
    internal bool BuildFailed { get; init; }
}

/// <summary>One fixed recipe bound to a workspace. A null identity forbids completed-build reuse.</summary>
internal interface IVerifyRunner
{
    Task<VerifyExecution> BuildAsync(CancellationToken cancellationToken);
    Task<VerifyExecution> TestAsync(string? filter, CancellationToken cancellationToken);
    Task<string?> IdentityAsync(CancellationToken cancellationToken);
}
