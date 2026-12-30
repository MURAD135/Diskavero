using System.Diagnostics;
using System.Security.Cryptography;
using Masaha.Core;
using Masaha.Checks;

internal static class Integrity
{
    private static void Require(bool ok,string description)
    {
        if(!ok) throw new InvalidDataException(description);
        Console.WriteLine("PASS "+description);
    }
    internal static string FullKey(Snapshot s)
    {
        using var digest=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach(var n in s.Nodes)
        {
            var name=n.Parent==null ? "." : Path.GetRelativePath(s.Root.Path,n.Path);
            digest.AppendData(System.Text.Encoding.UTF8.GetBytes($"{n.Id}|{name}|{n.Parent?.Id}|{n.IsDirectory}|{n.Logical}|{n.Allocated}|{n.Counted}|{n.Links}|{n.Owner?.Id}|{n.Issue}|{n.Partial}|{n.ModifiedUtc?.Ticks}|{(int)n.Attributes}\n"));
        }
        return Convert.ToHexString(digest.GetHashAndReset());
    }
    internal static void Run()
    {
        var scratch=Directory.CreateDirectory("checks-"+Guid.NewGuid().ToString("N")).FullName;
        string root=Directory.CreateDirectory(Path.Join(scratch,"Synthetic")).FullName;
        string New(string name,int length=3)
        {
            string path=Path.Join(root,name);
            using var stream=new FileStream(path,FileMode.CreateNew,FileAccess.Write);
            stream.Write(new byte[length]);stream.Flush(true);
            return path;
        }
        for(int i=0;i<490;i++)New($"عينة-{i:D4}",i%31==1?4097:i%13);
        string nested=Directory.CreateDirectory(Path.Join(root,"عينة-0123-a")).FullName;
        var link=New("source",8193);
        Fixtures.Link(Path.Join(nested,"alias"),link);
        Fixtures.Link(Path.Join(scratch,"outside"),link);
        string ads=New("host",12345);New("host:extras",65536);
        string sp=Path.Join(root,"sparse"), compressed=Path.Join(root,"compressed");
        Fixtures.SpecialFile(sp,true);Fixtures.SpecialFile(compressed,false);
        var trial=Directory.CreateDirectory(Path.Join(scratch,"other")).FullName;
        Fixtures.Junction(Path.Join(root,"gate"),trial);
        Fixtures.Junction(Path.Join(root,"مجلد"),root);
        string deep=nested;
        while(deep.Length<310)deep=Directory.CreateDirectory(Path.Join(deep,new string('خ',54))).FullName;
        using(var f=new FileStream(Path.Join(deep,"رحلة.mp4"),FileMode.CreateNew))f.Write(new byte[128]);
        var standard=new Scanner(ScanMode.Standard);
        var smart=new Scanner(ScanMode.Smart);
        var stamps=new[]{nested,deep}.ToDictionary(d=>d,Directory.GetLastWriteTimeUtc);
        var a=standard.Scan(root);
        var phases=new List<Pulse>();
        var b=smart.Scan(root,progress:phases.Add);
        Console.WriteLine($"mode={b.Engine} reason={b.Fallback} fast={b.FastFiles} total={b.Files} logical={b.Root.Logical} counted={b.Root.Counted} issues={b.Issues} standard={FullKey(a)} smart={FullKey(b)}");
        Console.WriteLine($"stdFiles={a.Files} stdAliases={a.Aliases} aliases={b.Aliases} stdLogical={a.Root.Logical} stdCounted={a.Root.Counted} stdIssues={a.Issues}");
        foreach(var (x,y) in a.Nodes.Zip(b.Nodes).Where(pair=>pair.First.Path!=pair.Second.Path||
            pair.First.Logical!=pair.Second.Logical || pair.First.Allocated!=pair.Second.Allocated ||
            pair.First.Counted!=pair.Second.Counted || pair.First.Attributes!=pair.Second.Attributes ||
            pair.First.ModifiedUtc!=pair.Second.ModifiedUtc || pair.First.Issue!=pair.Second.Issue ||
            pair.First.Links!=pair.Second.Links).Take(12))
            Console.WriteLine($"id={x.Id}/{y.Id} nameMatch={x.Name==y.Name} totals={x.Logical}/{y.Logical} allocated={x.Allocated}/{y.Allocated} shares={x.Counted}/{y.Counted} attr={x.Attributes}/{y.Attributes} ticks={x.ModifiedUtc?.Ticks}/{y.ModifiedUtc?.Ticks} errors={x.Issue}/{y.Issue} links={x.Links}/{y.Links}");
        Require(a.Files==496 && a.Issues==2 && b.Aliases==1 && FullKey(a)==FullKey(b),"same names, order, attributes, totals, owner, coverage and issues across batch boundaries");
        foreach(var (folder,stamp) in stamps)
            Require(a.Nodes.Single(n=>n.Path==folder).ModifiedUtc==stamp &&
                b.Nodes.Single(n=>n.Path==folder).ModifiedUtc==stamp && Directory.GetLastWriteTimeUtc(folder)==stamp,
                "stable directory time matches handle and public reference");
        Require(b.Engine==EngineKind.ParallelNtfs && b.FastFiles>=480 && b.FastFiles<=492 && b.Fallback==FallbackReason.None,"NTFS metadata path actually exercised");
        Require(phases[0].Stage==ScanStage.Reading && phases[^2].Stage==ScanStage.Aggregating && phases[^1].Stage==ScanStage.Ready &&
            phases[^1].Counted==b.Root.Counted,"phase order and final aggregation");
        Require(b.Nodes.Count(n=>n.Issue==Issue.Mount)==2 && b.Nodes.Single(n=>n.Alias).Links==3 &&
            b.Nodes.Any(n=>n.Name=="رحلة.mp4" && n.Path.Length>300),"hard links, out of scope, junctions and Arabic long path");
        foreach(var file in new[]{sp,compressed})Require(b.Nodes.Single(n=>n.Path==file).Allocated==Fixtures.SpecialAllocation(file),"independent compressed/sparse bytes");
        Require(b.Nodes.Single(n=>n.Path==ads).Logical==12345 && b.Nodes.Single(n=>n.Path==ads).Counted==Fixtures.OrdinaryAllocation(ads),"ADS excluded");
        Require(ScanPlan.Decide("exFAT",8).Reason==FallbackReason.FileSystem && ScanPlan.Decide("NTFS",1).Workers==1 &&
            ScanPlan.Select(ScanMode.Smart,@"\\test\share").Reason==FallbackReason.Scope,"no fast engine outside eligible policy");
        foreach(var reason in new[]{FallbackReason.Error,FallbackReason.Access,FallbackReason.Capability})
        {
            var failing=new Scanner(ScanMode.Smart) { TestFactory=_=>new Failed(reason) };
            var retry=failing.Scan(root);
            Require(retry.Engine==EngineKind.Standard && retry.Fallback==reason && FullKey(retry)==FullKey(a),
                "fresh tree on "+reason+" without stale rows");
        }
        var events=new List<Pulse>();
        var conflict=new Scanner(new Conflict()).Scan(scratch,progress:events.Add);
        Require(conflict.Root.Counted==255 && conflict.Issues==2 && events.Where(p=>p.Files==257 && p.Stage!=ScanStage.Ready)
            .All(p=>p.Counted==null),"no stale provisional subtotal after conflict");
        foreach(var mode in new[]{ScanMode.Standard,ScanMode.Smart})
        {
            string changed=Directory.CreateDirectory(Path.Join(scratch,mode.ToString())).FullName;
            var names=Enumerable.Range(0,9).Select(n=>Path.Join(changed,"check-"+n)).ToArray();
            foreach(var name in names){using var f=new FileStream(name,FileMode.CreateNew);f.Write(new byte[112]);f.Flush(true);}
            bool touched=false;
            var edited=new Scanner(mode).Scan(changed,progress:p=>{
                if(touched || p.Files!=1) return;
                touched=true;Thread.Sleep(40);
                foreach(var name in names.Where(n=>n!=p.Current))
                {
                    var stamp=File.GetLastWriteTimeUtc(name);
                    using(var f=new FileStream(name,FileMode.Open,FileAccess.Write)){f.WriteByte(42);f.Flush(true);}
                    File.SetLastWriteTimeUtc(name,stamp);
                }
            });
            Require(touched && edited.Fallback==FallbackReason.None && edited.Root.Partial &&
                edited.Nodes.Count(n=>n.Issue==Issue.Changed)==8,"same-length edit with restored write time "+mode);
        }
        using var cts=new CancellationTokenSource();
        var interrupted=smart.Scan(root,cts.Token,p=>{if(p.Files>200)cts.Cancel();});
        Require(interrupted.Cancelled && interrupted.FastFiles<=interrupted.Files && interrupted.Root.Partial &&
            FullKey(smart.Scan(root))==FullKey(a),"cancel at batch, rescan and ordered attribution");
        Console.WriteLine("complete=true");
    }
    private sealed class Failed(FallbackReason reason):ISource
    {
        public IEnumerable<Observation> Read(string root,CancellationToken token)
        {
            yield return new(Path.Join(root,"test-dropped"),false,13,17,new FileKey(99,99,0),1);
            throw new BatchFailure(new IOException(),reason);
        }
    }
    private sealed class Conflict:ISource
    {
        public IEnumerable<Observation> Read(string root,CancellationToken token)
        {
            yield return new(Path.Join(root,"abc"),false,8,8,new FileKey(1,1,0),2);
            yield return new(Path.Join(root,"z"),false,14,16,new FileKey(1,1,0),2);
            for(int i=0;i<255;i++)yield return new(Path.Join(root,$"f{i}"),false,1,1,new FileKey(1,(ulong)i+2,0),1);
        }
    }
}
