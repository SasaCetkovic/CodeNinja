using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tools;

/// <summary>
/// Orders <c>write</c>/<c>exec</c> calls within one assistant message (AD-6). FICC runs calls concurrently;
/// each non-<c>read</c> call waits for every lower-index non-<c>read</c> call of the same message to finish
/// (success, failure, cancellation or error), so they run one at a time in call order. <c>read</c> calls skip it.
/// </summary>
public sealed class WriteSequencer
{
    private readonly ConditionalWeakTable<FunctionCallContent, TaskCompletionSource> _done = new();
    private readonly SemaphoreSlim _fallback = new(1, 1);
    private readonly TimeSpan _defaultTimeout;

    public WriteSequencer(TimeSpan? defaultTimeout = null)
    {
        if (defaultTimeout.HasValue && defaultTimeout.Value < TimeSpan.Zero && defaultTimeout.Value != Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(nameof(defaultTimeout), defaultTimeout.Value, "Timeout must not be negative.");
        }

        _defaultTimeout = defaultTimeout ?? TimeSpan.FromSeconds(120);
    }

    public TimeSpan DefaultTimeout => _defaultTimeout;

    /// <summary>
    /// Waits for this call's turn. Disposing the result marks the call finished; it must be disposed in a <c>finally</c>.
    /// </summary>
    public async Task<IDisposable> EnterAsync(
        FunctionInvocationContext context,
        CancellationToken cancellationToken,
        TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (timeout.HasValue && timeout.Value < TimeSpan.Zero && timeout.Value != Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), timeout.Value, "Timeout must not be negative.");
        }

        if (ToolFunction.ToolAccess(context.Function) == "read")
        {
            return NoOp.Instance;
        }

        var waitTimeout = timeout ?? _defaultTimeout;
        var batch = CurrentBatch(context.Messages);
        var current = context.CallContent;
        int k = IndexOf(batch, current, context.FunctionCallIndex);
        if (k < 0)
        {
            // The call is not in the trailing assistant message: one at a time, order not guaranteed.
            if (!await _fallback.WaitAsync(waitTimeout, cancellationToken).ConfigureAwait(false))
            {
                throw new TimeoutException(
                    $"Timed out waiting after {waitTimeout.TotalSeconds.ToString(CultureInfo.InvariantCulture)}s for fallback lock.");
            }
            return new Releaser(() => _fallback.Release());
        }

        // Claim this call's slot before waiting, so a later call finds it even if it asks first.
        var mine = Done(batch[k]);
        var release = new Releaser(() => mine.TrySetResult());
        try
        {
            var tools = context.Options?.Tools;
            for (int j = 0; j < k; j++)
            {
                if (IsSequenced(batch[j].Name, tools))
                {
                    try
                    {
                        await Done(batch[j]).Task.WaitAsync(waitTimeout, cancellationToken).ConfigureAwait(false);
                    }
                    catch (TimeoutException ex)
                    {
                        string callDetail = !string.IsNullOrEmpty(batch[j].CallId)
                            ? $"call '{batch[j].Name}' ({batch[j].CallId}) at index {j}"
                            : $"call '{batch[j].Name}' at index {j}";
                        throw new TimeoutException(
                            $"Timed out waiting after {waitTimeout.TotalSeconds.ToString(CultureInfo.InvariantCulture)}s for preceding {callDetail} to complete.",
                            ex);
                    }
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

    private TaskCompletionSource Done(FunctionCallContent call) =>
        _done.GetValue(call, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

    /// <summary>
    /// A call is waited on only when its name resolves to a non-<c>read</c> tool FICC will route through the choke point;
    /// unresolved names (e.g. <c>InvalidToolCall</c> from <c>AdditionalTools</c>) never fill a slot, so they are skipped.
    /// </summary>
    private static bool IsSequenced(string name, IList<AITool>? tools)
    {
        if (tools == null)
        {
            return false;
        }

        foreach (var tool in tools)
        {
            if (tool is AIFunction function && string.Equals(function.Name, name, StringComparison.Ordinal))
            {
                return ToolFunction.ToolAccess(function) != "read";
            }
        }

        return false;
    }

    /// <summary>
    /// The non-informational function calls of the trailing assistant-role messages: FICC's list for this iteration.
    /// </summary>
    internal static List<FunctionCallContent> CurrentBatch(IList<ChatMessage>? messages)
    {
        var batch = new List<FunctionCallContent>();
        if (messages == null)
        {
            return batch;
        }

        int start = messages.Count;
        while (start > 0 && messages[start - 1].Role == ChatRole.Assistant)
        {
            start--;
        }

        for (int i = start; i < messages.Count; i++)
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

        // R4 fallback: the call's position in the assistant message.
        for (int i = 0; i < batch.Count; i++)
        {
            if (SameCall(batch[i], current))
            {
                return i;
            }
        }

        return -1;
    }

    private static bool SameCall(FunctionCallContent a, FunctionCallContent b) =>
        ReferenceEquals(a, b) || (a.CallId != null && string.Equals(a.CallId, b.CallId, StringComparison.Ordinal));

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

        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }
}
