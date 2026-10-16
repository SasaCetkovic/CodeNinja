using System.Collections.ObjectModel;

namespace CodeNinja.Session;

/// <summary>
///     An append-only list read through snapshots that never change: each append (made under the owner's lock) publishes
///     a read-only view of the items so far. Items go into spare room of the backing array, beyond every earlier view, or
///     into a new array when it is full, so an earlier view never sees a later item.
/// </summary>
internal sealed class AppendOnlyList<T>
{
    private static readonly ReadOnlyCollection<T> _empty = new([]);

    private T[] _items = [];
    private int _count;
    private ReadOnlyCollection<T> _snapshot = _empty;

    public IReadOnlyList<T> Snapshot => Volatile.Read(ref _snapshot);

    /// <summary>Appends <paramref name="items" />; the caller serializes appends.</summary>
    public void Append(IReadOnlyList<T> items)
    {
        if (items.Count == 0)
        {
            return;
        }

        if (_count + items.Count > _items.Length)
        {
            var larger = new T[Math.Max(_count + items.Count, Math.Max(16, _items.Length * 2))];
            Array.Copy(_items, larger, _count);
            _items = larger;
        }

        for (var i = 0; i < items.Count; i++)
        {
            _items[_count + i] = items[i];
        }

        _count += items.Count;
        Volatile.Write(ref _snapshot, new ReadOnlyCollection<T>(new ArraySegment<T>(_items, 0, _count)));
    }
}
