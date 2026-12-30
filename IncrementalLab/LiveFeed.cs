using System.Globalization;
using Masaha.Core;

namespace Masaha.IncrementalLab;

// Lab-only live stream from the bounded guest fixture. Token equality represents
// a full-width identity comparison in the guest. Never accept this stream as a
// packed IChangeFeed page, or authorize a file-system operation from a token.
internal readonly record struct ScopeId(int Volume,int Journal,int Root,int Child);
internal readonly record struct EntryToken(int File,int Parent,string Label,long Length,int Stamp);
internal readonly record struct UsnEvent(int Version,long Cursor,int File,int Parent,string Label,uint Reasons);
internal sealed record LiveWindow(string Action,ScopeId Scope,long Start,long End,UsnEvent[] Events,
    EntryToken Fresh,EntryToken[] Reference,ScopeId Final,long CheckedAt,long SealedAt,long GuestMs);

internal sealed class LiveFeed(TextReader source, CancellationToken token)
{
    private int lines;
    private string[] Read(string tag,int count)
    {
        token.ThrowIfCancellationRequested();
        if(++lines>160)throw new Rebuild("limit");
        Span<char> text=stackalloc char[240];
        int n=0;
        while(true)
        {
            int ch=source.Read();
            if(ch<0)throw new Rebuild("truncated");
            if(ch=='\n')break;
            if(n==text.Length || (ch!='\r' && (ch<32 || ch>126)))throw new Rebuild("wire");
            text[n++]=(char)ch;
        }
        var row=text[..n].TrimEnd('\r').ToString().Split(' ');
        if(row.Length!=count || row[0]!=tag)throw new Rebuild("shape");
        return row;
    }
    private static long Number(string raw,long min=0,long max=1L<<32)=>
        long.TryParse(raw,NumberStyles.None,CultureInfo.InvariantCulture,out long x) && x>=min && x<=max ?
            x : throw new Rebuild("number");
    private static int Id(string raw)=>(int)Number(raw,1,128);
    private static string Name(string name)=>name is "A" or "B" or "C" or "Z" ? name : throw new Rebuild("name");
    private static ScopeId Scope(string[] row,int offset)=>
        new(Id(row[offset]),Id(row[offset+1]),Id(row[offset+2]),Id(row[offset+3]));
    private static EntryToken Item(string[] row,int i)=>
        new(Id(row[i]),Id(row[i+1]),Name(row[i+2]),Number(row[i+3],0,1048576),Id(row[i+4]));
    internal (int Version,ScopeId Scope,EntryToken Seed) Start()
    {
        var r=Read("@base",11);
        return ((int)Number(r[1],2,3),Scope(r,2),Item(r,6));
    }
    internal LiveWindow Next()
    {
        var b=Read("@begin",9);
        int count=(int)Number(b[8],1,16);
        var events=new UsnEvent[count];
        for(int i=0;i<count;i++)
        {
            var r=Read("@event",7);
            events[i]=new((int)Number(r[1],2,3),Number(r[2]),Id(r[3]),Id(r[4]),Name(r[5]),(uint)Number(r[6],0,uint.MaxValue));
        }
        var fresh=Item(Read("@reread",6),1);
        var reference=new EntryToken[b[1]=="link"?3:2];
        for(int i=0;i<reference.Length;i++)reference[i]=Item(Read("@full",6),1);
        var seal=Read("@seal",8);
        return new(b[1],Scope(b,2),Number(b[6]),Number(b[7]),events,fresh,reference,
            Scope(seal,1),Number(seal[5]),Number(seal[6]),Number(seal[7],0,30000));
    }
    internal void Finish()
    {
        Read("@end",1);
        if(source.Read()!=-1)throw new Rebuild("trailing");
    }
}

