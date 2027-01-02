using System.Globalization;
using CodeNinja.Tools;

namespace CodeNinja.Cli;

// A submission has exactly one owner: pending, withdrawn into an editor, delivered, or saved as a draft.
internal sealed class MidTurnInbox(Action<MidTurnInput>? queued = null, Action<MidTurnInput>? steerDelivered = null) : IInputDrafts
{
    private readonly Lock _midTurnLock = new();
    private readonly List<MidTurnInput> _pending = [];
    private readonly Queue<MidTurnInput> _drafts = new();
    private long _sequence;

    public event Action? SteerQueued;

    public void Enqueue(MidTurnInput input)
    {
        if (string.IsNullOrWhiteSpace(input.Text))
        {
            return;
        }

        lock (_midTurnLock)
        {
            input = input with { Id = ++_sequence };
            _pending.Add(input);
            // A concurrent tool must not announce delivery before the queue notice.
            queued?.Invoke(input);
        }

        // The owner rechecks pending input under the same lock as recall. Never run it under this lock.
        if (input.Kind == MidTurnInputKind.Steer) SteerQueued?.Invoke();
    }

    public MidTurnInput? WithdrawNewest()
    {
        lock (_midTurnLock)
        {
            if (_pending.Count == 0)
            {
                return null;
            }

            var newest = _pending[^1];
            _pending.RemoveAt(_pending.Count - 1);

            return newest;
        }
    }

    public SteerBatch? TakeSteers(CancellationToken cancellationToken)
    {
        lock (_midTurnLock)
        {
            // Even a canceled tool returns a result. Don't deliver instructions with that result.
            if (_pending.Count == 0 || cancellationToken.IsCancellationRequested)
            {
                return null;
            }

            var steers = _pending.FindAll(input => input.Kind == MidTurnInputKind.Steer);
            if (steers.Count == 0)
            {
                return null;
            }

            _pending.RemoveAll(input => input.Kind == MidTurnInputKind.Steer);

            // Keep the original IDs: follow-ups can be interleaved even within one batch.
            return new SteerBatch(
                steers[0].Id,
                steers.Select(input => input.Text).ToArray(),
                () => Restore(steers),
                () => steers.ForEach(input => steerDelivered?.Invoke(input)));
        }
    }

    private void Restore(List<MidTurnInput> steers)
    {
        lock (_midTurnLock)
        {
            _pending.AddRange(steers);
            _pending.Sort((a, b) => a.Id.CompareTo(b.Id));
        }
    }

    public MidTurnInput? TakeFollowUp()
    {
        lock (_midTurnLock)
        {
            var index = _pending.FindIndex(input => input.Kind == MidTurnInputKind.FollowUp);
            if (index < 0)
            {
                return null;
            }

            var next = _pending[index];
            _pending.RemoveAt(index);

            return next;
        }
    }

    public void SaveDrafts(MidTurnInput? interruptedFollowUp = null)
    {
        lock (_midTurnLock)
        {
            // The follow-up being started was taken before any of the remaining submissions.
            if (interruptedFollowUp is { } first)
            {
                _drafts.Enqueue(first);
            }

            foreach (var input in _pending)
            {
                _drafts.Enqueue(input);
            }

            _pending.Clear();
        }
    }

    public string? Hint
    {
        get
        {
            lock (_midTurnLock)
            {
                if (!_drafts.TryPeek(out var next))
                {
                    return null;
                }

                var noun = _drafts.Count == 1 ? "draft" : "drafts";
                return string.Create(CultureInfo.InvariantCulture,
                    $"{_drafts.Count} unsent {noun}. Ctrl+R edit, Ctrl+X discard next [{DisplayKind(next.Kind)}] [#{next.Id}]");
            }
        }
    }

    public MidTurnInput? TakeDraft()
    {
        lock (_midTurnLock)
        {
            return _drafts.TryDequeue(out var next) ? next : null;
        }
    }

    public void Clear()
    {
        lock (_midTurnLock)
        {
            _pending.Clear();
            _drafts.Clear();
            _sequence = 0;
        }
    }

    public static string DisplayKind(MidTurnInputKind kind) => kind == MidTurnInputKind.Steer ? "steer" : "follow-up";

    public static string DisplayNotice(MidTurnInput input)
    {
        const int maxChars = 80;
        var single = DisplayText.Safe(DisplayText.OneLine(input.Text));
        if (input.Kind == MidTurnInputKind.Steer || single.Length <= maxChars)
        {
            return single;
        }

        var cut = maxChars - 1;
        if (char.IsSurrogatePair(single, cut - 1))
        {
            cut--;
        }

        return single[..cut] + "…";
    }
}
