using System.Diagnostics;

namespace Masaha.Core;

/// <summary>Files store one segment only. The immutable published tree owns all projections.</summary>
public sealed class Node
{
    internal Node(string name, Node? parent, bool directory, int id)
    {
        Name = name;
        Parent = parent;
        IsDirectory = directory;
        Id = id;
    }

    // Files can have an owner, directories can have children. Never both.
    private object? related;
    internal void Append(Node n)
    {
        if(!IsDirectory) throw new InvalidOperationException();
        if(related is List<Node> list) list.Add(n);
        else related=new List<Node>(2){n};
    }
    public IReadOnlyList<Node> Children => related as List<Node> ?? (IReadOnlyList<Node>)Array.Empty<Node>();
    public int Id { get; }
    public string Name { get; }
    // Reconstruct only paths actually requested. Keep traversal iterative for deep trees.
    public string Path
    {
        get
        {
            if (Parent is null) return Name;
            int length=0;
            for(Node? n=this;n!=null;n=n.Parent)
                length+=n.Name.Length + (n.Parent!=null && !System.IO.Path.EndsInDirectorySeparator(n.Parent.Name)?1:0);
            return string.Create(length,this,static (target,n)=>{
                int end=target.Length;
                for(;;)
                {
                    end-=n.Name.Length;
                    n.Name.AsSpan().CopyTo(target[end..]);
                    if(n.Parent==null)break;
                    n=n.Parent;
                    if(!System.IO.Path.EndsInDirectorySeparator(n.Name))target[--end]='\\';
                }
            });
        }
    }
    public Node? Parent { get; }
    public bool IsDirectory { get; }
    // Measurements are nonnegative. Absence is distinct from a measured zero.
    private long logicalBytes=-1,allocatedBytes=-1,countedBytes=-1;
    public long? Logical { get=>logicalBytes<0?null:logicalBytes; internal set=>logicalBytes=value??-1; }
    public long? Allocated { get=>allocatedBytes<0?null:allocatedBytes; internal set=>allocatedBytes=value??-1; }
    public long? Counted { get=>countedBytes<0?null:countedBytes; internal set=>countedBytes=value??-1; }
    public Node? Owner
    {
        get=>related as Node;
        internal set { if(IsDirectory)throw new InvalidOperationException(); related=value; }
    }
    public bool Alias => Owner != null;
    public uint Links { get; internal set; }
    private long modified=-1;
    public DateTime? ModifiedUtc
    {
        get=>modified==-1 ? null : DateTime.FromBinary(modified);
        internal set=>modified=value?.ToBinary()??-1;
    }
    private bool containsFile;
    public FileAttributes Attributes { get; internal set; }
    public bool Partial { get; internal set; }
    public Issue Issue { get; internal set; }
    public Quality CountedQuality => Issue switch
    {
        Issue.Conflict or Issue.Changed or Issue.Overflow => Quality.Conflicting,
        Issue.Unsupported or Issue.Link or Issue.Mount or Issue.Reparse => Quality.Unsupported,
        _ => Counted.HasValue ? Quality.Measured : Quality.Unavailable
    };

    // A non-empty directory with no usable readings must not turn into a measured zero.
    internal void RollUp()
    {
        long logical = 0, allocated = 0, counted = 0;
        bool empty = Children.Count == 0 && !Partial && Issue == Issue.None;
        bool hasL = empty, hasA = empty, hasC = empty;
        bool badL = false, badA = false, badC = false;
        foreach (Node child in Children)
        {
            Partial |= child.Partial;
            // Empty directories supply a structural zero only in a wholly known, fileless tree.
            if(child.IsDirectory && !child.containsFile && child.Issue!=Issue.Overflow)continue;
            containsFile=true;
            Add(ref logical, child.Logical, ref hasL, ref badL);
            Add(ref allocated, child.Allocated, ref hasA, ref badA);
            Add(ref counted, child.Counted, ref hasC, ref badC);
            if (child.Issue == Issue.Overflow)
            {
                badL |= child.Logical is null;
                badA |= child.Allocated is null;
                badC |= child.Counted is null;
            }
        }
        if(!containsFile && !Partial)hasL=hasA=hasC=true;
        Logical = hasL && !badL ? logical : null;
        Allocated = hasA && !badA ? allocated : null;
        Counted = hasC && !badC ? counted : null;
        if (badL || badA || badC) { Partial = true; Issue = Issue.Overflow; }
    }

