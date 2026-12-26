using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tools;

/// <summary>FICC runs calls concurrently, but writes and shell commands can depend on earlier calls in the batch.</summary>
public sealed class WriteSequencer
{
    private readonly ConditionalWeakTable<FunctionCallContent, TaskCompletionSource> _done = new();
    private readonly SemaphoreSlim _fallback = new(1, 1);

    public WriteSequencer(TimeSpan? defaultTimeout = null)
    {
        if (IsInvalidTimeout(defaultTimeout))
        {
            throw new ArgumentOutOfRangeException(nameof(defaultTimeout), defaultTimeout.Value, "Timeout must not be negative.");
        }

        DefaultTimeout = defaultTimeout ?? TimeSpan.FromSeconds(120);
    }

    public TimeSpan DefaultTimeout { get; }

    /// <summary>Dispose the result in a <c>finally</c> so failed or canceled calls don't block later calls.</summary>
    public async Task<IDisposable> EnterAsync(FunctionInvocationContext context, CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (IsInvalidTimeout(timeout))
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), timeout.Value, "Timeout must not be negative.");
        }

        if (Access(context.Function, context.CallContent) == ToolAccess.Read)
        {
            return NoOp.Instance;
        }

        var waitTimeout = timeout ?? DefaultTimeout;
        var batch = CurrentBatch(context.Messages);
        var current = context.CallContent;
        var k = IndexOf(batch, current, context.FunctionCallIndex);
        if (k < 0)
        {
            // The call is not in the trailing assistant message: one at a time, order not guaranteed.
            return await EnterFallbackAsync(waitTimeout, cancellationToken);
        }

        // Claim this call's slot before waiting, so a later call finds it even if it asks first.
        var mine = Done(batch[k]);
        var release = new Releaser(() => mine.TrySetResult());
        try
        {
            var tools = context.Options?.Tools;
            for (var j = 0; j < k; j++)
            {
                if (IsSequenced(batch[j], tools))
                {
                    await WaitForAsync(batch[j], j, waitTimeout, cancellationToken);
                }
            }
        }
        catch
        {
            release.Dispose();

            throw;
        }

        return release;
    }

    private static bool IsInvalidTimeout([NotNullWhen(true)] TimeSpan? timeout)
    {
        return timeout.HasValue && timeout.Value < TimeSpan.Zero && timeout.Value != Timeout.InfiniteTimeSpan;
    }

    private async Task<IDisposable> EnterFallbackAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (!await _fallback.WaitAsync(timeout, cancellationToken))
        {
            throw new TimeoutException(
                $"Timed out waiting after {timeout.TotalSeconds.ToString(CultureInfo.InvariantCulture)}s for fallback lock.");
        }

        return new Releaser(() => _fallback.Release());
    }

    private async Task WaitForAsync(FunctionCallContent call, int index, TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            await Done(call).Task.WaitAsync(timeout, cancellationToken);
        }
        catch (TimeoutException ex)
        {
            var callDetail = !string.IsNullOrEmpty(call.CallId)
                ? $"call '{call.Name}' ({call.CallId}) at index {index}"
                : $"call '{call.Name}' at index {index}";

            throw new TimeoutException(
                $"Timed out waiting after {timeout.TotalSeconds.ToString(CultureInfo.InvariantCulture)}s for preceding {callDetail} to complete.",
                ex);
        }
    }

    private TaskCompletionSource Done(FunctionCallContent call)
    {
        return _done.GetValue(call, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
    }

    // Every caller must agree which slots to await, including reads mixed with writes
    // behind McpCall. A malformed envelope still claims and releases a slot.
    private static ToolAccess Access(AIFunction function, FunctionCallContent? call)
    {
        if (function is ToolFunction { Name: McpTools.CallName, Catalog: { } catalog } &&
            catalog.Resolve(call?.Arguments) is { } target)
        {
            return ToolFunction.GetAccess(target);
        }

        return ToolFunction.GetAccess(function);
    }

    // Unresolved names (e.g. InvalidToolCall from AdditionalTools) never claim a slot, so waiting would time out.
    private static bool IsSequenced(FunctionCallContent call, IList<AITool>? tools)
    {
        if (tools == null)
        {
            return false;
        }

        foreach (var tool in tools)
        {
            if (tool is AIFunction function && string.Equals(function.Name, call.Name, StringComparison.Ordinal))
            {
                return Access(function, call) != ToolAccess.Read;
            }
        }

        return false;
    }

    // Batch order must match FICC's function call indices, which exclude informational calls.
    internal static List<FunctionCallContent> CurrentBatch(IList<ChatMessage>? messages)
    {
        var batch = new List<FunctionCallContent>();

        if (messages == null)
        {
            return batch;
        }

        var start = messages.Count;
        while (start > 0 && messages[start - 1].Role == ChatRole.Assistant)
        {
            start--;
        }

        for (var i = start; i < messages.Count; i++)
        {
            foreach (var content in messages[i].Contents)
            {
                if (content is FunctionCallContent call && !call.InformationalOnly)
                {
                    batch.Add(call);
                }
            }
        }

        return batch;
    }

    internal static int IndexOf(List<FunctionCallContent> batch, FunctionCallContent? current, int functionCallIndex)
    {
        if (current == null)
        {
            return -1;
        }

        if (functionCallIndex >= 0 && functionCallIndex < batch.Count && SameCall(batch[functionCallIndex], current))
        {
            return functionCallIndex;
        }

        for (var i = 0; i < batch.Count; i++)
        {
            if (SameCall(batch[i], current))
            {
                return i;
            }
        }

        return -1;
    }

    private static bool SameCall(FunctionCallContent a, FunctionCallContent b)
    {
        return ReferenceEquals(a, b) || (a.CallId != null && string.Equals(a.CallId, b.CallId, StringComparison.Ordinal));
    }

    private sealed class NoOp : IDisposable
    {
        public static readonly NoOp Instance = new();

        public void Dispose()
        {
        }
    }

    private sealed class Releaser(Action release) : IDisposable
    {
        private Action? _release = release;

        public void Dispose()
        {
            Interlocked.Exchange(ref _release, null)?.Invoke();
        }
    }
}
