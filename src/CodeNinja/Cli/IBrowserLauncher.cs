namespace CodeNinja.Cli;

/// <summary>Opens a URL in the user's browser.</summary>
public interface IBrowserLauncher
{
    /// <summary>Opens <paramref name="url" />; returns null once the launcher succeeded, or a one-line reason.</summary>
    Task<string?> LaunchAsync(string url, CancellationToken cancellationToken);
}
