using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace CodeNinja.Cli;

internal sealed partial class VerifyDotnet
{
    // Ask the CLI in the same directory as the build: SDK selection can depend on global.json,
    // including roll-forward. Neither a version pin nor a particular solution shape is required.
    public async Task<string?> IdentityAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Dotnet is null) return null;
        try
        {
            var host = ProjectTrust.Canonical(Dotnet);
            if (TurnNode.Inspect(host) is not { Regular: true, Size: > 0 } node) return null;
            var probe = new ProcessStartInfo(Dotnet) { WorkingDirectory = root, CreateNoWindow = true };
            probe.ArgumentList.Add("--version");
            var version = await Run(probe, new ProcessRunOptions(TimeSpan.FromSeconds(10), MaxCapturedChars: 4096), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var sdk = version.StandardOutput.Trim();
            if (version.ExitCode != 0 || version.TimedOut || version.StdoutCapped || version.CleanupIncomplete ||
                sdk.Length == 0 || sdk.Any(char.IsWhiteSpace)) return null;

            using var stream = new FileStream(VerifyInputHandles.Open(Path.GetDirectoryName(host)!, Path.GetFileName(host), node), FileAccess.Read);
            var digest = await SHA256.HashDataAsync(stream, cancellationToken);
            if (TurnNode.Inspect(host) != node || ProjectTrust.Canonical(Dotnet) != host) return null;

            using var bytes = new MemoryStream();
            using var key = new BinaryWriter(bytes, Encoding.UTF8);
            key.Write("codeninja-verify-dotnet-v2");
            key.Write(RuntimeInformation.RuntimeIdentifier);
            key.Write(host);
            key.Write(digest);
            key.Write(sdk);
            foreach (var argument in Command(Dotnet, null, null).ArgumentList) key.Write(argument);
            return Convert.ToHexStringLower(SHA256.HashData(bytes.GetBuffer().AsSpan(0, (int)bytes.Length)));
        }
        catch (Exception ex) when (AtomicFile.IsFileSystemFailure(ex) || ex is ArgumentException or Win32Exception or InvalidOperationException)
        {
            // An unavailable fingerprint is a cache miss, not a reason to block a normal build.
            return null;
        }
    }
}
