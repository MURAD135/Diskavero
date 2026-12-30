using Masaha.Core;

namespace Masaha.Checks;
internal static partial class Program
{
    private static void BufferedMove()
    {
        foreach(int workers in new[]{1,4})
        {
            string root=Folder("buffer"+workers);
            Put(root,"a.dat",3);Put(root,"b.dat",4);
            bool moved=false,exposed=false;
            var scan=new Scanner(new WindowsSource(workers)).Scan(root,progress:p=>{
                if(p.Files==1 && !moved)
                {
                    var beyond=root+"-outside";
                    Directory.Move(root,beyond);
                    var other=Path.GetFileName(p.Current)=="a.dat"?"b.dat":"a.dat";
                    using var f=new FileStream(Path.Join(beyond,other),FileMode.Open,FileAccess.Write);
                    f.SetLength(197531);
                    moved=true;
                }
                if(p.Logical>=197531)exposed=true;
            });
            bool exported=false;
            foreach(bool json in new[]{true,false})
            {
                string file=root+(json?".json":".csv");
                Report.Write(file,scan,false,json);
                exported|=File.ReadAllText(file).Contains("197531");
            }
            var late=scan.Nodes.Any(n=>n.Logical>=197531);
            Console.WriteLine($"buffered workers={workers} moved={moved} late={late} pulse={exposed} export={exported} partial={scan.Root.Partial}");
            Verify(moved && !late && !exposed && !exported && scan.Root.Partial && scan.Issues>0,"late sample after move");
        }
    }
    private static void Segments()
    {
        const int size=24000;
        var rows=new List<Node>();
        var index=new IdentityIndex(rows);
        FileKey Key(int i)=>new((ulong)(i%13==0 ? 9:7),(ulong)i*128+3,(ulong)(i%17==1 ? 42:0));
        for(int i=0;i<size;i++)
        {
            var n=new Node("fixture",null,false,i);
            rows.Add(n);
            Verify(index.TryAdd(Key(i),n),"first insert");
        }
        for(int i=size-1;i>=0;i--)
            Verify(!index.TryAdd(Key(i),rows[0]) && index[Key(i)]==rows[i],"no lost identity after growth");
        var final=Sample("suspect",null,null,1) with {Issue=Issue.Io};
        var input=Enumerable.Range(0,256).Select(i=>Sample(i.ToString(),low:(ulong)i+1)).Append(final);
        var updates=new List<Pulse>();
        var s=new Scanner(new Inject((_,_)=>input)).Scan(runRoot,progress:updates.Add);
        Verify(s.Measured==255 && s.Root.Counted==2040 &&
            updates.Any(p=>p.Files==257 && p.Stage==ScanStage.Reading && p.Counted==null),"suppress provisional attribution");
    }

    private static void LateKey()
    {
        var first=Sample("a") with {Links=3};
        var second=first with {Path=Path.Join(runRoot,"b")};
        foreach(var issue in new[]{Issue.Io,Issue.Denied,Issue.Missing,Issue.Changed,Issue.Unsupported})
        {
            var bad=Sample("c",null,null) with {Issue=issue,Links=3};
            foreach(var order in new[]{new[]{first,bad,second},new[]{bad,first,second},new[]{first,second,bad}})
            {
                var s=Fake(order);
                Verify(s.Root.Partial && s.Measured==0 && s.Root.Counted==null && s.Aliases==2 &&
                    s.Nodes.Skip(1).All(n=>n.Counted==null) && s.Coverage[issue].Files==1 &&
                    s.Coverage[Issue.Conflict].Files==2,"uncertain verified identity");
            }
        }
        var incomplete=Fake(first, Sample("incomplete",null,null,1));
        Verify(incomplete.Root.Counted==null && incomplete.Measured==0 &&
            incomplete.Coverage[Issue.Unsupported].Files==1,"keyed observation without sizes");
        var unrelated=Fake(first,Sample("other",null,null) with {Issue=Issue.Denied,Key=null});
        Verify(unrelated.Root.Counted==8 && unrelated.Measured==1,"unkeyed denial separate");
    }
    private static void UnknownTotals()
    {
        var empty=new Observation(Path.Join(runRoot,"empty"),true);
        var cloud=Sample("remote",87,null) with {Issue=Issue.Cloud,Key=null};
        var s=Fake(empty,cloud);
        Verify(s.Root.Partial && s.Root.Logical==87 && s.Root.Counted is null && s.Root.Allocated is null &&
            s.Root.CountedQuality==Quality.Unavailable,"empty child cannot establish allocation");
        Verify(Fake(empty).Root.Counted==0 && Fake(empty,cloud,Sample("local",0,0,7)).Root.Counted==0,
            "measured zero remains distinct from unavailable");
    }
}
