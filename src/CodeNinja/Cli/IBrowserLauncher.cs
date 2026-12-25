namespace CodeNinja.Cli;

public interface IBrowserLauncher
{
    Task<string?> LaunchAsync(string url, CancellationToken cancellationToken);
}