    private static void Add(ref long total, long? sample, ref bool any, ref bool overflow)
    {
        if (sample is not long value || overflow) return;
        any = true;
        try { total = checked(total + value); }
        catch (OverflowException) { overflow = true; }
    }
}

public sealed class Snapshot
{
    internal Snapshot(string path)
    {
        Root = new Node(path, null, true, 0);
        Nodes = [Root];
    }
    public Coverage Coverage { get; } = new();
    public ScanRequest Requested { get; internal set; }
    public bool LabUnavailable=>!ScanEngines.Shipped(Requested);
    public ScanDiagnostics Diagnostics { get; internal set; } = new();
    public int FastFiles { get; internal set; }
    public EngineKind Engine { get; internal set; }
    public FallbackReason Fallback { get; internal set; }
    public TimeSpan ReadElapsed { get; internal set; }
    public TimeSpan ReduceElapsed { get; internal set; }
    public Node Root { get; }
    public List<Node> Nodes { get; }
    public DateTime StartedUtc { get; } = DateTime.UtcNow;
    public TimeSpan Elapsed { get; internal set; }
    public int Files { get; internal set; }
    public int Folders => Nodes.Count - Files - 1;
    public int Issues { get; internal set; }
    public int Aliases { get; internal set; }
    public int Measured { get; internal set; }
    public bool Cancelled { get; internal set; }
    public long? VolumeUsed { get; internal set; }
    public long? VolumeSize { get; internal set; }
    public string? Format { get; internal set; }
    public bool WholeVolume => Path.GetPathRoot(Root.Path) == Root.Path;
    public long? Difference => WholeVolume ? VolumeUsed - Root.Counted : null;
}

