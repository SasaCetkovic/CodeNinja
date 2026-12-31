using System.Collections.Concurrent;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tools;

public sealed partial class ToolInvoker
{
    private readonly ConcurrentDictionary<string, Action> _pendingReads = new(StringComparer.Ordinal);

    // Resolve once at entry: a queued call cannot switch owners if the session changes underneath it.
    internal Func<IMutationObserver?>? Mutations { get; set; }

    private static string? BeginFileCall(PipelineCall call, IMutationObserver? observer)
    {
        if (observer == null || !ToolArgs.TryGetAbsoluteFilePath(call.Arguments, out var path, out _)) return null;
        var error = observer.TryBegin(Path.GetFullPath(path), call.Function.Name, call.Context.CallContent?.CallId, out var file);
        call.File = file;
        return error;
    }

    // Native handlers can block before yielding (notably File.Delete). WaitAsync must race the
    // real task from dispatch, and that same task must own the reservation until it finishes.
    private static Task<object?> InvokeNativeAsync(ToolFunction.NativeHandler handler, AIFunctionArguments arguments, NativeFileCall? file, CancellationToken token) =>
        Task.Run<object?>(async () => await handler(arguments, file, token), token);

    private static void FinishMutation(PipelineCall call)
    {
        if (call.File is not { FinishMutation: { } finish } file) return;
        if (call.Invocation is not { IsCompleted: false } pending)
        {
            finish(file);
            return;
        }

        // WaitAsync abandoned the caller, not the underlying write. Don't capture the pipeline,
        // observers or checkpoint in a late continuation, and never retry with the old arguments.
        _ = FinishLaterAsync(pending, file, finish);
    }

    private static async Task FinishLaterAsync(Task invocation, NativeFileCall file, Action<NativeFileCall> finish)
    {
        await invocation.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        finish(file);
    }

    private void StageRead(PipelineCall call, ToolOutput output)
    {
        if (call.File is not { CommitRead: { } publish } file || call.Truncated || call.CancellationToken.IsCancellationRequested ||
            !(file.Missing || output.Succeeded && file.CompleteRead)) return;

        // A direct invocation has no surrounding model round. FICC results, by contrast, become
        // observations only at TurnLoop's transcript commit, never for a sibling Write in the batch.
        var missing = file.Missing;
        if (call.Context.Messages is not { Count: > 0 })
        {
            publish(missing);
        }
        else if (call.Context.CallContent?.CallId is { } id)
        {
            _pendingReads.TryAdd(id, () => publish(missing));
        }
    }
}