internal static partial class Runner
{
    // Do not persist partial coverage, even on a successful closed-fixture comparison.
    internal static void Consume(LiveFeed feed,Action<string> log,int? expectedVersion=null)
    {
        var (version,scope,seed)=feed.Start();
        int[] reserved=[scope.Root,scope.Child,scope.Volume,scope.Journal,seed.File,seed.Stamp];
        if(expectedVersion.HasValue && version!=expectedVersion)throw new Rebuild("version");
        if(reserved.Distinct().Count()!=reserved.Length || seed.Parent!=scope.Root || seed.Label!="Z" || seed.Length!=5)
            throw new Rebuild("root");
        var index=new Dictionary<int,EntryToken>{{seed.File,seed}};
        long cursor=0,watermark=0;
        foreach(var expected in new[]{"create","resize","rename","move","link"})
        {
            var page=feed.Next();
            if(page.Action!=expected || page.Scope!=scope || page.Final!=scope || page.Start!=cursor ||
                page.End<=cursor || page.End<watermark || page.End-cursor>4194304 ||
                page.CheckedAt<page.End || page.SealedAt<page.CheckedAt || page.SealedAt-cursor>4194304)
                throw new Rebuild("continuity");
            long last=cursor-1;
            var item=page.Fresh;
            bool known=index.TryGetValue(item.File,out var old);
            if(known!=(expected!="create") || reserved.Contains(item.File) || item.Stamp==item.File ||
                (item.Stamp!=seed.Stamp && reserved.Contains(item.Stamp)) ||
                item.Label!=(expected is "create" or "resize"?"A":"B") ||
                item.Parent!=(expected is "move" or "link"?scope.Child:scope.Root) ||
                item.Length!=(expected=="create"?3:8193))throw new Rebuild("identity");
            bool from=false,to=false;
            uint bits=0;
            foreach(var e in page.Events)
            {
                if(e.Version!=version || e.Cursor<=last || e.Cursor>=page.End || e.File!=item.File ||
                    e.Reasons==0 || (e.Reasons & ~0x80013107u)!=0)throw new Rebuild("event");
                last=e.Cursor;
                bool prior=known && e.Label==old.Label && e.Parent==old.Parent;
                bool current=e.Label==item.Label && e.Parent==item.Parent;
                if(!prior && !current && !(expected=="link" && e.Parent==scope.Root && e.Label=="C"))
                    throw new Rebuild("foreign");
                if((e.Reasons&0x1000)!=0){if(!prior || to)throw new Rebuild("old-name");from=true;}
                if((e.Reasons&0x2000)!=0){if(!current || !from)throw new Rebuild("new-name");to=true;}
                bits|=e.Reasons;
            }
            if((page.Events[^1].Reasons&0x80000000u)==0) throw new Rebuild("open");
            var truth=page.Reference.ToHashSet();
            if(truth.Count!=page.Reference.Length || !truth.Contains(seed) || !truth.Contains(item))
                throw new Rebuild("audit");
            if(expected=="link")
            {
                if((bits&0x10000)==0 || !truth.Contains(item with {Parent=scope.Root,Label="C"}))
                    throw new Rebuild("hardlink");
                index.Clear();
                log($"case=link version={version} events={page.Events.Length} fallback=full names=3 unique=2 persisted=false");
                continue;
            }
            uint structure=bits&0x13100u;
            if(expected switch {
                "create"=>structure!=0x100,
                "resize"=>structure!=0 || (bits&7)==0 || old.Length==item.Length,
                _=>structure!=0x3000 || !from || !to
            })throw new Rebuild("transition");
            var candidate=new Dictionary<int,EntryToken>(index){[item.File]=item};
            if(!truth.SetEquals(candidate.Values))throw new Rebuild("diverged");
            index=candidate;
            cursor=page.End;watermark=page.SealedAt;
            log($"case={expected} version={version} events={page.Events.Length} changed=1 reused=1 parity=true localAllocation=unknown guestMs={page.GuestMs}");
        }
        feed.Finish();
        log($"version={version} verified=4 fallback=1 complete=true");
    }
}
