using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace CodeNinja.Cli;

internal sealed partial class VerifyCommands
{
    private sealed record Observation(string? Key);
    private Observation? _lastIdentity;

    public async Task<string?> IdentityAsync(CancellationToken cancellationToken)
    {
        // Observe again for warm candidates and integrity checks; never return a stale key.
        var key = await ObserveBuildAsync(cancellationToken);
        _lastIdentity = new(key);
        return key;
    }

    private async Task<string?> ObserveBuildAsync(CancellationToken cancellationToken, CommandEnvironment? environment = null, Invocation? command = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!recipe.Reuse) return null;
        try
        {
            environment ??= CaptureEnvironment();
            command ??= ResolveCommand(recipe.Build, environment);
            var digest = await ExecutableDigestAsync(command, cancellationToken);
            using var bytes = new MemoryStream();
            using var identity = new BinaryWriter(bytes, new UTF8Encoding(false, true));
            identity.Write("codeninja-verify-build-command-v4");
            identity.Write(RuntimeInformation.OSDescription);
            identity.Write(RuntimeInformation.RuntimeIdentifier);
            identity.Write((int)RuntimeInformation.OSArchitecture);
            identity.Write((int)RuntimeInformation.ProcessArchitecture);
            identity.Write(command.InMirror);
            identity.Write(command.InMirror ? Path.GetRelativePath(root, command.LaunchPath) : command.LaunchPath);
            identity.Write(command.InMirror ? Path.GetRelativePath(root, command.PhysicalPath) : command.PhysicalPath);
            identity.Write(command.Argv.Length);
            foreach (var arg in command.Argv) identity.Write(arg);
            identity.Write(environment.Variables.Count);
            foreach (var (name, value) in environment.Variables)
            {
                identity.Write(name);
                identity.Write(value);
            }
            // Scratch paths vary per invocation. The missing HOME/profile entries represent
            // scratch-backed values; only the stable part of the effective environment is hashed.
            identity.Write(command.Node.Mode);
            identity.Write(digest);
            if (Development && LiveRoot is { } live) await WriteInstallEvidenceAsync(identity, live, environment, cancellationToken);
            return Convert.ToHexStringLower(SHA256.HashData(bytes.GetBuffer().AsSpan(0, (int)bytes.Length)));
        }
        catch (Exception ex) when (InspectionFailure(ex) || ex is CryptographicException)
        {
            return null;
        }
    }

    // Track installation changes, not every package file or arbitrary host state. Missing metadata
    // is normal; a dist-info directory still identifies its distribution even without a RECORD.
    private static async Task WriteInstallEvidenceAsync(BinaryWriter identity, string live, CommandEnvironment environment, CancellationToken token)
    {
        var modules = Path.Combine(live, "node_modules");
        if (environment.Variables.TryGetValue("NODE_PATH", out var nodePath) && nodePath.Split(Path.PathSeparator).Contains(modules, ProjectPaths.Comparer))
        {
            await ObserveAsync(Path.Combine(modules, ".package-lock.json"));
            await ObserveAsync(Path.Combine(modules, ".modules.yaml"));
        }
        var path = environment.Variables["PATH"].Split(Path.PathSeparator);
        foreach (var tool in environment.Tools.Where(tool => tool.Python && path.Contains(tool.Bin, ProjectPaths.Comparer)))
        {
            await ObserveAsync(Path.Combine(tool.Root, "pyvenv.cfg"));
            var lib = Path.Combine(tool.Root, OperatingSystem.IsWindows() ? "Lib" : "lib");
            if (TurnNode.Inspect(lib) is not { Directory: true }) continue;
            IEnumerable<string> versions = OperatingSystem.IsWindows() ? [lib] : Directories(lib, "python*");
            foreach (var version in versions)
                foreach (var dist in Directories(Path.Combine(version, "site-packages"), "*.dist-info"))
                    await ObserveAsync(Path.Combine(dist, "RECORD"));
        }

        List<string> Directories(string parent, string pattern)
        {
            if (TurnNode.Inspect(parent) is not { Directory: true }) return [];
            var matches = new List<string>();
            foreach (var directory in Directory.EnumerateDirectories(parent, pattern))
            {
                token.ThrowIfCancellationRequested();
                if (TurnNode.Inspect(directory) is { Directory: true }) matches.Add(directory);
            }
            matches.Sort(StringComparer.Ordinal);
            return matches;
        }

        async Task ObserveAsync(string file)
        {
            token.ThrowIfCancellationRequested();
            var relative = ProjectPaths.TryRelative(live, file) ?? throw new IOException("expected local installation metadata");
            identity.Write(relative);
            var node = TurnNode.Inspect(file);
            identity.Write(node is { Regular: true });
            if (node is not { Regular: true } expected)
            {
                // Some installers hard-link their records. Note replacements without opening links.
                identity.Write(node?.Stamp ?? "");
                return;
            }
            using var handle = VerifyInputHandles.Open(live, relative, expected);
            using var stream = new FileStream(handle, FileAccess.Read, bufferSize: 1);
            identity.Write(await SHA256.HashDataAsync(stream, token));
            if (TurnNode.Inspect(file) != expected) throw new IOException("installation metadata changed during observation");
        }
    }

    private async Task<bool> TestUnchangedAsync(Invocation command, CommandEnvironment environment, byte[] digest, CancellationToken cancellationToken)
    {
        var current = CaptureEnvironment();
        var resolved = ResolveCommand(command.Argv, current);
        if (!environment.Variables.SequenceEqual(current.Variables)) return false;
        if (!PathEquals(command.LaunchPath, resolved.LaunchPath) || !PathEquals(command.PhysicalPath, resolved.PhysicalPath) || command.Node != resolved.Node)
            return false;
        var observed = await ExecutableDigestAsync(resolved, cancellationToken);
        return digest.AsSpan().SequenceEqual(observed);
    }

    private async Task<byte[]> ExecutableDigestAsync(Invocation command, CancellationToken cancellationToken)
    {
        using var stream = OpenFile(command.PhysicalPath, command.Node, allowHardLinks: !command.InMirror);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        for (var remaining = command.Node.Size; remaining > 0;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var length = (int)Math.Min(remaining, buffer.Length);
            await stream.ReadExactlyAsync(buffer.AsMemory(0, length), cancellationToken);
            hash.AppendData(buffer.AsSpan(0, length));
            remaining -= length;
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (stream.ReadByte() != -1 || !LaunchUnchanged(command)) throw new IOException("executable changed during observation");
        return hash.GetHashAndReset();
    }

    private static FileStream OpenFile(string path, TurnNode node, bool allowHardLinks = false)
    {
        var handle = VerifyInputHandles.Open(Path.GetDirectoryName(path)!, Path.GetFileName(path), node, allowHardLinks);
        try { return new FileStream(handle, FileAccess.Read, bufferSize: 1); }
        catch { handle.Dispose(); throw; }
    }
}
