using System.Security.Cryptography;

namespace CodeNinja.Tools;

// A binding belongs to one invoker/run, never to the shared ToolFunction instance.
internal interface IMutationObserver
{
    string? TryBegin(string path, string operation, string? callId, out NativeFileCall? call);
}

internal sealed class NativeFileCall
{
    internal Action<NativeFileCall>? FinishMutation { get; init; }
    internal Action<bool>? CommitRead { get; init; }
    internal string? Warning { get; init; }

    internal bool CompleteRead { get; set; }
    internal bool Missing { get; set; }
    internal bool Attempted { get; set; }
    internal bool Deleted { get; set; }
    internal string? Digest { get; private set; }

    // Called by the built-in only after the actual write returns. The bytes include any BOM.
    internal void Written(ReadOnlySpan<byte> bytes) => Digest = Convert.ToHexString(SHA256.HashData(bytes));
}
