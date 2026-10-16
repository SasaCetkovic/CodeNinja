using CodeNinja.Providers.ChatGpt;

namespace CodeNinja.Cli;

/// <summary>
///     Everything <c>codeninja login</c> and <c>logout</c> reach outside the process, so tests can replace its registration
///     (<see cref="CodeNinjaServices.AddCodeNinja" />): the HTTP handler and issuer, the callback ports, the browser launcher and
///     availability check, the clock, the device-code poll delay and the timeouts. The defaults are the real ones.
/// </summary>
public sealed record ChatGptLoginEnvironment
{
    /// <summary>The transport for every OAuth request; null uses a new <see cref="SocketsHttpHandler" />.</summary>
    public HttpMessageHandler? HttpHandler { get; init; }

    public Uri Issuer { get; init; } = new(ChatGptOAuth.DefaultIssuer);

    public IReadOnlyList<int> CallbackPorts { get; init; } = ChatGptOAuth.CallbackPorts;

    public IBrowserLauncher BrowserLauncher { get; init; } = new SystemBrowserLauncher();

    public Func<bool> IsBrowserAvailable { get; init; } = () =>
        BrowserAvailable(Environment.GetEnvironmentVariable, OperatingSystem.IsMacOS(), OperatingSystem.IsLinux());

    public TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>Waits between device-code polls; null waits on <see cref="Time" />.</summary>
    public Func<TimeSpan, CancellationToken, Task>? PollDelay { get; init; }

    /// <summary>How long the browser sign-in waits for its callback.</summary>
    public TimeSpan BrowserTimeout { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>How long the device flow polls before it gives up.</summary>
    public TimeSpan DeviceTimeout { get; init; } = ChatGptOAuth.DeviceCodeTimeout;

    /// <summary>The timeout of each OAuth request.</summary>
    public TimeSpan HttpTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>How long <c>logout</c> waits for a refresh in progress to release the lock.</summary>
    public TimeSpan LogoutLockTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    ///     Whether a browser can be opened: on macOS unless <c>SSH_CONNECTION</c> or <c>SSH_TTY</c> is set, on Linux when
    ///     <c>DISPLAY</c> or <c>WAYLAND_DISPLAY</c> is non-blank, and never elsewhere.
    /// </summary>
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
