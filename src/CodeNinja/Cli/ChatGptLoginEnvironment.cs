using CodeNinja.Providers.ChatGpt;

namespace CodeNinja.Cli;

/// <summary>Tests can replace one registration to isolate login and logout from the network, browser and clock.</summary>
public sealed record ChatGptLoginEnvironment
{
    public HttpMessageHandler? HttpHandler { get; init; }

    public Uri Issuer { get; init; } = new(ChatGptOAuth.DefaultIssuer);

    public IReadOnlyList<int> CallbackPorts { get; init; } = ChatGptOAuth.CallbackPorts;

    public IBrowserLauncher BrowserLauncher { get; init; } = new SystemBrowserLauncher();

    public Func<bool> IsBrowserAvailable { get; init; } = () =>
        BrowserAvailable(Environment.GetEnvironmentVariable, OperatingSystem.IsMacOS(), OperatingSystem.IsLinux());

    public TimeProvider Time { get; init; } = TimeProvider.System;

    public Func<TimeSpan, CancellationToken, Task>? PollDelay { get; init; }

    public TimeSpan BrowserTimeout { get; init; } = TimeSpan.FromMinutes(10);

    public TimeSpan DeviceTimeout { get; init; } = ChatGptOAuth.DeviceCodeTimeout;

    public TimeSpan HttpTimeout { get; init; } = TimeSpan.FromSeconds(60);

    // A token refresh may still hold the lock when logout starts.
    public TimeSpan LogoutLockTimeout { get; init; } = TimeSpan.FromSeconds(10);

    private static bool BrowserAvailable(Func<string, string?> getVariable, bool isMacOs, bool isLinux)
    {
        ArgumentNullException.ThrowIfNull(getVariable);

        if (isMacOs)
        {
            return string.IsNullOrEmpty(getVariable("SSH_CONNECTION")) && string.IsNullOrEmpty(getVariable("SSH_TTY"));
        }

        return isLinux && (!string.IsNullOrWhiteSpace(getVariable("DISPLAY")) || !string.IsNullOrWhiteSpace(getVariable("WAYLAND_DISPLAY")));
    }
}
