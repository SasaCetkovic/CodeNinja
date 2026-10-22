using System.Globalization;
using CodeNinja.Cli;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// A tmux window that sizes its panes the way tmux 3.x does (layout.c's <c>layout_split_pane</c> and
/// <c>layout_close_pane</c>), over the argument lists <see cref="TmuxPanes"/> sends: a window of
/// <c>width</c> by <c>height</c> cells holding the main pane <c>%0</c>; <c>split-window</c> (<c>-h</c>/<c>-v</c>,
/// <c>-f</c>, <c>-l</c>, <c>-t</c>) gives the new pane half of the target's cells less the border (or <c>-l</c> of
/// them), next to the target in its parent when that splits the same way, else in a new cell, and answers
/// <c>no space for new pane</c> when the target has fewer than three cells to split; <c>list-panes</c> lists every
/// pane as <c>id width height</c>; <c>kill-pane</c> gives a pane's cells to its neighbour. Every command is recorded.
/// Verified against tmux 3.6 with the same command sequence (a 160×48 window, the status, chat and ten sub-agent panes).
/// </summary>
internal sealed class TmuxWindowFake(int width, int height) : ITmuxRunner
{
    private const int PaneMinimum = 1;

    private readonly Lock _lock = new();
    private Cell _root = new Leaf("%0") { W = width, H = height };
    private int _opened;

    public List<string[]> Commands { get; } = [];

    /// <summary>Runs before each command is answered, outside the lock.</summary>
    public Action<string[]>? OnCommand { get; init; }

    /// <summary>Every pane's place: its left and top cell, its width and height.</summary>
    public IReadOnlyDictionary<string, (int X, int Y, int W, int H)> Panes
    {
        get
        {
            lock (_lock) return Leaves(_root).ToDictionary(l => l.Id, l => (l.X, l.Y, l.W, l.H), StringComparer.Ordinal);
        }
    }

    public Task<TmuxResult> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var args = arguments.ToArray();
        OnCommand?.Invoke(args);
        lock (_lock)
        {
            Commands.Add(args);
            return Task.FromResult(args[0] switch
            {
                "split-window" => SplitWindow(args),
                "list-panes" => TmuxResult.Success(string.Concat(Leaves(_root).Select(l =>
                    string.Create(CultureInfo.InvariantCulture, $"{l.Id} {l.W} {l.H}\n")))),
                "kill-pane" => Kill(Value(args, "-t")!),
                _ => TmuxResult.Success()
            });
        }
    }

    private TmuxResult SplitWindow(string[] args)
    {
        bool horizontal = args.Contains("-h");
        bool full = args.Contains("-f");
        var target = Find(_root, Value(args, "-t") ?? "%0") ?? throw new InvalidOperationException("no such pane");
        Cell cell = full ? _root : target;
        int saved = horizontal ? cell.W : cell.H;
        if (saved < 2 * PaneMinimum + 1) return TmuxResult.Failure("no space for new pane");

        int size2 = Value(args, "-l") is { } length ? int.Parse(length, CultureInfo.InvariantCulture) : ((saved + 1) / 2) - 1;
        size2 = Math.Clamp(size2, PaneMinimum, saved - 2);
        int size1 = saved - 1 - size2;

        var pane = new Leaf("%" + ++_opened);
        SetSize(pane, horizontal, size2);
        if (!full && cell.Parent is { } parent && parent.Horizontal == horizontal)
        {
            parent.Children.Insert(parent.Children.IndexOf(cell) + 1, pane);
            pane.Parent = parent;
        }
        else
        {
            // A new cell takes the split cell's place, with it and the new pane inside.
            var split = new Container(horizontal) { W = cell.W, H = cell.H, Parent = cell.Parent };
            if (cell.Parent is { } outer) outer.Children[outer.Children.IndexOf(cell)] = split;
            else _root = split;
            split.Children.AddRange([cell, pane]);
            cell.Parent = split;
            pane.Parent = split;
        }

        SetSize(cell, horizontal, size1);
        Place(_root, 0, 0, width, height);

        return TmuxResult.Success(string.Create(CultureInfo.InvariantCulture, $"{pane.Id} {pane.W}\n"));
    }

    private TmuxResult Kill(string id)
    {
        if (Find(_root, id) is not { Parent: { } parent } leaf) return TmuxResult.Failure("can't find pane: " + id);

        int index = parent.Children.IndexOf(leaf);
        parent.Children.RemoveAt(index);
        var neighbour = parent.Children[Math.Max(0, index - 1)];
        SetSize(neighbour, parent.Horizontal, Size(neighbour, parent.Horizontal) + Size(leaf, parent.Horizontal) + 1);
        if (parent.Children.Count == 1)
        {
            // The last cell left takes its parent's place.
            var only = parent.Children[0];
            only.W = parent.W;
            only.H = parent.H;
            only.Parent = parent.Parent;
            if (parent.Parent is { } outer) outer.Children[outer.Children.IndexOf(parent)] = only;
            else _root = only;
        }

        Place(_root, 0, 0, width, height);

        return TmuxResult.Success();
    }

    /// <summary>Lays a cell out at its place: children side by side or stacked, one border cell between them.</summary>
    private static void Place(Cell cell, int x, int y, int w, int h)
    {
        (cell.X, cell.Y, cell.W, cell.H) = (x, y, w, h);
        if (cell is not Container split) return;

        int cursor = split.Horizontal ? x : y;
        foreach (var child in split.Children)
        {
            if (split.Horizontal) Place(child, cursor, y, child.W, h);
            else Place(child, x, cursor, w, child.H);
            cursor += Size(child, split.Horizontal) + 1;
        }
    }

    private static int Size(Cell cell, bool horizontal) => horizontal ? cell.W : cell.H;

    private static void SetSize(Cell cell, bool horizontal, int size)
    {
        if (horizontal) cell.W = size;
        else cell.H = size;
    }

    private static string? Value(string[] args, string flag)
    {
        // Only the flags before "--" belong to tmux; the rest is the viewer's command line.
        int end = Array.IndexOf(args, "--") is var dash and >= 0 ? dash : args.Length;
        int at = Array.IndexOf(args, flag, 0, end);
        return at >= 0 && at + 1 < end ? args[at + 1] : null;
    }

    private static Leaf? Find(Cell cell, string id) => Leaves(cell).FirstOrDefault(l => l.Id == id);

    private static IEnumerable<Leaf> Leaves(Cell cell) =>
        cell is Container split ? split.Children.SelectMany(Leaves) : [(Leaf)cell];

    private abstract class Cell
    {
        public Container? Parent { get; set; }
        public int X { get; set; }
        public int Y { get; set; }
        public int W { get; set; }
        public int H { get; set; }
    }

    private sealed class Leaf(string id) : Cell
    {
        public string Id { get; } = id;
    }

    private sealed class Container(bool horizontal) : Cell
    {
        public bool Horizontal { get; } = horizontal;
        public List<Cell> Children { get; } = [];
    }
}
