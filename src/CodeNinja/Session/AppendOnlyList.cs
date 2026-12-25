using System.Collections.ObjectModel;

namespace CodeNinja.Session;

/// <summary>Snapshots can share the backing array because appends never write inside an earlier view.</summary>
internal sealed class AppendOnlyList<T>
{
    private static readonly ReadOnlyCollection<T> _empty = new([]);

    private T[] _items = [];
    private int _count;
    private ReadOnlyCollection<T> _snapshot = _empty;

    public IReadOnlyList<T> Snapshot => Volatile.Read(ref _snapshot);

    /// <summary>The caller must serialize appends.</summary>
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
