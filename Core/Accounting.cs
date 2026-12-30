namespace Masaha.Core;

/// <summary>Counts discovered entries only. An unreadable folder can hide an unknown population.</summary>
public sealed class Coverage
{
    public sealed class Bucket
    {
        public long Files { get; internal set; }
        public long Folders { get; internal set; }
        public long KnownLengths { get; internal set; }
        public long KnownAllocations { get; internal set; }
        public Int128 Logical { get; internal set; }
        public Int128 Allocated { get; internal set; }
    }
    private readonly Bucket[] reasons=Enum.GetValues<Issue>().Select(_=>new Bucket()).ToArray();
    public Bucket this[Issue reason] => reasons[(int)reason];
    public IEnumerable<Issue> Reasons => Enum.GetValues<Issue>().Where(r=>r!=Issue.None && (this[r].Files!=0 || this[r].Folders!=0));
    // Directory replicas can be stale. Neither value proves local allocation.
    public long CloudZeroHints { get; internal set; }
    public long CloudPositiveHints { get; internal set; }
    public long Unmeasured { get; private set; }
    public Int128 MeasuredLogical { get; private set; }
    public Int128 AliasAllocation { get; private set; }
    internal void Record(Node n)
    {
        if(n.IsDirectory) { if(n.Parent!=null && n.Issue!=Issue.None) reasons[(int)n.Issue].Folders++; return; }
        if(n.Counted.HasValue)
        {
            MeasuredLogical+=n.Logical.GetValueOrDefault();
            if(n.Alias)AliasAllocation+=n.Allocated.GetValueOrDefault();
            return;
        }
        Unmeasured++;
        var row=reasons[(int)n.Issue];
        row.Files++;
        if(n.Logical is long l) {row.Logical+=l;row.KnownLengths++;}
        if(n.Allocated is long a) {row.Allocated+=a;row.KnownAllocations++;}
    }
}

// Keep the full identity for every name, including ordinary single-link files.
// Most NTFS records have a zero high half on one volume. Partition only that
// domain. Other volumes and nonzero upper halves remain in a full-key table.
internal sealed class IdentityIndex(List<Node> rows)
{
    private ulong? primary;
    private readonly Segment?[] segments=new Segment?[128];
    private readonly Dictionary<FileKey,Node> other=new();
    private bool Compact(FileKey key)=>key.High==0 && key.Low!=0 && (primary??=key.Volume)==key.Volume;
    private Segment Part(ulong id)=>segments[(int)(id&127)]??=new();

    // Only the dense single-volume case uses compact slots. Keep every bit of the key.
    // IDs index the append-only snapshot, never object addresses or persisted handles.
    private sealed class Segment
    {
        private ulong[] keys=new ulong[16];
        private int[] values=new int[16];
        private int count;
        internal int Find(ulong key)
        {
            int mask=keys.Length-1;
            int i=HashCode.Combine(key)&mask;
            while(keys[i]!=0 && keys[i]!=key)i=(i+1)&mask;
            return i;
        }
        internal int Get(ulong key)
        {
            int i=Find(key);
            return keys[i]==key ? values[i] : throw new KeyNotFoundException();
        }
        internal bool Add(ulong key,int value)
        {
            int i=Find(key);
            if(keys[i]!=0)return false;
            if(count>=keys.Length-keys.Length/5-1)
            {
                var prior=keys;var data=values;
                keys=new ulong[checked(keys.Length*2)];values=new int[keys.Length];
                for(int n=0;n<prior.Length;n++)
                {
                    if(prior[n]==0)continue;
                    int at=Find(prior[n]);keys[at]=prior[n];values[at]=data[n];
                }
                i=Find(key);
            }
            keys[i]=key;values[i]=value;count++;
            return true;
        }
    }
    internal bool TryAdd(FileKey key,Node node)=>Compact(key)?Part(key.Low).Add(key.Low,node.Id):other.TryAdd(key,node);
    internal Node this[FileKey key]=>Compact(key)?rows[Part(key.Low).Get(key.Low)]:other[key];
}

public enum ScanRequest { Standard, Smart, Mft, Incremental }
public static class ScanEngines
{
    public static bool Shipped(ScanRequest request)=>request is ScanRequest.Standard or ScanRequest.Smart;
    public static ScanMode Choose(ScanRequest request)=>request switch
    {
        ScanRequest.Standard=>ScanMode.Standard,
        ScanRequest.Smart or ScanRequest.Incremental or ScanRequest.Mft=>ScanMode.Smart,
        _=>throw new ArgumentOutOfRangeException(nameof(request))
    };
}