public sealed class Scanner(ISource? source = null)
{
    private readonly ScanRequest requested;
    private readonly ScanMode mode;
    public Scanner(ScanRequest request):this(ScanEngines.Choose(request))=>requested=request;
    private readonly ISource? supplied = source;
    public Scanner(ScanMode mode) : this(null)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        this.mode=mode;
        requested=mode==ScanMode.Smart?ScanRequest.Smart:ScanRequest.Standard;
    }
    internal Func<int,ISource>? TestFactory { get; init; }

    public Snapshot Scan(string root, CancellationToken token = default, Action<Pulse>? progress = null)
    {
        if (!Path.IsPathFullyQualified(root)) throw new ArgumentException("Absolute path required.");
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var timer = Stopwatch.StartNew();
        var plan=token.IsCancellationRequested ? new ScanPlan(1,FallbackReason.None) : ScanPlan.Select(mode,root);
        try
        {
            return Read(root,token,progress,timer,plan,(supplied is WindowsSource native ? native.Fresh() : supplied) ?? TestFactory?.Invoke(plan.Workers) ?? new WindowsSource(plan.Workers));
        }
        catch (Exception ex) when (plan.Engine==EngineKind.ParallelNtfs && ex is BatchFailure or EntryPointNotFoundException)
        {
            // Discard the entire partial tree. Never combine two traversals.
            return Read(root,token,progress,timer,new ScanPlan(1,(ex as BatchFailure)?.Reason ?? FallbackReason.Capability),new WindowsSource());
        }
    }

    private sealed class Frame(string path, Node node)
    {
        internal readonly string Path=path;
        internal readonly Node Node=node;
        internal Dictionary<string,Node>? Directories;
    }

    private Snapshot Read(string root,CancellationToken token,Action<Pulse>? progress,
        Stopwatch timer,ScanPlan plan,ISource reader)
    {
        var scan = new Snapshot(root) { Engine=plan.Engine,Fallback=plan.Reason,Requested=requested };
        if(reader is WindowsSource native) scan.Diagnostics=native.Stats;
        var dfs=reader as WindowsSource;
        var active=new Stack<Frame>();
        active.Push(new(root,scan.Root));
        // A bounded per-scan cache shares repeated segments without interning personal data.
        var names=new string?[65536];
        Node lastParent=scan.Root;
        string previous=root;
        var directories = new Dictionary<string, Node>(StringComparer.Ordinal) { [root] = scan.Root };
        var identities = new IdentityIndex(scan.Nodes);
        long? seenL = null, seenC = null;
        bool overflowL = false, overflowC = false;
        int step = 0;
        bool unresolvedIdentity=false;
        void Notify(string path, ScanStage stage=ScanStage.Reading) => progress?.Invoke(new Pulse(scan.Files, scan.Folders, scan.Issues,
            overflowL ? null : seenL, overflowC || unresolvedIdentity ? null : seenC, path, timer.Elapsed) {Engine=plan.Engine,Fallback=plan.Reason,Stage=stage});
        try
        {
            token.ThrowIfCancellationRequested();
            foreach (Observation info in dfs?.Traverse(root,token,true) ?? reader.Read(root, token))
            {
                token.ThrowIfCancellationRequested();
                using var item = scan.Diagnostics.Time(ScanDiagnostics.Kind.Tree);
                Node? existing=null;
                Node? parent;
                string leaf=Path.GetFileName(info.Path);
                if(dfs!=null)
                {
                    // Only active ancestors and their immediate children need a lookup.
                    while(active.Count>1 && active.Peek().Path!=dfs.CurrentParent) active.Pop();
                    var frame=active.Peek();
                    if(frame.Path!=dfs.CurrentParent) throw new IOException("Traversal order");
                    parent=frame.Node;
                    if(info.IsDirectory)
                    {
                        if(info.Path==frame.Path) existing=parent; // error on directory close
                        else frame.Directories?.TryGetValue(leaf,out existing);
                        if(existing!=null && existing!=parent) active.Push(new(info.Path,existing));
                    }
                }
                else
                {
                    if(info.IsDirectory) directories.TryGetValue(info.Path,out existing);
                    var prefix=Path.GetDirectoryName(info.Path.AsSpan());
                    parent=lastParent;
                    if(existing==null && !prefix.SequenceEqual(previous))
                    {
                        if(!directories.TryGetValue(prefix.ToString(),out parent))
                        {
                            scan.Root.Issue=Issue.Conflict;
                            scan.Root.Partial=true;
                            continue;
                        }
                        previous=prefix.ToString();
                        lastParent=parent;
                    }
                }
                if(existing!=null)
                {
                    if(info.Issue!=Issue.None)
                    {
                        existing.Issue=info.Issue;
                        existing.Partial=true;
                        scan.Issues++;
                    }
                    continue;
                }
                ref string? cached=ref names[leaf.GetHashCode() & 65535];
                if(cached==leaf) leaf=cached; else cached=leaf;
                var node = new Node(leaf,parent,info.IsDirectory,scan.Nodes.Count)
                {
                    ModifiedUtc = info.ModifiedUtc, Attributes = info.Attributes, Links = info.Links,
                    Issue = info.Issue
                };
                scan.Nodes.Add(node);
                parent.Append(node);
                if (info.IsDirectory)
                {
                    if(dfs==null) directories.Add(info.Path,node);
                    else
                    {
                        (active.Peek().Directories??=new(StringComparer.Ordinal)).Add(leaf,node);
                        active.Push(new(info.Path,node));
                    }
                }
                else
                {
                    scan.Files++;
                    if(info.Issue==Issue.Cloud)
                    {
                        if(info.DirectoryHint==0) scan.Coverage.CloudZeroHints++;
                        if(info.DirectoryHint>0) scan.Coverage.CloudPositiveHints++;
                    }
                    using(scan.Diagnostics.Time(ScanDiagnostics.Kind.Account)) Account(node, info, identities);
                    // A later name can invalidate a previous owner. Do not continue to
                    // publish that subtotal until the reverse reduction resolves aliases.
                    unresolvedIdentity |= node.Issue is Issue.Changed or Issue.Conflict ||
                        (node.Issue!=Issue.None && info.Key.HasValue);
                    if (node.Alias) scan.Aliases++;
                    try { if (node.Logical is long l) seenL = checked((seenL ?? 0) + l); }
                    catch (OverflowException) { overflowL = true; }
                    try { if (node.Counted is long c) seenC = checked((seenC ?? 0) + c); }
                    catch (OverflowException) { overflowC = true; }
                }
                if (node.Issue != Issue.None) { node.Partial = true; scan.Issues++; }
                if ((step++ & 255) == 0) Notify(dfs!=null && !info.IsDirectory ? node.Path : info.Path);
            }
            token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { scan.Cancelled = true; }
        catch (UnauthorizedAccessException) { scan.Root.Issue = Issue.Denied; }
        catch (IOException) { scan.Root.Issue = Issue.Io; }

        scan.ReadElapsed=timer.Elapsed;
        if(reader is WindowsSource windows) scan.FastFiles=Math.Min(windows.FastFiles,scan.Files);
        Notify(root,ScanStage.Aggregating);
        var reduceStart=timer.Elapsed;
        // Deferred bottom-up reduction allows conflicting hard links to invalidate the owner.
        scan.Issues = 0;
        for (int i = scan.Nodes.Count - 1; i >= 0; i--)
        {
            Node n = scan.Nodes[i];
            if (n.IsDirectory)
            {
                n.Partial |= scan.Cancelled || n.Issue != Issue.None;
                n.RollUp();
            }
            else if (n.Issue==Issue.None && n.Owner?.Issue == Issue.Conflict)
            {
                n.Counted = null;
                n.Issue = Issue.Conflict;
                n.Partial = true;
            }
            else if (n.Counted.HasValue) scan.Measured++;
            scan.Coverage.Record(n);
            if (n.Issue != Issue.None) scan.Issues++;
        }
        scan.ReduceElapsed=timer.Elapsed-reduceStart;
        if (!scan.Cancelled && reader is WindowsSource && scan.Root.Issue == Issue.None)
        {
            try
            {
                var drive = new DriveInfo(Path.GetPathRoot(root)!);
                scan.Format = drive.DriveFormat;
                scan.VolumeSize = drive.TotalSize;
                scan.VolumeUsed = checked(scan.VolumeSize - drive.TotalFreeSpace);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                scan.Root.Partial = true;
                scan.Root.Issue = Issue.Offline;
                scan.Issues++;
            }
        }
        if (token.IsCancellationRequested) { scan.Cancelled = true; scan.Root.Partial = true; }
        scan.Elapsed = timer.Elapsed;
        progress?.Invoke(new Pulse(scan.Files, scan.Folders, scan.Issues, scan.Root.Logical, scan.Root.Counted, root, scan.Elapsed) {Engine=plan.Engine, Fallback=plan.Reason, Stage=ScanStage.Ready});
        return scan;
    }

    private static void Account(Node node, Observation info, IdentityIndex identities)
    {
        node.Logical = info.Logical is >= 0 ? info.Logical : null;
        node.Allocated = info.Allocated is >= 0 ? info.Allocated : null;
        if (info.Logical < 0 || info.Allocated < 0) node.Issue = Issue.Conflict;
        if(node.Issue==Issue.None && (node.Logical==null || node.Allocated==null))
            node.Issue=Issue.Unsupported;
        if (node.Issue != Issue.None)
        {
            if (info.Key is FileKey suspect &&
                (suspect.Low != 0 || suspect.High != 0) && !identities.TryAdd(suspect, node))
            {
                Node previous = identities[suspect];
                // The key is established even when a later query failed. Record the extra
                // name consistently; never assign bytes, and preserve its own failure.
                node.Owner=previous;
                previous.Counted = null;
                if(previous.Issue==Issue.None) previous.Issue=Issue.Conflict;
                previous.Partial = true;
            }
            return;
        }
        if (node.Logical == null || node.Allocated == null || info.Key is not FileKey key ||
            (key.Low == 0 && key.High == 0))
        {
            node.Issue = Issue.Unsupported;
            return;
        }
        if (identities.TryAdd(key, node)) node.Counted = node.Allocated;
        else
        {
            var owner = identities[key];
            node.Owner = owner;
            if (owner.Logical != node.Logical || owner.Allocated != node.Allocated ||
                owner.Issue!=Issue.None || owner.ModifiedUtc != node.ModifiedUtc)
            {
                node.Issue=Issue.Conflict;
                if(owner.Issue==Issue.None) owner.Issue=Issue.Conflict;
                owner.Counted = null;
                owner.Partial = true;
            }
            else node.Counted = 0;
        }
    }
}
