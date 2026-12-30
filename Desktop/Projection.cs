using Masaha.Core;
using System.ComponentModel;
using System.Globalization;
using System.IO;

namespace Masaha.Desktop;

internal sealed class Branch(Node node) : INotifyPropertyChanged
{
    public Node Value => node;
    public string Title => node.Parent == null && Path.GetPathRoot(node.Path) != node.Path
        ? Path.GetFileName(node.Path) : node.Name;
    private List<Branch>? directories;
    public List<Branch> Branches => directories ??= node.Children.Where(n => n.IsDirectory)
        .Select(n => new Branch(n)).ToList();
    public event PropertyChangedEventHandler? PropertyChanged;
    private bool current, expanded = node.Parent == null, selected;
    public bool Current { get => current; set => Set(ref current, value, nameof(Current)); }
    public bool Expanded { get => expanded; set => Set(ref expanded, value, nameof(Expanded)); }
    public bool Selected { get => selected; set => Set(ref selected, value, nameof(Selected)); }
    private void Set(ref bool target, bool value, string name)
    {
        if (target == value) return;
        target = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

internal sealed record ResultRow(Node Source, string Title, string Logical, string Counted, string Percent,
    string Glyph, System.Windows.Media.Brush Color, double Fraction, System.Windows.TextAlignment Alignment);
internal sealed record Projection(List<Node> Items, long? Total, List<Node> Largest, bool Incomplete)
{
    public const int PageSize = 200;
    // The map shows at most eighteen named entries. Keep just their row indexes,
    // not a second index covering every file in the scan.
    private readonly Dictionary<Node,int> tileOffsets = new(18);
    public int OtherPositiveEntries { get; private init; }
    public int RowIndex(Node item) => tileOffsets.GetValueOrDefault(item,-1);

    public static Projection Create(Snapshot data, Node folder, int mode, Filter filter,
        string order, bool descending, CancellationToken stop) =>
        Build(data,folder,mode,filter,order,descending,stop,null);

    // Caller guarantees identical immutable snapshot, folder, tab and order.
    public Projection Narrow(Snapshot data, Node folder, int mode, Filter filter,
        string order, bool descending, CancellationToken stop) =>
        Build(data,folder,mode,filter,order,descending,stop,Items);

    private static Projection Build(Snapshot data, Node folder, int mode, Filter filter,
        string order, bool descending, CancellationToken stop, List<Node>? orderedSource)
    {
        IReadOnlyList<Node> source = orderedSource ?? (mode == 0 ? folder.Children : data.Nodes);
        bool fastPath = filter == new Filter();
        int capacity = !fastPath ? Math.Min(source.Count, PageSize) :
            mode == 1 ? data.Files : mode == 2 ? data.Issues : source.Count;
        var items = new List<Node>(capacity);
        long? total = null;
        bool overflow = false, partial = false;
        var top = new PriorityQueue<Node, (long Bytes, int ReverseId)>(18);
        int positive = 0;
        // The ordinary folder view frequently arrives in the final order already.
        bool ordered = orderedSource == null && descending && order is "counted" or "share";
        Node? previous = null;
        foreach (Node node in source)
        {
            stop.ThrowIfCancellationRequested();
            if (orderedSource == null && ((mode == 1 && node.IsDirectory) || (mode == 2 && node.Issue == Issue.None)) ||
                !fastPath && !Query.Matches(node,filter))
                continue;
            if (ordered && previous != null)
            {
                int comparison = Nullable.Compare(previous.Counted,node.Counted);
                ordered = comparison > 0 || comparison == 0 && previous.Id < node.Id;
            }
            previous = node;
            items.Add(node);
            partial |= node.Partial;
            if (node.Counted is long size && !overflow && mode != 2)
            {
                try { total = checked((total ?? 0) + size); }
                catch (OverflowException) { overflow = true; }
                if (size > 0)
                {
                    positive++;
                    var key = (size, -node.Id);
                    if (top.Count < 18) top.Enqueue(node,key);
                    else if (top.TryPeek(out _,out var minimum) && key.CompareTo(minimum)>0)
                        top.DequeueEnqueue(node,key);
                }
            }
        }
        int steps = 0;
        int Compare(Node a,Node b)
        {
            if ((steps++ & 4095) == 0) stop.ThrowIfCancellationRequested();
            int c;
            if (order == "name") c = StringComparer.OrdinalIgnoreCase.Compare(a.Name,b.Name);
            else
            {
                long? left = order == "logical" ? a.Logical : a.Counted;
                long? right = order == "logical" ? b.Logical : b.Counted;
                if (left.HasValue != right.HasValue) return left.HasValue ? -1 : 1;
                c = Nullable.Compare(left, right);
            }
            return c == 0 ? a.Id.CompareTo(b.Id) : descending ? -c : c;
        }
        if (orderedSource == null && !ordered) items.Sort(Compare);
        stop.ThrowIfCancellationRequested();
        var sorted = new Projection(items, overflow ? null : total,
            top.UnorderedItems.Select(pair => pair.Element).OrderByDescending(n => n.Counted).ThenBy(n => n.Id).ToList(), partial || overflow)
            { OtherPositiveEntries = positive - top.Count };
        if (sorted.Largest.Count > 0)
        {
            var comparer = Comparer<Node>.Create(Compare);
            foreach (var item in sorted.Largest)
                sorted.tileOffsets.Add(item,items.BinarySearch(item,comparer));
        }
        return sorted;
    }

    public string Share(long bytes) => FormatShare(Query.Share(bytes,Total));
    public string Percent(Node n) => FormatShare(Query.Share(n.Counted, Total));
    private static string FormatShare(decimal? share) => share is decimal p
        ? p switch
        {
            > 0 and < .01m => "<0.01%",
            > 99.99m and < 100 => ">99.99%",
            _ => p.ToString("0.##", CultureInfo.InvariantCulture) + "%"
        } : "—";
}
